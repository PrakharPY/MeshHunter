namespace MeshHunter.Services;

public sealed record TextureImage(int Width, int Height, byte[] BgraPixels);

public static class TgaTextureReader
{
    private const int HeaderSize = 18;
    private const long MaxPixelCount = 64_000_000;

    public static TextureImage Read(string path)
    {
        var length = new FileInfo(path).Length;
        if (length < HeaderSize || length > 256L * 1024 * 1024)
            throw new InvalidDataException("TGA file size is outside the supported safety limits.");

        return Read(File.ReadAllBytes(path));
    }

    public static TextureImage Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
            throw new InvalidDataException("TGA header is truncated.");
        if (data.Length > 256 * 1024 * 1024)
            throw new InvalidDataException("TGA file exceeds the 256 MiB input safety limit.");

        var idLength = data[0];
        var colorMapType = data[1];
        var imageType = data[2];
        var width = data[12] | data[13] << 8;
        var height = data[14] | data[15] << 8;
        var bitsPerPixel = data[16];
        var descriptor = data[17];
        var grayscale = imageType is 3 or 11;
        var rle = imageType is 10 or 11;

        if (colorMapType != 0 || imageType is not (2 or 3 or 10 or 11) ||
            width == 0 || height == 0 || (long)width * height > MaxPixelCount ||
            descriptor >> 6 != 0 ||
            grayscale && bitsPerPixel != 8 ||
            !grayscale && bitsPerPixel is not (24 or 32) ||
            bitsPerPixel == 32 && (descriptor & 0x0F) is not (0 or 8))
            throw new InvalidDataException("TGA uses an unsupported color map, pixel type, or image layout.");

        var pixelCount = checked(width * height);
        var output = new byte[checked(pixelCount * 4)];
        var bytesPerPixel = bitsPerPixel / 8;
        var position = HeaderSize + idLength;
        if (position > data.Length)
            throw new InvalidDataException("TGA image identifier extends beyond the file.");

        var written = 0;
        while (written < pixelCount)
        {
            var runLength = 1;
            var runPixel = false;
            if (rle)
            {
                if (position >= data.Length)
                    throw new InvalidDataException("TGA RLE packet header is truncated.");
                var packet = data[position++];
                runLength = (packet & 0x7F) + 1;
                runPixel = (packet & 0x80) != 0;
                if (runLength > pixelCount - written)
                    throw new InvalidDataException("TGA RLE packet exceeds the image dimensions.");
            }

            var sourcePixelCount = runPixel ? 1 : runLength;
            if ((long)position + (long)sourcePixelCount * bytesPerPixel > data.Length)
                throw new InvalidDataException("TGA pixel data is truncated.");

            for (var runIndex = 0; runIndex < runLength; runIndex++)
            {
                var sourceOffset = position + (runPixel ? 0 : runIndex * bytesPerPixel);
                var sourceIndex = written + runIndex;
                var row = sourceIndex / width;
                var column = sourceIndex % width;
                var x = (descriptor & 0x10) != 0 ? width - 1 - column : column;
                var y = (descriptor & 0x20) != 0 ? row : height - 1 - row;
                var targetOffset = checked((y * width + x) * 4);

                if (grayscale)
                {
                    var value = data[sourceOffset];
                    output[targetOffset] = value;
                    output[targetOffset + 1] = value;
                    output[targetOffset + 2] = value;
                    output[targetOffset + 3] = 255;
                }
                else
                {
                    output[targetOffset] = data[sourceOffset];
                    output[targetOffset + 1] = data[sourceOffset + 1];
                    output[targetOffset + 2] = data[sourceOffset + 2];
                    output[targetOffset + 3] = bitsPerPixel == 32 && (descriptor & 0x0F) == 8
                        ? data[sourceOffset + 3]
                        : (byte)255;
                }
            }

            position += sourcePixelCount * bytesPerPixel;
            written += runLength;
        }

        return new(width, height, output);
    }
}
