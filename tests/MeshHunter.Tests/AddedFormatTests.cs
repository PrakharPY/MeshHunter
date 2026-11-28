using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MeshHunter.Models;
using MeshHunter.Services;
using Xunit;

namespace MeshHunter.Tests;

public sealed class AddedFormatTests
{
    [Fact]
    public void ReadsUncompressedTgaPixelsInTopLeftOrder()
    {
        var image = TgaTextureReader.Read(CreateTga(2, 2, 2, 24, 0,
        [
            255, 0, 0, 255, 255, 255,
            0, 0, 255, 0, 255, 0
        ]));

        Assert.Equal(2, image.Width);
        Assert.Equal(2, image.Height);
        Assert.Equal(new byte[]
        {
            0, 0, 255, 255, 0, 255, 0, 255,
            255, 0, 0, 255, 255, 255, 255, 255
        }, image.BgraPixels);
    }

    [Fact]
    public void ReadsRunLengthEncodedGrayscaleTga()
    {
        var image = TgaTextureReader.Read(CreateTga(3, 1, 11, 8, 0, [0x82, 0x7F]));

        Assert.Equal(new byte[]
        {
            0x7F, 0x7F, 0x7F, 0xFF,
            0x7F, 0x7F, 0x7F, 0xFF,
            0x7F, 0x7F, 0x7F, 0xFF
        }, image.BgraPixels);
    }

    [Fact]
    public void RejectsTgaRlePacketsThatExceedImageBounds()
    {
        var data = CreateTga(2, 1, 10, 24, 0, [0x82, 0, 0, 0]);

        Assert.Throws<InvalidDataException>(() => TgaTextureReader.Read(data));
    }

    [Fact]
    public void DetectsTgaTexturesForSelectionPreviewAndOriginalExport()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "sample.tga");
        File.WriteAllBytes(source, CreateTga(1, 1, 2, 24, 0, [1, 2, 3]));

        var asset = Assert.Single(new AssetAnalyzer().Analyze([source], workspace.Path));

        Assert.Equal(AssetKind.Texture, asset.Kind);
        Assert.Equal("TGA", asset.Format);
        Assert.Equal(source, asset.Path);
    }

    [Fact]
    public void RecognizesAndPreviewsTextureImagesEmbeddedInSba()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "texture.sba");
        File.WriteAllBytes(source, Encoding.ASCII.GetBytes("SBIN").Concat(CreatePng()).Concat(CreatePng()).ToArray());

        var asset = Assert.Single(new AssetAnalyzer().Analyze([source], workspace.Path));

        Assert.Equal(AssetKind.Texture, asset.Kind);
        Assert.Equal("NFS No Limits SBA", asset.Format);
        Assert.Equal(source, asset.Path);
        Assert.NotNull(asset.PreviewPath);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(asset.PreviewPath!).Take(4).ToArray());
        Assert.Contains("2 structurally validated", asset.Description);
    }

    [Fact]
    public void ValidatesNfsM3gWrapperAndDeclaredDecodedLength()
    {
        using var workspace = new TemporaryDirectory();
        var data = CreateM3gContainer();
        var path = Path.Combine(workspace.Path, "sample.m3g");
        File.WriteAllBytes(path, data);

        Assert.True(NfsNoLimitsM3gReader.IsValidContainer(path));
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(2), 1);
        File.WriteAllBytes(path, data);
        Assert.False(NfsNoLimitsM3gReader.IsValidContainer(path));
    }

    [Fact]
    public void RecognizesNfsBinAsNonMeshMetadata()
    {
        using var workspace = new TemporaryDirectory();
        var source = Path.Combine(workspace.Path, "companion.bin");
        var data = new byte[12];
        "FORM"u8.CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), 4);
        "MSTR"u8.CopyTo(data.AsSpan(8));
        File.WriteAllBytes(source, data);

        var asset = Assert.Single(new AssetAnalyzer().Analyze([source], workspace.Path));

        Assert.Equal(AssetKind.Other, asset.Kind);
        Assert.Equal("NFS No Limits BIN (FORM/MSTR)", asset.Format);
        Assert.Contains("not required to read", asset.Description);
    }

    private static byte[] CreateTga(int width, int height, byte imageType, byte bitsPerPixel, byte descriptor, byte[] pixels)
    {
        var data = new byte[18 + pixels.Length];
        data[2] = imageType;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), checked((ushort)width));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), checked((ushort)height));
        data[16] = bitsPerPixel;
        data[17] = descriptor;
        pixels.CopyTo(data, 18);
        return data;
    }

    private static byte[] CreatePng()
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header, 1);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 1);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(stream, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(new byte[] { 0, 32, 64, 96, 255 });
        WritePngChunk(stream, "IDAT"u8, compressed.ToArray());
        WritePngChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, byte[] payload)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, checked((uint)payload.Length));
        stream.Write(length);
        stream.Write(type);
        stream.Write(payload);

        var crc = uint.MaxValue;
        foreach (var value in type)
            crc = UpdateCrc(crc, value);
        foreach (var value in payload)
            crc = UpdateCrc(crc, value);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, ~crc);
        stream.Write(crcBytes);
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= value;
        for (var bit = 0; bit < 8; bit++)
            crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        return crc;
    }

    private static byte[] CreateM3gContainer()
    {
        byte[] payload = [0xAB, 0x49, 0x4D, 0x33, 0x4D, 0x33, 0x47, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(payload);

        var result = new byte[6 + compressed.Length];
        result[0] = 0x1F;
        result[1] = 0x8C;
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(2), checked((uint)payload.Length));
        compressed.ToArray().CopyTo(result, 6);
        return result;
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
