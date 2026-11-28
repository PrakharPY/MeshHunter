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

        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(m3g.ToArray());
        var result = new byte[6 + compressed.Length];
        result[0] = 0x1F;
        result[1] = 0x8C;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2), checked((uint)m3g.Length));
        compressed.ToArray().CopyTo(result, 6);
        return result;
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
