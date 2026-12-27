using System.Runtime.InteropServices;
using System.Buffers.Binary;
using SkiaSharp;

namespace MeshHunter.Services;

public static class WebpTextureReader
{
    private const int MaxFileSize = 256 * 1024 * 1024;
    private const long MaxPixelCount = 64_000_000;

    public static TextureImage Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 12 || file.Length > MaxFileSize)
            throw new InvalidDataException("WebP file size is outside the supported safety limits.");

        Span<byte> header = stackalloc byte[12];
        using (var stream = File.OpenRead(path))
        {
            if (stream.Read(header) != header.Length ||
                !header[..4].SequenceEqual("RIFF"u8) ||
                !header[8..].SequenceEqual("WEBP"u8) ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) < 4 ||
                BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 8L > file.Length)
            {
                throw new InvalidDataException("WebP RIFF header is malformed or incomplete.");
            }
        }

        var bounds = SKBitmap.DecodeBounds(path);
        if (bounds.Width <= 0 || bounds.Height <= 0 ||
            (long)bounds.Width * bounds.Height > MaxPixelCount)
        {
            throw new InvalidDataException("WebP image dimensions are outside the supported safety limits.");
        }

        using var source = SKBitmap.Decode(path)
            ?? throw new InvalidDataException("WebP image data could not be decoded.");
        if (source.Width != bounds.Width || source.Height != bounds.Height ||
            (long)source.Width * source.Height > MaxPixelCount)
        {
            throw new InvalidDataException("WebP image dimensions are outside the supported safety limits.");
        }

        using var bitmap = source.Copy(SKColorType.Bgra8888)
            ?? throw new InvalidDataException("WebP pixel data could not be converted to BGRA.");

        var pixels = new byte[checked(source.Width * source.Height * 4)];
        for (var row = 0; row < source.Height; row++)
        {
            Marshal.Copy(
                IntPtr.Add(bitmap.GetPixels(), row * bitmap.RowBytes),
                pixels,
                row * source.Width * 4,
                source.Width * 4);
        }

        return new TextureImage(source.Width, source.Height, pixels);
    }
}
