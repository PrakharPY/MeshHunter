using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using MeshHunter.Models;
using MeshHunter.Services;
using Xunit;

namespace MeshHunter.Tests;

public sealed class MeshUvTests
{
    [Fact]
    public void ReadsObjTextureCoordinatesAndSplitsVerticesAtUvSeams()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "uv-seam.obj");
        File.WriteAllText(path, """
            v 0 0 0
            v 1 0 0
            v 1 1 0
            v 0 1 0
            vt 0 0
            vt 1 0
            vt 1 1
            vt 0 1
            vt 0.25 0.25
            f 1/1 2/2 3/3
            f 1/5 3/3 4/4
            """);

        var mesh = ObjMeshReader.Read(path);

        Assert.Equal(5, mesh.Vertices.Count);
        Assert.Equal(new[] { 0, 1, 2, 3, 2, 4 }, mesh.Triangles);
        Assert.Equal((0.25, 0.25), mesh.TextureCoordinates[3]);
        Assert.Equal(new (double U, double V)[] { (0, 0), (1, 0), (1, 1), (0.25, 0.25), (0, 1) },
            mesh.TextureCoordinates.Select(value => value!.Value));
    }

    [Fact]
    public void ReadsObjObjectGroupsAndMtlMaterialProperties()
    {
        using var temp = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "vehicle.mtl"), """
            newmtl paint
            Kd 0.8 0.2 0.1
            Ns 98
            map_Kd body.png
            newmtl glass
            Kd 0.1 0.2 0.9
            d 0.5
            """);
        var path = Path.Combine(temp.Path, "vehicle.obj");
        File.WriteAllText(path, """
            mtllib vehicle.mtl
            o Vehicle
            g Body
            usemtl paint
            v 0 0 0
            v 1 0 0
            v 0 1 0
            v 0 0 1
            v 1 0 1
            v 0 1 1
            vt 0 0
            vt 1 0
            vt 0 1
            f 1/1 2/2 3/3
            g Glass
            usemtl glass
            f 4/1 5/2 6/3
            """);

        var mesh = ObjMeshReader.Read(path);

        Assert.Equal(new[] { "Body", "Glass" }, mesh.Groups.Select(group => group.Name));
        Assert.All(mesh.Groups, group => Assert.Equal("Vehicle", group.ObjectName));
        Assert.Equal(new[] { "paint", "glass" }, mesh.Groups.Select(group => group.MaterialName));
        Assert.Equal((0.8, 0.2, 0.1, 1d), mesh.GetMaterial("paint").BaseColorFactor);
        Assert.Equal("body.png", mesh.GetMaterial("paint").BaseColorTexture);
        Assert.Equal(0.5, mesh.GetMaterial("glass").BaseColorFactor.A);
        Assert.Equal(6, mesh.TextureCoordinates.Count);
    }

    [Fact]
    public void ExportsObjGroupsMaterialsAndUvsAndCanReadThemBack()
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "vehicle.obj");
        var mesh = CreateGroupedMesh();

        new ObjExporter().Export(mesh, path);

        var obj = File.ReadAllText(path);
        var mtl = File.ReadAllText(Path.ChangeExtension(path, ".mtl"));
        Assert.Contains("o Vehicle", obj);
        Assert.Contains("g Body", obj);
        Assert.Contains("g Glass", obj);
        Assert.Contains("usemtl paint", obj);
        Assert.Contains("usemtl glass", obj);
        Assert.Contains("newmtl paint", mtl);
        Assert.Contains("map_Kd body.png", mtl);

        var imported = ObjMeshReader.Read(path);
        Assert.Equal(mesh.Groups.Select(group => group.Name), imported.Groups.Select(group => group.Name));
        Assert.Equal(mesh.Groups.Select(group => group.MaterialName), imported.Groups.Select(group => group.MaterialName));
        Assert.Equal(mesh.TextureCoordinates, imported.TextureCoordinates);
        Assert.Equal(mesh.GetMaterial("paint").BaseColorFactor, imported.GetMaterial("paint").BaseColorFactor);
    }

    [Theory]
    [InlineData(".gltf")]
    [InlineData(".glb")]
    public void ExportsSeparateNamedMeshGroupsWithMaterialsAndUvs(string extension)
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "vehicle" + extension);
        new GltfExporter().Export(CreateGroupedMesh(), path);

        var (document, binary) = ReadGltf(path);
        using (document)
        {
            var root = document.RootElement;
            Assert.Equal(2, root.GetProperty("meshes").GetArrayLength());
            Assert.Equal(2, root.GetProperty("materials").GetArrayLength());
            Assert.Equal("paint", root.GetProperty("materials")[0].GetProperty("name").GetString());
            Assert.Equal("glass", root.GetProperty("materials")[1].GetProperty("name").GetString());
            var parent = root.GetProperty("nodes")[0];
            Assert.Equal("Vehicle", parent.GetProperty("name").GetString());
            Assert.Equal(2, parent.GetProperty("children").GetArrayLength());

            var expectedNames = new[] { "Body", "Glass" };
            for (var index = 0; index < expectedNames.Length; index++)
            {
                var node = root.GetProperty("nodes")[index + 1];
                Assert.Equal(expectedNames[index], node.GetProperty("name").GetString());
                var meshIndex = node.GetProperty("mesh").GetInt32();
                var mesh = root.GetProperty("meshes")[meshIndex];
                Assert.Equal(expectedNames[index], mesh.GetProperty("name").GetString());
                var primitive = mesh.GetProperty("primitives")[0];
                Assert.Equal(index, primitive.GetProperty("material").GetInt32());
                var uvAccessor = primitive.GetProperty("attributes").GetProperty("TEXCOORD_0").GetInt32();
                var accessor = root.GetProperty("accessors")[uvAccessor];
                var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
                var offset = view.GetProperty("byteOffset").GetInt32();
                var actual = new float[6];
                for (var component = 0; component < actual.Length; component++)
                {
                    actual[component] = BitConverter.Int32BitsToSingle(
                        BinaryPrimitives.ReadInt32LittleEndian(binary.AsSpan(offset + component * sizeof(float))));
                }
                Assert.Equal(new[] { 0f, 0f, 1f, 0f, 0f, 1f }, actual);
            }
        }
    }

    [Theory]
    [InlineData(".gltf")]
    [InlineData(".glb")]
    public void ExportsTextureCoordinatesInGltfAndGlb(string extension)
    {
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "triangle" + extension);
        var mesh = new ObjMesh();
        mesh.Vertices.AddRange([(0, 0, 0), (1, 0, 0), (0, 1, 0)]);
        mesh.TextureCoordinates.AddRange([(0.125, 0.25), (0.75, 0.5), (1, 0.875)]);
        mesh.Triangles.AddRange([0, 1, 2]);

        new GltfExporter().Export(mesh, path);

        var (document, binary) = ReadGltf(path);
        using (document)
        {
            var primitive = document.RootElement.GetProperty("meshes")[0].GetProperty("primitives")[0];
            var uvAccessorIndex = primitive.GetProperty("attributes").GetProperty("TEXCOORD_0").GetInt32();
            var accessor = document.RootElement.GetProperty("accessors")[uvAccessorIndex];
            Assert.Equal("VEC2", accessor.GetProperty("type").GetString());
            Assert.Equal(3, accessor.GetProperty("count").GetInt32());
            var view = document.RootElement.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
            var offset = view.GetProperty("byteOffset").GetInt32();
            var actual = new float[6];
            for (var index = 0; index < actual.Length; index++)
                actual[index] = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(binary.AsSpan(offset + index * 4)));
            Assert.Equal(new float[] { 0.125f, 0.25f, 0.75f, 0.5f, 1f, 0.875f }, actual);
        }
    }

    [Fact]
    public void ImportsNfsM3gVertexBuffersTriangleStripsAndUvCoordinates()
    {
        var mesh = NfsNoLimitsM3gReader.Read(CreateM3gMeshContainer());

        Assert.Equal(new (double X, double Y, double Z)[] { (0, 0, 0), (1, 0, 0), (0, 1, 0) }, mesh.Vertices);
        Assert.Equal(new (double U, double V)[] { (0, 0), (1, 0), (0, 1) },
            mesh.TextureCoordinates.Select(value => value!.Value));
        Assert.Equal(new[] { 0, 1, 2, 2, 1, 0 }, mesh.Triangles);
        Assert.Equal("DefaultMaterial", Assert.Single(mesh.Groups).MaterialName);
        Assert.Equal(MeshMaterial.DefaultName, Assert.Single(mesh.Materials).Name);
    }

    [Fact]
    public void ImportsNfsObjectGroupsAndAppearanceMaterialAssignments()
    {
        var mesh = NfsNoLimitsM3gReader.Read(CreateGroupedM3gContainer());

        Assert.Equal(2, mesh.Groups.Count);
        Assert.All(mesh.Groups, group => Assert.Equal("Chassis", group.ObjectName));
        Assert.Equal(new[] { "Chassis_Submesh_1", "Chassis_Submesh_2" },
            mesh.Groups.Select(group => group.Name));
        Assert.Equal(new[] { "red_paint", "blue_glass" }, mesh.Groups.Select(group => group.MaterialName));
        Assert.Equal((1d, 0d, 0d, 1d), mesh.GetMaterial("red_paint").BaseColorFactor);
        Assert.Equal((0d, 0d, 1d, 0.5d), mesh.GetMaterial("blue_glass").BaseColorFactor);
    }

    private static ObjMesh CreateGroupedMesh()
    {
        var mesh = new ObjMesh();
        mesh.Vertices.AddRange([
            (0d, 0d, 0d), (1d, 0d, 0d), (0d, 1d, 0d),
            (0d, 0d, 1d), (1d, 0d, 1d), (0d, 1d, 1d)
        ]);
        mesh.TextureCoordinates.AddRange([
            (0d, 0d), (1d, 0d), (0d, 1d),
            (0d, 0d), (1d, 0d), (0d, 1d)
        ]);
        mesh.Triangles.AddRange([0, 1, 2, 3, 4, 5]);
        mesh.Materials.Add(new MeshMaterial("paint")
        {
            BaseColorFactor = (0.8, 0.2, 0.1, 1),
            RoughnessFactor = 0.5,
            BaseColorTexture = "body.png"
        });
        mesh.Materials.Add(new MeshMaterial("glass")
        {
            BaseColorFactor = (0.1, 0.2, 0.9, 0.5),
            RoughnessFactor = 0.25,
            BaseColorTexture = "glass.png"
        });
        mesh.Groups.Add(new MeshGroup("Vehicle", "Body", "paint", 0, 3));
        mesh.Groups.Add(new MeshGroup("Vehicle", "Glass", "glass", 3, 3));
        return mesh;
    }

    private static (JsonDocument Document, byte[] Binary) ReadGltf(string path)
    {
        var file = File.ReadAllBytes(path);
        if (Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            var document = JsonDocument.Parse(file);
            var uri = document.RootElement.GetProperty("buffers")[0].GetProperty("uri").GetString()!;
            return (document, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, uri)));
        }

        var jsonLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(12)));
        var json = JsonDocument.Parse(file.AsMemory(20, jsonLength));
        var binaryChunkOffset = 20 + jsonLength;
        var binaryLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(file.AsSpan(binaryChunkOffset)));
        return (json, file.AsSpan(binaryChunkOffset + 8, binaryLength).ToArray());
    }

    private static byte[] CreateM3gMeshContainer()
    {
        using var objects = new MemoryStream();
        using (var writer = new BinaryWriter(objects, Encoding.ASCII, leaveOpen: true))
        {
            WriteObject(writer, 20, CreateVertexArray(3,
            [
                (0f, 0f, 0f),
                (1f, 0f, 0f),
                (0f, 1f, 0f)
            ]));
            WriteObject(writer, 20, CreateVertexArray(2,
            [
                (0f, 0f),
                (1f, 0f),
                (0f, 1f)
            ]));
            WriteObject(writer, 21, CreateVertexBuffer());
            WriteObject(writer, 11, CreateTriangleStrip());
            using var mesh = new MemoryStream();
            using (var meshWriter = new BinaryWriter(mesh, Encoding.ASCII, leaveOpen: true))
            {
                meshWriter.Write(3u);
                meshWriter.Write(1u);
                meshWriter.Write(4u);
                meshWriter.Write(0u);
            }
            WriteObject(writer, 14, mesh.ToArray());
        }

        using var m3g = new MemoryStream();
        using (var writer = new BinaryWriter(m3g, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(new byte[] { 0xAB, 0x49, 0x4D, 0x33, 0x4D, 0x33, 0x47, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A });
            writer.Write((byte)0);
            writer.Write(checked((uint)objects.Length + 13));
            writer.Write(checked((uint)objects.Length));
            writer.Write(objects.ToArray());
            writer.Write(0u);
        }

        return WrapM3g(m3g.ToArray());
    }

    private static byte[] CreateGroupedM3gContainer()
    {
        using var objects = new MemoryStream();
        using (var writer = new BinaryWriter(objects, Encoding.ASCII, leaveOpen: true))
        {
            WriteObject(writer, 20, CreateVertexArray(3,
            [
                (0f, 0f, 0f),
                (1f, 0f, 0f),
                (0f, 1f, 0f)
            ]));
            WriteObject(writer, 20, CreateVertexArray(2,
            [
                (0f, 0f),
                (1f, 0f),
                (0f, 1f)
            ]));
            WriteObject(writer, 21, CreateVertexBuffer());
            WriteObject(writer, 101, CreateIndexBuffer([0, 1, 2]));
            WriteObject(writer, 101, CreateIndexBuffer([0, 2, 1]));
            WriteObject(writer, 3, CreateAppearance("red_paint", (1f, 0f, 0f, 1f)));
            WriteObject(writer, 3, CreateAppearance("blue_glass", (0f, 0f, 1f, 0.5f)));
            WriteObject(writer, 100, CreateSubmesh(4, 6));
            WriteObject(writer, 100, CreateSubmesh(5, 7));
            WriteObject(writer, 14, CreateM3gMesh(3, [8, 9]));
            WriteObject(writer, 9, CreateM3gGroup("Chassis", [10]));
        }

        using var m3g = new MemoryStream();
        using (var writer = new BinaryWriter(m3g, Encoding.ASCII, leaveOpen: true))
        {
            writer.Write(new byte[] { 0xAB, 0x49, 0x4D, 0x33, 0x4D, 0x33, 0x47, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A });
            writer.Write((byte)0);
            writer.Write(checked((uint)objects.Length + 13));
            writer.Write(checked((uint)objects.Length));
            writer.Write(objects.ToArray());
            writer.Write(0u);
        }
        return WrapM3g(m3g.ToArray());
    }

    private static byte[] WrapM3g(byte[] data)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(data);
        var result = new byte[6 + compressed.Length];
        result[0] = 0x1F;
        result[1] = 0x8C;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2), checked((uint)data.Length));
        compressed.ToArray().CopyTo(result, 6);
        return result;
    }

    private static byte[] CreateIndexBuffer(IReadOnlyList<uint> indices)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(new byte[12]);
        writer.Write((byte)128);
        writer.Write(checked((uint)indices.Count));
        foreach (var index in indices)
            writer.Write(index);
        return stream.ToArray();
    }

    private static byte[] CreateAppearance(string name, (float R, float G, float B, float A) color)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(2u);
        var nameBytes = Encoding.ASCII.GetBytes(name);
        writer.Write(0u);
        writer.Write(checked((uint)nameBytes.Length));
        writer.Write(nameBytes);
        writer.Write(601u);
        writer.Write(16u);
        writer.Write(color.R);
        writer.Write(color.G);
        writer.Write(color.B);
        writer.Write(color.A);
        writer.Write(new byte[24]);
        return stream.ToArray();
    }

    private static byte[] CreateSubmesh(uint indexBufferId, uint appearanceId)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(new byte[8]);
        writer.Write(0u);
        writer.Write(indexBufferId);
        writer.Write(appearanceId);
        return stream.ToArray();
    }

    private static byte[] CreateM3gMesh(uint vertexBufferId, IReadOnlyList<uint> submeshIds)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(vertexBufferId);
        writer.Write(checked((uint)submeshIds.Count));
        foreach (var id in submeshIds)
            writer.Write(id);
        return stream.ToArray();
    }

    private static byte[] CreateM3gGroup(string name, IReadOnlyList<uint> children)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        var nameBytes = Encoding.ASCII.GetBytes(name);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(1u);
        writer.Write(0u);
        writer.Write(checked((uint)nameBytes.Length));
        writer.Write(nameBytes);
        writer.Write((byte)0);
        writer.Write((byte)0);
        writer.Write(new byte[7]);
        writer.Write((byte)0);
        writer.Write(checked((uint)children.Count));
        foreach (var child in children)
            writer.Write(child);
        return stream.ToArray();
    }

    private static byte[] CreateVertexArray(int componentCount, IReadOnlyList<float[]> vertices)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write((byte)4);
        writer.Write(checked((byte)componentCount));
        writer.Write((byte)0);
        writer.Write(checked((ushort)vertices.Count));
        foreach (var vertex in vertices)
            foreach (var value in vertex)
                writer.Write(value);
        return stream.ToArray();
    }

    private static byte[] CreateVertexArray(int componentCount, IReadOnlyList<(float X, float Y, float Z)> vertices) =>
        CreateVertexArray(componentCount, vertices.Select(vertex => new[] { vertex.X, vertex.Y, vertex.Z }).ToArray());

    private static byte[] CreateVertexArray(int componentCount, IReadOnlyList<(float U, float V)> vertices) =>
        CreateVertexArray(componentCount, vertices.Select(vertex => new[] { vertex.U, vertex.V }).ToArray());

    private static byte[] CreateVertexBuffer()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(uint.MaxValue);
        writer.Write(1u);
        writer.Write(0f);
        writer.Write(0f);
        writer.Write(0f);
        writer.Write(1f);
        writer.Write(0u);
        writer.Write(0u);
        writer.Write(1u);
        writer.Write(2u);
        writer.Write(0f);
        writer.Write(0f);
        writer.Write(0f);
        writer.Write(1f);
        return stream.ToArray();
    }

    private static byte[] CreateTriangleStrip()
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write((byte)128);
        writer.Write(6u);
        writer.Write(0u);
        writer.Write(1u);
        writer.Write(2u);
        writer.Write(2u);
        writer.Write(1u);
        writer.Write(0u);
        writer.Write(2u);
        writer.Write(3u);
        writer.Write(3u);
        return stream.ToArray();
    }

    private static void WriteObject(BinaryWriter writer, byte type, byte[] payload)
    {
        writer.Write(type);
        writer.Write(checked((uint)payload.Length));
        writer.Write(payload);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory() => Path = Directory.CreateTempSubdirectory().FullName;

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
