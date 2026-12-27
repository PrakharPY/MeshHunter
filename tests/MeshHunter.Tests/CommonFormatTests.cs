using System.Buffers.Binary;
using System.Text;
using MeshHunter.Models;
using MeshHunter.Services;
using SkiaSharp;
using Xunit;

namespace MeshHunter.Tests;

public sealed class CommonFormatTests
{
    [Fact]
    public void ReadsAsciiStlSolidsAsSeparateGroupsAndExportsThem()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "sample.stl");
        File.WriteAllText(source, """
            solid shell
              facet normal 0 0 1
                outer loop
                  vertex 0 0 0
                  vertex 1 0 0
                  vertex 0 1 0
                endloop
              endfacet
            endsolid shell
            solid glass
              facet normal 0 0 1
                outer loop
                  vertex 0 0 1
                  vertex 1 0 1
                  vertex 0 1 1
                endloop
              endfacet
            endsolid glass
            """);

        var asset = Assert.Single(new AssetAnalyzer().Analyze([source], workspace.Path));
        var mesh = MeshFormatReader.Read(asset.Path);

        Assert.Equal(AssetKind.Mesh, asset.Kind);
        Assert.Equal(2, mesh.Groups.Count);
        Assert.Equal(new[] { "shell", "glass" }, mesh.Groups.Select(group => group.Name));
        Assert.Equal(6, mesh.Triangles.Count);

        var exported = Path.Combine(workspace.Path, "roundtrip.obj");
        new ObjExporter().Export(mesh, exported);
        var roundtrip = MeshFormatReader.Read(exported);
        Assert.Equal(mesh.Groups.Select(group => group.Name), roundtrip.Groups.Select(group => group.Name));
    }

    [Fact]
    public void ReadsBinaryStlAndRejectsTruncatedBinaryData()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "binary.stl");
        File.WriteAllBytes(source, CreateBinaryStl());

        var mesh = StlMeshReader.Read(source);
        Assert.Equal(3, mesh.Vertices.Count);
        Assert.Equal(new[] { 0, 1, 2 }, mesh.Triangles);

        File.WriteAllBytes(source, CreateBinaryStl()[..^1]);
        Assert.False(StlMeshReader.TryRead(source, out _));
    }

    [Fact]
    public void ReadsAsciiPlyUvsAndFaceMaterialGroupsThroughObjExport()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "sample.ply");
        File.WriteAllText(source, """
            ply
            format ascii 1.0
            comment synthetic format test
            element vertex 4
            property float x
            property float y
            property float z
            property float u
            property float v
            element face 2
            property list uchar int vertex_indices
            property int material_index
            end_header
            0 0 0 0 0
            1 0 0 1 0
            1 1 0 1 1
            0 1 0 0 1
            3 0 1 2 4
            3 0 2 3 9
            """);

        var asset = Assert.Single(new AssetAnalyzer().Analyze([source], workspace.Path));
        var mesh = MeshFormatReader.Read(asset.Path);

        Assert.Equal(AssetKind.Mesh, asset.Kind);
        Assert.Equal(4, mesh.Vertices.Count);
        Assert.Equal(4, mesh.TextureCoordinates.Count);
        Assert.Equal(new[] { "Material_4", "Material_9" }, mesh.Groups.Select(group => group.MaterialName));
        Assert.Equal(new[] { "Material_4", "Material_9" }, mesh.Materials.Select(material => material.Name));

        var exported = Path.Combine(workspace.Path, "roundtrip.obj");
        new ObjExporter().Export(mesh, exported);
        var roundtrip = MeshFormatReader.Read(exported);
        Assert.Equal(mesh.TextureCoordinates, roundtrip.TextureCoordinates);
        Assert.Equal(mesh.Groups.Select(group => group.MaterialName), roundtrip.Groups.Select(group => group.MaterialName));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadsLittleAndBigEndianBinaryPly(bool bigEndian)
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "binary.ply");
        File.WriteAllBytes(path, CreateBinaryPly(bigEndian));

        var mesh = PlyMeshReader.Read(path);

        Assert.Equal(3, mesh.Vertices.Count);
        Assert.Equal(new[] { 0, 1, 2 }, mesh.Triangles);
        Assert.Equal("Material_7", Assert.Single(mesh.Groups).MaterialName);
    }

    [Fact]
    public void RejectsPlyFacesWithOutOfRangeVertexReferences()
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "broken.ply");
        File.WriteAllText(path, """
            ply
            format ascii 1.0
            element vertex 3
            property float x
            property float y
            property float z
            element face 1
            property list uchar int vertex_indices
            end_header
            0 0 0
            1 0 0
            0 1 0
            3 0 1 3
            """);

        Assert.False(PlyMeshReader.TryRead(path, out _));
        Assert.Equal(AssetKind.Other, Assert.Single(new AssetAnalyzer().Analyze([path], workspace.Path)).Kind);
    }

    [Fact]
    public void ImportsExportedGltfJsonWithExternalBufferAndRejectsEscapingUris()
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "sample.gltf");
        var source = CreateTexturedMesh();
        new GltfExporter().Export(source, path);

        var asset = Assert.Single(new AssetAnalyzer().Analyze([path], workspace.Path));
        var mesh = MeshFormatReader.Read(asset.Path);
        Assert.Equal(AssetKind.Mesh, asset.Kind);
        Assert.Equal(source.Vertices.Count, mesh.Vertices.Count);
        Assert.Equal(source.TextureCoordinates, mesh.TextureCoordinates);
        Assert.Equal(source.Groups.Select(group => group.Name), mesh.Groups.Select(group => group.Name));
        Assert.Equal("paint", mesh.Groups[0].MaterialName);

        var json = File.ReadAllText(path).Replace("sample.bin", "../outside.bin", StringComparison.Ordinal);
        File.WriteAllText(path, json);
        Assert.False(GltfMeshReader.TryRead(path, out _));
    }

    [Fact]
    public void RecognizesAndDecodesWebpTextureForPreview()
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "sample.webp");
        using var bitmap = new SKBitmap(1, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.SetPixel(0, 0, new SKColor(240, 32, 16, 255));
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Webp, 100)
            ?? throw new InvalidOperationException("The WebP test fixture could not be encoded.");
        File.WriteAllBytes(path, encoded.ToArray());

        var asset = Assert.Single(new AssetAnalyzer().Analyze([path], workspace.Path));
        var decoded = WebpTextureReader.Read(asset.Path);

        Assert.Equal(AssetKind.Texture, asset.Kind);
        Assert.Equal("WEBP", asset.Format);
        Assert.Equal(1, decoded.Width);
        Assert.Equal(1, decoded.Height);
        Assert.Equal(4, decoded.BgraPixels.Length);
        Assert.True(decoded.BgraPixels[2] > 200);
        Assert.True(decoded.BgraPixels[1] < 80);
        Assert.True(decoded.BgraPixels[0] < 80);
        Assert.Equal((byte)255, decoded.BgraPixels[3]);

        File.WriteAllBytes(path, "not a webp"u8.ToArray());
        Assert.Throws<InvalidDataException>(() => WebpTextureReader.Read(path));
    }

    private static byte[] CreateBinaryStl()
    {
        var data = new byte[134];
        "MeshHunter test"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(80), 1);
        var offset = 84 + 12;
        foreach (var value in new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f })
        {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset), BitConverter.SingleToInt32Bits(value));
            offset += sizeof(float);
        }
        return data;
    }

    private static byte[] CreateBinaryPly(bool bigEndian)
    {
        var header = Encoding.ASCII.GetBytes($"""
            ply
            format binary_{(bigEndian ? "big" : "little")}_endian 1.0
            element vertex 3
            property float x
            property float y
            property float z
            element face 1
            property list uchar int vertex_indices
            property ushort material_index
            end_header
            """.TrimEnd('\r', '\n') + "\n");
        using var stream = new MemoryStream();
        stream.Write(header);
            var bytes = new byte[4];
        foreach (var value in new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f })
        {
            var bits = BitConverter.SingleToInt32Bits(value);
            if (bigEndian)
                BinaryPrimitives.WriteInt32BigEndian(bytes, bits);
            else
                BinaryPrimitives.WriteInt32LittleEndian(bytes, bits);
            stream.Write(bytes);
        }
        stream.WriteByte(3);
        foreach (var index in new[] { 0, 1, 2 })
        {
            if (bigEndian)
                BinaryPrimitives.WriteInt32BigEndian(bytes, index);
            else
                BinaryPrimitives.WriteInt32LittleEndian(bytes, index);
            stream.Write(bytes);
        }
            var material = new byte[2];
        if (bigEndian)
            BinaryPrimitives.WriteUInt16BigEndian(material, 7);
        else
            BinaryPrimitives.WriteUInt16LittleEndian(material, 7);
        stream.Write(material);
        return stream.ToArray();
    }

    private static ObjMesh CreateTexturedMesh()
    {
        var mesh = new ObjMesh();
        mesh.Vertices.AddRange([(0d, 0d, 0d), (1d, 0d, 0d), (0d, 1d, 0d)]);
        mesh.TextureCoordinates.AddRange([(0d, 0d), (1d, 0d), (0d, 1d)]);
        mesh.Triangles.AddRange([0, 1, 2]);
        mesh.Groups.Add(new MeshGroup("object", "group", "paint", 0, 3));
        mesh.Materials.Add(new MeshMaterial("paint"));
        return mesh;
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
