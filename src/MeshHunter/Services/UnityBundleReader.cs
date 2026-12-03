using System.Buffers.Binary;
using System.Text;
using SharpCompress.Compressors.LZMA;

namespace MeshHunter.Services;

internal sealed record UnityBundleContents(
    string Signature,
    int FormatVersion,
    string PlayerVersion,
    string EngineVersion,
    IReadOnlyList<UnityBundleFile> Files);

internal sealed record UnityBundleFile(string Name, byte[] Data);

internal static class UnityBundleReader
{
    private const int MaxInputSize = 512 * 1024 * 1024;
    private const int MaxExpandedSize = 1024 * 1024 * 1024;
    private const int MaxBundleEntries = 20_000;
    private const int MaxBlockCount = 100_000;
    private const int MaxStringLength = 16_384;

    public static bool HasBundleSignature(ReadOnlySpan<byte> data) =>
        data.StartsWith("UnityFS\0"u8) ||
        data.StartsWith("UnityWeb\0"u8) ||
        data.StartsWith("UnityRaw\0"u8);

    public static UnityBundleContents Read(string path)
    {
        var fileLength = new FileInfo(path).Length;
        if (fileLength < 16 || fileLength > MaxInputSize)
            throw new InvalidDataException("Unity bundle exceeds the 512 MiB input safety limit or is truncated.");

        var data = File.ReadAllBytes(path);
        var reader = new BundleReader(data);
        var signature = reader.ReadNullTerminatedString(MaxStringLength);
        if (signature is not ("UnityFS" or "UnityWeb" or "UnityRaw"))
            throw new InvalidDataException("The file does not have a supported Unity bundle signature.");

        var formatVersion = reader.ReadBigEndianInt32();
        var playerVersion = reader.ReadNullTerminatedString(MaxStringLength);
        var engineVersion = reader.ReadNullTerminatedString(MaxStringLength);
        if (formatVersion == 6)
            return ReadFileSystemBundle(data, reader, signature, formatVersion, playerVersion, engineVersion);
        if (signature is "UnityWeb" or "UnityRaw" && formatVersion == 3)
            return ReadWebBundle(data, reader, signature, formatVersion, playerVersion, engineVersion);

        throw new NotSupportedException(
            $"Unity bundle format {signature} version {formatVersion} is not supported; " +
            "this reader currently handles UnityWeb/UnityRaw v3 and UnityFS v6.");
    }

    private static UnityBundleContents ReadWebBundle(
        byte[] source,
        BundleReader reader,
        string signature,
        int formatVersion,
        string playerVersion,
        string engineVersion)
    {
        _ = reader.ReadBigEndianUInt32(); // minimum streamed bytes
        var headerSize = reader.ReadBigEndianUInt32();
        _ = reader.ReadBigEndianUInt32(); // number of levels to download before streaming
        var levelCount = reader.ReadBigEndianInt32();
        if (levelCount is < 1 or > 16)
            throw new InvalidDataException("UnityWeb bundle has an invalid level count.");

        reader.Skip(checked((levelCount - 1) * 8));
        var compressedSize = reader.ReadBigEndianUInt32();
        var declaredUncompressedSize = reader.ReadBigEndianUInt32();
        _ = reader.ReadBigEndianUInt32(); // complete file size
        _ = reader.ReadBigEndianUInt32(); // file info header size

        if (headerSize > source.Length || compressedSize > source.Length - headerSize)
            throw new InvalidDataException("UnityWeb bundle compressed data lies outside the file.");

        var compressed = source.AsSpan(checked((int)headerSize), checked((int)compressedSize));
        byte[] expanded;
        if (signature == "UnityWeb")
        {
            if (compressed.Length < 13)
                throw new InvalidDataException("UnityWeb LZMA stream is truncated.");
            var embeddedSize = BinaryPrimitives.ReadUInt64LittleEndian(compressed[5..13]);
            if (embeddedSize == 0 || embeddedSize > MaxExpandedSize ||
                declaredUncompressedSize != 0 && embeddedSize != declaredUncompressedSize)
                throw new InvalidDataException("UnityWeb LZMA stream declares an invalid expanded size.");

            expanded = DecompressLzma(
                compressed[..5],
                compressed[13..],
                checked((long)embeddedSize),
                "UnityWeb bundle");
        }
        else
        {
            if (declaredUncompressedSize > MaxExpandedSize ||
                compressed.Length != declaredUncompressedSize)
                throw new InvalidDataException("UnityRaw bundle has inconsistent content lengths.");
            expanded = compressed.ToArray();
        }

        var contents = new BundleReader(expanded);
        var entryCount = contents.ReadBigEndianBoundedCount(MaxBundleEntries, "UnityWeb entry");
        var entries = new List<UnityBundleFile>(entryCount);
        for (var index = 0; index < entryCount; index++)
        {
            var name = contents.ReadNullTerminatedString(MaxStringLength);
            var offset = contents.ReadBigEndianUInt32();
            var size = contents.ReadBigEndianUInt32();
            if (offset > expanded.Length || size > expanded.Length - offset)
                throw new InvalidDataException($"UnityWeb entry {index} lies outside the expanded data.");
            entries.Add(new(
                CreateSafeName(index, name),
                expanded.AsSpan(checked((int)offset), checked((int)size)).ToArray()));
        }

        return new(signature, formatVersion, playerVersion, engineVersion, entries);
    }

    private static UnityBundleContents ReadFileSystemBundle(
        byte[] source,
        BundleReader reader,
        string signature,
        int formatVersion,
        string playerVersion,
        string engineVersion)
    {
        var declaredBundleSize = reader.ReadBigEndianInt64();
        var compressedInfoSize = reader.ReadBigEndianUInt32();
        var uncompressedInfoSize = reader.ReadBigEndianUInt32();
        var flags = reader.ReadBigEndianUInt32();
        if (declaredBundleSize != source.Length ||
            compressedInfoSize > MaxExpandedSize ||
            uncompressedInfoSize > MaxExpandedSize ||
            (flags & 0x3F) > 4)
            throw new InvalidDataException("UnityFS header contains invalid bundle or block-info sizes.");

        var headerEnd = reader.Position;
        var infoAtEnd = (flags & 0x80) != 0;
        var infoOffset = infoAtEnd
            ? checked(source.Length - (int)compressedInfoSize)
            : headerEnd;
        if (infoOffset < headerEnd || infoOffset > source.Length - compressedInfoSize)
            throw new InvalidDataException("UnityFS block-info range lies outside the bundle.");

        var infoBytes = DecompressBlock(
            source.AsSpan(infoOffset, checked((int)compressedInfoSize)),
            checked((int)uncompressedInfoSize),
            checked((int)(flags & 0x3F)),
            "UnityFS block info");
        var info = new BundleReader(infoBytes);
        info.Skip(16); // uncompressed data hash
        var blockCount = info.ReadBigEndianBoundedCount(MaxBlockCount, "UnityFS block");
        var blocks = new List<BundleBlock>(blockCount);
        for (var index = 0; index < blockCount; index++)
        {
            var uncompressedSize = info.ReadBigEndianUInt32();
            var compressedSize = info.ReadBigEndianUInt32();
            var blockFlags = info.ReadBigEndianUInt16();
            if (formatVersion >= 9)
                _ = info.ReadBigEndianUInt64();

            if (uncompressedSize > MaxExpandedSize || compressedSize > MaxInputSize)
                throw new InvalidDataException($"UnityFS block {index} exceeds the supported size limit.");
            blocks.Add(new(
                checked((int)uncompressedSize),
                checked((int)compressedSize),
                blockFlags));
        }

        var entryCount = info.ReadBigEndianBoundedCount(MaxBundleEntries, "UnityFS directory entry");
        var directories = new List<UnityDirectoryEntry>(entryCount);
        for (var index = 0; index < entryCount; index++)
        {
            var offset = info.ReadBigEndianInt64();
            var size = info.ReadBigEndianInt64();
            var entryFlags = info.ReadBigEndianUInt32();
            var name = info.ReadNullTerminatedString(MaxStringLength);
            if (offset < 0 || size < 0 || offset > MaxExpandedSize || size > MaxExpandedSize - offset)
                throw new InvalidDataException($"UnityFS directory entry {index} has an invalid range.");
            directories.Add(new(offset, size, entryFlags, name));
        }

        var dataStart = infoAtEnd ? headerEnd : checked(headerEnd + (int)compressedInfoSize);
        var dataEnd = infoAtEnd ? infoOffset : source.Length;
        var expandedData = new MemoryStream();
        var compressedOffset = dataStart;
        foreach (var (block, index) in blocks.Select((block, index) => (block, index)))
        {
            if (block.CompressedSize > dataEnd - compressedOffset)
                throw new InvalidDataException($"UnityFS block {index} lies outside the data section.");
            if (block.UncompressedSize > MaxExpandedSize - expandedData.Length)
                throw new InvalidDataException("UnityFS expanded data exceeds the 1 GiB safety limit.");
            var decoded = DecompressBlock(
                source.AsSpan(compressedOffset, block.CompressedSize),
                block.UncompressedSize,
                block.Flags & 0x3F,
                $"UnityFS data block {index}");
            expandedData.Write(decoded);
            compressedOffset += block.CompressedSize;
        }

        if (compressedOffset != dataEnd || expandedData.Length > MaxExpandedSize)
            throw new InvalidDataException("UnityFS block table does not match the data section size.");

        var data = expandedData.ToArray();
        var entries = new List<UnityBundleFile>(entryCount);
        for (var index = 0; index < directories.Count; index++)
        {
            var entry = directories[index];
            if (entry.Offset > data.Length || entry.Size > data.Length - entry.Offset)
                throw new InvalidDataException($"UnityFS directory entry {index} lies outside expanded data.");
            entries.Add(new(
                CreateSafeName(index, entry.Name),
                data.AsSpan(checked((int)entry.Offset), checked((int)entry.Size)).ToArray()));
        }

        return new(signature, formatVersion, playerVersion, engineVersion, entries);
    }

    private static byte[] DecompressBlock(
        ReadOnlySpan<byte> compressed,
        int expectedLength,
        int compression,
        string context)
    {
        if (expectedLength < 0 || expectedLength > MaxExpandedSize)
            throw new InvalidDataException($"{context} exceeds the supported expansion limit.");

        switch (compression)
        {
            case 0:
                if (compressed.Length != expectedLength)
                    throw new InvalidDataException($"{context} has an invalid uncompressed length.");
                return compressed.ToArray();
            case 1:
                if (compressed.Length < 5)
                    throw new InvalidDataException($"{context} LZMA header is truncated.");
                return DecompressLzma(compressed[..5], compressed[5..], expectedLength, context);
            case 2:
            case 3:
                return DecompressLz4Block(compressed, expectedLength, context);
            default:
                throw new NotSupportedException($"{context} uses unsupported Unity compression method {compression}.");
        }
    }

    private static byte[] DecompressLzma(
        ReadOnlySpan<byte> properties,
        ReadOnlySpan<byte> compressed,
        long expectedLength,
        string context)
    {
        if (properties.Length != 5 || expectedLength < 0 || expectedLength > MaxExpandedSize)
            throw new InvalidDataException($"{context} has invalid LZMA properties or expanded size.");

        using var input = new MemoryStream(compressed.ToArray(), writable: false);
        using var decoder = LzmaStream.Create(
            properties.ToArray(),
            input,
            compressed.Length,
            expectedLength,
            leaveOpen: true);
        using var output = new MemoryStream(checked((int)expectedLength));
        var buffer = new byte[81920];
        int read;
        while ((read = decoder.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > expectedLength)
                throw new InvalidDataException($"{context} exceeds its declared LZMA expansion size.");
            output.Write(buffer, 0, read);
        }
        if (output.Length != expectedLength)
            throw new InvalidDataException($"{context} does not match its declared LZMA expansion size.");
        return output.ToArray();
    }

    private static byte[] DecompressLz4Block(
        ReadOnlySpan<byte> source,
        int expectedLength,
        string context)
    {
        var output = new byte[expectedLength];
        var sourceOffset = 0;
        var outputOffset = 0;
        while (sourceOffset < source.Length)
        {
            var token = source[sourceOffset++];
            var literalLength = token >> 4;
            if (literalLength == 15)
                literalLength = ReadLz4Length(source, ref sourceOffset, literalLength, context);

            if (literalLength > source.Length - sourceOffset ||
                literalLength > output.Length - outputOffset)
                throw new InvalidDataException($"{context} has an invalid LZ4 literal range.");
            source.Slice(sourceOffset, literalLength).CopyTo(output.AsSpan(outputOffset));
            sourceOffset += literalLength;
            outputOffset += literalLength;
            if (sourceOffset == source.Length)
                break;
            if (source.Length - sourceOffset < 2)
                throw new InvalidDataException($"{context} has a truncated LZ4 match offset.");

            var matchOffset = BinaryPrimitives.ReadUInt16LittleEndian(source[sourceOffset..]);
            sourceOffset += 2;
            if (matchOffset == 0 || matchOffset > outputOffset)
                throw new InvalidDataException($"{context} has an invalid LZ4 back-reference.");

            var matchLength = token & 0x0F;
            if (matchLength == 15)
                matchLength = ReadLz4Length(source, ref sourceOffset, matchLength, context);
            matchLength = checked(matchLength + 4);
            if (matchLength > output.Length - outputOffset)
                throw new InvalidDataException($"{context} LZ4 output exceeds its declared size.");

            for (var index = 0; index < matchLength; index++)
                output[outputOffset + index] = output[outputOffset - matchOffset + index];
            outputOffset += matchLength;
        }

        if (outputOffset != expectedLength || sourceOffset != source.Length)
            throw new InvalidDataException($"{context} LZ4 output does not match its declared size.");
        return output;
    }

    private static int ReadLz4Length(
        ReadOnlySpan<byte> source,
        ref int offset,
        int initialLength,
        string context)
    {
        var length = initialLength;
        byte extension;
        do
        {
            if (offset >= source.Length)
                throw new InvalidDataException($"{context} has a truncated LZ4 length.");
            extension = source[offset++];
            length = checked(length + extension);
        } while (extension == byte.MaxValue);
        return length;
    }

    private static string CreateSafeName(int index, string sourceName)
    {
        var leaf = Path.GetFileName(sourceName.Replace('\\', '/'));
        var chars = leaf
            .Select(character => Path.GetInvalidFileNameChars().Contains(character) ? '_' : character)
            .Where(character => character is not '/' and not '\\' and not ':')
            .ToArray();
        var safeName = new string(chars);
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
            safeName = "entry";
        return $"{index:D5}_{safeName}";
    }

    private readonly record struct BundleBlock(int UncompressedSize, int CompressedSize, ushort Flags);
    private readonly record struct UnityDirectoryEntry(long Offset, long Size, uint Flags, string Name);

    private sealed class BundleReader
    {
        private readonly byte[] _data;

        public BundleReader(byte[] data) => _data = data;

        public int Position { get; private set; }

        public int ReadBigEndianInt32() => BinaryPrimitives.ReadInt32BigEndian(ReadSpan(sizeof(int)));
        public long ReadBigEndianInt64() => BinaryPrimitives.ReadInt64BigEndian(ReadSpan(sizeof(long)));
        public uint ReadBigEndianUInt32() => BinaryPrimitives.ReadUInt32BigEndian(ReadSpan(sizeof(uint)));
        public ushort ReadBigEndianUInt16() => BinaryPrimitives.ReadUInt16BigEndian(ReadSpan(sizeof(ushort)));
        public ulong ReadBigEndianUInt64() => BinaryPrimitives.ReadUInt64BigEndian(ReadSpan(sizeof(ulong)));

        public string ReadNullTerminatedString(int maxLength)
        {
            var end = Array.IndexOf(_data, (byte)0, Position, Math.Min(_data.Length - Position, maxLength + 1));
            if (Position < 0 || Position >= _data.Length || end < 0)
                throw new InvalidDataException("Unity bundle contains an invalid or unterminated string.");
            var value = Encoding.UTF8.GetString(_data, Position, end - Position);
            Position = end + 1;
            return value;
        }

        public int ReadBigEndianBoundedCount(int maximum, string description)
        {
            var count = ReadBigEndianInt32();
            if (count < 0 || count > maximum)
                throw new InvalidDataException($"Unity bundle has an invalid {description} count.");
            return count;
        }

        public void Skip(int count)
        {
            if (count < 0 || count > _data.Length - Position)
                throw new InvalidDataException("Unity bundle header is truncated.");
            Position += count;
        }

        private ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (count < 0 || count > _data.Length - Position)
                throw new InvalidDataException("Unity bundle data is truncated.");
            var span = _data.AsSpan(Position, count);
            Position += count;
            return span;
        }
    }
}
