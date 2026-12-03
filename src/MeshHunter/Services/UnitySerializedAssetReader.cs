using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AssetRipper.TextureDecoder.Etc;
using AssetRipper.TextureDecoder.Rgb.Formats;

namespace MeshHunter.Services;

public readonly record struct UnitySerializedAssetSummary(
    string EngineVersion,
    int SerializedFileVersion,
    int ObjectCount,
    int MeshCount,
    int TextureCount,
    int ExtractedMeshCount,
    int ExtractedTextureCount,
    int UnsupportedTextureCount);

public static class UnitySerializedAssetReader
{
    private const int MaxInputSize = 512 * 1024 * 1024;
    private const int MaxObjects = 250_000;
    private const int MaxTypes = 10_000;
    private const int MaxTypeTreeNodes = 500_000;
    private const int MaxArrayElements = 16_000_000;
    private const int MaxImageDimension = 32_768;
    private const long MaxImagePixels = 268_435_456;
    private const int MaxObjectSize = 256 * 1024 * 1024;
    private static readonly IReadOnlyDictionary<uint, string> CommonStrings = new Dictionary<uint, string>
    {
        [49] = "Array",
        [55] = "Base",
        [76] = "bool",
        [81] = "char",
        [106] = "data",
        [161] = "float",
        [222] = "int",
        [245] = "Matrix4x4f",
        [427] = "m_Name",
        [795] = "size",
        [840] = "string",
        [874] = "Texture2D",
        [894] = "TypelessData",
        [928] = "UInt8",
        [934] = "unsigned int",
        [981] = "vector",
        [997] = "Vector3f"
    };
    private static readonly Lazy<IReadOnlyDictionary<int, TypeTreeNode>> Unity46TypeTrees =
        new(LoadUnity46TypeTrees);

    public static bool TryExtract(
        string path,
        string destination,
        out UnitySerializedAssetSummary summary)
    {
        summary = default;
        var length = new FileInfo(path).Length;
        if (length < 20 || length > MaxInputSize)
            return false;

        Span<byte> header = stackalloc byte[20];
        using (var stream = File.OpenRead(path))
        {
            stream.ReadExactly(header);
        }

        if (!TryReadSerializedFileHeader(header, out var declaredFileSize))
            return false;

        byte[] data;
        if (declaredFileSize <= length)
        {
            data = File.ReadAllBytes(path);
        }
        else if (IsFirstSplitChunk(path) &&
                 TryReadUnitySplitFile(path, checked((int)declaredFileSize)) is { } splitData)
        {
            data = splitData;
        }
        else
        {
            return false;
        }

        var serializedFile = Parse(data);
        var supportedLegacyFile = serializedFile.Version == 9 &&
                                  (serializedFile.EngineVersion.StartsWith("4.6.1", StringComparison.Ordinal) ||
                                   serializedFile.EngineVersion.StartsWith("4.6.3", StringComparison.Ordinal));
        if (serializedFile.Types.All(type => type.Tree is null) &&
            (!supportedLegacyFile || !serializedFile.Objects.Any(item => item.ClassId is 28 or 43)))
        {
            Directory.CreateDirectory(destination);
            summary = new(
                serializedFile.EngineVersion,
                serializedFile.Version,
                serializedFile.Objects.Count,
                serializedFile.Objects.Count(item => item.ClassId == 43),
                serializedFile.Objects.Count(item => item.ClassId == 28),
                0,
                0,
                0);
            return true;
        }

        Directory.CreateDirectory(destination);
        var resources = Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(path)))
            ? Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(path))!)
            : [];
        var meshCount = serializedFile.Objects.Count(item => item.ClassId == 43);
        var textureCount = serializedFile.Objects.Count(item => item.ClassId == 28);
        var extractedMeshCount = 0;
        var extractedTextureCount = 0;
        var unsupportedTextureCount = 0;
        foreach (var item in serializedFile.Objects)
        {
            if (item.ClassId is not (28 or 43))
                continue;

            var type = serializedFile.Types.FirstOrDefault(candidate => candidate.ClassId == item.ClassId);
            var tree = type?.Tree ?? (supportedLegacyFile ? Unity46TypeTrees.Value.GetValueOrDefault(item.ClassId) : null);
            if (tree is null)
                continue;

            var objectBytes = data.AsSpan(item.DataOffset, item.Size);
            object? value;
            try
            {
                value = new ValueReader(objectBytes, serializedFile.BigEndian).Read(tree);
            }
            catch (InvalidDataException exception)
            {
                throw new InvalidDataException(
                    $"Unity object {item.PathId} (class {item.ClassId}) does not match its type tree.",
                    exception);
            }
            if (value is not Dictionary<string, object?> fields)
                continue;

            var name = GetString(fields, "m_Name");
            if (item.ClassId == 43)
            {
                if (TryCreateMesh(fields, name, supportedLegacyFile, out var mesh))
                {
                    var outputPath = Path.Combine(
                        destination,
                        $"{SafeFileStem(name, "mesh")}_{item.PathId}.obj");
                    new ObjExporter().Export(mesh, outputPath);
                    extractedMeshCount++;
                }
            }
            else
            {
                var imageData = GetByteArray(fields, "image data");
                if (imageData.Length == 0)
                    imageData = ResolveStreamData(fields, resources);
                if (imageData.Length == 0)
                    continue;

                try
                {
                    var pixels = DecodeTexture(fields, imageData);
                    var width = GetInt(fields, "m_Width");
                    var height = GetInt(fields, "m_Height");
                    var pngPath = Path.Combine(
                        destination,
                        $"{SafeFileStem(name, "texture")}_{item.PathId}.png");
                    WritePng(pngPath, width, height, pixels);
                    extractedTextureCount++;
                }
                catch (NotSupportedException)
                {
                    unsupportedTextureCount++;
                }
            }
        }

        summary = new(
            serializedFile.EngineVersion,
            serializedFile.Version,
            serializedFile.Objects.Count,
            meshCount,
            textureCount,
            extractedMeshCount,
            extractedTextureCount,
            unsupportedTextureCount);
        return true;
    }

    public static bool LooksLikeSerializedFile(ReadOnlySpan<byte> data)
    {
        if (!LooksLikeSerializedFileHeader(data, data.Length))
            return false;

        var fileSize = BinaryPrimitives.ReadUInt32BigEndian(data[4..]);
        return fileSize <= data.Length;
    }

    private static bool LooksLikeSerializedFileHeader(ReadOnlySpan<byte> header, long actualLength)
    {
        return TryReadSerializedFileHeader(header, out var fileSize) && fileSize <= actualLength;
    }

    private static bool TryReadSerializedFileHeader(ReadOnlySpan<byte> header, out uint fileSize)
    {
        fileSize = 0;
        if (header.Length < 20)
            return false;

        var formatVersion = BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        fileSize = BinaryPrimitives.ReadUInt32BigEndian(header[4..]);
        var dataOffset = BinaryPrimitives.ReadUInt32BigEndian(header[12..]);
        var metadataSize = BinaryPrimitives.ReadUInt32BigEndian(header);
        return formatVersion is >= 9 and <= 21 &&
               fileSize >= 20 && fileSize <= MaxInputSize &&
               dataOffset >= 20 && dataOffset <= fileSize &&
               metadataSize <= fileSize &&
               header[16] is 0 or 1;
    }

    private static bool IsFirstSplitChunk(string path) =>
        TryGetSplitChunkPrefix(path, out var prefix, out var index) &&
        index == 0 &&
        string.Equals(Path.GetFileName(path), prefix + "0", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetSplitChunkPrefix(string path, out string prefix, out int index)
    {
        var name = Path.GetFileName(path);
        var marker = name.LastIndexOf(".split", StringComparison.OrdinalIgnoreCase);
        if (marker < 0 ||
            !int.TryParse(name.AsSpan(marker + ".split".Length), NumberStyles.None, CultureInfo.InvariantCulture, out index))
        {
            prefix = "";
            index = -1;
            return false;
        }

        prefix = name[..marker] + ".split";
        return true;
    }

    private static byte[]? TryReadUnitySplitFile(string firstChunkPath, int expectedLength)
    {
        if (!TryGetSplitChunkPrefix(firstChunkPath, out var prefix, out var firstIndex) || firstIndex != 0)
            return null;

        var directory = Path.GetDirectoryName(Path.GetFullPath(firstChunkPath))!;
        var chunks = new SortedDictionary<int, string>();
        foreach (var candidate in Directory.EnumerateFiles(directory, prefix + "*", SearchOption.TopDirectoryOnly))
        {
            if (!TryGetSplitChunkPrefix(candidate, out var candidatePrefix, out var index) ||
                !string.Equals(candidatePrefix, prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (chunks.Count >= 1024)
                return null;
            chunks[index] = candidate;
        }

        var result = new byte[expectedLength];
        var position = 0;
        var expectedIndex = 0;
        foreach (var (index, chunkPath) in chunks)
        {
            if (index != expectedIndex++)
                return null;

            var chunkLength = new FileInfo(chunkPath).Length;
            if (chunkLength < 0 || chunkLength > MaxInputSize)
                return null;
            var count = checked((int)Math.Min(chunkLength, expectedLength - position));
            if (count == 0)
                break;

            using var input = File.OpenRead(chunkPath);
            input.ReadExactly(result.AsSpan(position, count));
            position += count;
        }

        return position == expectedLength ? result : null;
    }

    private static ParsedSerializedFile Parse(byte[] data)
    {
        if (!LooksLikeSerializedFile(data))
            throw new InvalidDataException("Unity serialized file header is invalid or unsupported.");

        var metadataSize = BinaryPrimitives.ReadUInt32BigEndian(data);
        var fileSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4));
        var version = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8)));
        var dataOffset = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12)));
        var bigEndian = data[16] != 0;
        var reader = new SerializedReader(data, 20, checked((int)fileSize), bigEndian);
        var engineVersion = version >= 7 ? reader.ReadNullTerminatedString(128) : "unknown";
        if (version >= 8)
            _ = reader.ReadInt32();

        var typeTreeEnabled = version >= 13 && reader.ReadBoolean();
        var typeCount = reader.ReadBoundedCount(MaxTypes, "serialized type");
        var types = new List<SerializedType>(typeCount);
        for (var index = 0; index < typeCount; index++)
        {
            var classId = reader.ReadInt32();
            if (version >= 16)
                _ = reader.ReadBoolean();
            if (version >= 17)
                _ = reader.ReadInt16();
            if (version >= 13 &&
                ((version < 16 && classId < 0) || (version >= 16 && classId == 114)))
                reader.Skip(16);
            if (version >= 13)
                reader.Skip(16); // old type hash

            TypeTreeNode? tree = null;
            if (typeTreeEnabled)
                tree = ReadTypeTree(reader, version);
            if (version >= 21)
            {
                var dependencyCount = reader.ReadBoundedCount(MaxTypeTreeNodes, "type dependency");
                reader.Skip(checked(dependencyCount * sizeof(int)));
            }
            types.Add(new(classId, tree));
        }

        if (version is >= 7 and < 14)
            _ = reader.ReadInt32(); // big ID enabled
        var objectCount = reader.ReadBoundedCount(MaxObjects, "serialized object");
        var objects = new List<SerializedObject>(objectCount);
        for (var index = 0; index < objectCount; index++)
        {
            long pathId;
            if (version < 14)
            {
                pathId = reader.ReadInt32();
            }
            else
            {
                reader.Align(4);
                pathId = reader.ReadInt64();
            }

            var byteStart = version >= 22 ? reader.ReadInt64() : reader.ReadUInt32();
            var size = reader.ReadUInt32();
            var typeId = reader.ReadInt32();
            var classId = version < 16 ? reader.ReadUInt16() : GetClassId(types, typeId);
            if (version < 11)
                _ = reader.ReadUInt16();
            if (version is >= 11 and < 17)
                _ = reader.ReadInt16();
            if (version is 15 or 16)
                _ = reader.ReadByte();

            if (byteStart < 0 || size > MaxObjectSize ||
                byteStart > fileSize - dataOffset ||
                size > fileSize - dataOffset - byteStart)
                throw new InvalidDataException($"Unity object {pathId} has an invalid data range.");
            objects.Add(new(
                pathId,
                classId,
                checked(dataOffset + (int)byteStart),
                checked((int)size)));
        }

        if (reader.Position > dataOffset || reader.Position > metadataSize + 20)
            throw new InvalidDataException("Unity serialized metadata overlaps the asset data section.");
        return new(version, engineVersion, bigEndian, types, objects);
    }

    private static int GetClassId(IReadOnlyList<SerializedType> types, int typeId)
    {
        if (typeId < 0 || typeId >= types.Count)
            throw new InvalidDataException("Unity serialized object references an invalid type index.");
        return types[typeId].ClassId;
    }

    private static IReadOnlyDictionary<int, TypeTreeNode> LoadUnity46TypeTrees()
    {
        var resourceName = typeof(UnitySerializedAssetReader).Assembly
            .GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith("Unity46TypeTrees.txt", StringComparison.Ordinal));
        if (resourceName is null)
            throw new InvalidDataException("Unity 4.6 type-tree resource is missing.");

        using var stream = typeof(UnitySerializedAssetReader).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException("Unity 4.6 type-tree resource cannot be opened.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var nodesByClass = new Dictionary<int, List<TypeTreeNode>>();
        while (reader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            var fields = line.Split('|');
            if (fields.Length != 6 ||
                !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var classId) ||
                !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var level) ||
                !int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var byteSize) ||
                !int.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var metaFlags) ||
                fields[2].Length == 0)
                throw new InvalidDataException("Unity 4.6 type-tree resource contains an invalid node.");

            if (!nodesByClass.TryGetValue(classId, out var nodes))
                nodesByClass[classId] = nodes = [];
            nodes.Add(new(level, fields[2], fields[3], byteSize, metaFlags, []));
        }

        var trees = new Dictionary<int, TypeTreeNode>();
        foreach (var (classId, nodes) in nodesByClass)
        {
            TypeTreeNode? root = null;
            var parents = new List<TypeTreeNode>();
            foreach (var node in nodes)
            {
                if (node.Level == 0)
                {
                    if (root is not null)
                        throw new InvalidDataException("Unity 4.6 type tree contains multiple roots.");
                    root = node;
                    parents.Add(node);
                    continue;
                }

                if (node.Level > parents.Count)
                    throw new InvalidDataException("Unity 4.6 type tree has an invalid node depth.");
                while (parents.Count > node.Level)
                    parents.RemoveAt(parents.Count - 1);
                parents[^1].Children.Add(node);
                parents.Add(node);
            }

            trees.Add(classId, root ?? throw new InvalidDataException("Unity 4.6 type tree is empty."));
        }

        return trees;
    }

    private static TypeTreeNode ReadTypeTree(SerializedReader reader, int version)
    {
        var nodeCount = reader.ReadBoundedCount(MaxTypeTreeNodes, "type-tree node");
        var stringBufferSize = reader.ReadBoundedCount(16 * 1024 * 1024, "type-tree string buffer");
        var flatNodes = new List<RawTypeTreeNode>(nodeCount);
        for (var index = 0; index < nodeCount; index++)
        {
            _ = reader.ReadInt16(); // node version
            var level = reader.ReadByte();
            _ = reader.ReadByte(); // type flags
            var typeOffset = reader.ReadUInt32();
            var nameOffset = reader.ReadUInt32();
            var byteSize = reader.ReadInt32();
            _ = reader.ReadInt32(); // node index
            var metaFlags = reader.ReadInt32();
            if (version >= 19)
                reader.Skip(8);
            flatNodes.Add(new(level, typeOffset, nameOffset, byteSize, metaFlags));
        }

        var stringBuffer = reader.ReadBytes(stringBufferSize);
        var nodes = flatNodes.Select(node => new TypeTreeNode(
            node.Level,
            ReadTypeTreeString(stringBuffer, node.TypeOffset),
            ReadTypeTreeString(stringBuffer, node.NameOffset),
            node.ByteSize,
            node.MetaFlags,
            [])).ToArray();

        TypeTreeNode? root = null;
        var parents = new List<TypeTreeNode>();
        for (var index = 0; index < nodes.Length; index++)
        {
            var node = nodes[index];
            if (node.Level == 0)
            {
                if (root is not null || index != 0)
                    throw new InvalidDataException("Unity type tree contains multiple root nodes.");
                root = node;
                parents.Clear();
                parents.Add(node);
                continue;
            }

            if (node.Level > parents.Count)
                throw new InvalidDataException("Unity type tree has an invalid node depth.");
            while (parents.Count > node.Level)
                parents.RemoveAt(parents.Count - 1);
            parents[^1].Children.Add(node);
            parents.Add(node);
        }

        return root ?? throw new InvalidDataException("Unity type tree is empty.");
    }

    private static string ReadTypeTreeString(byte[] stringBuffer, uint encodedOffset)
    {
        if ((encodedOffset & 0x80000000) != 0)
        {
            var offset = encodedOffset & 0x7FFFFFFF;
            return CommonStrings.TryGetValue(offset, out var common)
                ? common
                : $"#common-{offset}";
        }

        if (encodedOffset >= stringBuffer.Length)
            throw new InvalidDataException("Unity type tree string offset is out of range.");
        var start = checked((int)encodedOffset);
        var end = Array.IndexOf(stringBuffer, (byte)0, start);
        if (end < 0)
            throw new InvalidDataException("Unity type tree contains an unterminated string.");
        return Encoding.UTF8.GetString(stringBuffer, start, end - start);
    }

    private static bool TryCreateMesh(
        IReadOnlyDictionary<string, object?> fields,
        string name,
        bool legacyUnity46,
        out Models.ObjMesh mesh)
    {
        mesh = new();
        var vertexData = GetDictionary(fields, "m_VertexData");
        var vertexCount = GetInt(vertexData, "m_VertexCount");
        var channels = GetList(vertexData, "m_Channels");
        var data = GetByteArray(vertexData, "m_DataSize");
        if (vertexCount is <= 0 or > MaxArrayElements || data.Length == 0 || channels.Count == 0)
            return false;

        var vertexChannel = FindChannel(channels, 0);
        var uvChannel = FindChannel(channels, 4) ?? (legacyUnity46 ? FindChannel(channels, 3) : null);
        if (vertexChannel is null)
            return false;

        var streams = GetList(vertexData, "m_Streams");
        if (streams.Count == 0)
            streams = Enumerable.Range(0, 4)
                .Select(index => GetDictionary(vertexData, $"m_Streams_{index}_"))
                .Where(stream => stream.Count > 0)
                .Cast<object?>()
                .ToList();
        var strides = new Dictionary<int, int>();
        foreach (var channelValue in channels)
        {
            if (channelValue is not IReadOnlyDictionary<string, object?> channel)
                continue;
            var stream = GetInt(channel, "stream");
            var dimension = GetInt(channel, "dimension");
            var format = GetInt(channel, "format");
            var offset = GetInt(channel, "offset");
            var componentSize = GetVertexComponentSize(format);
            if (dimension > 0 && componentSize > 0 && offset >= 0)
                strides[stream] = Math.Max(strides.GetValueOrDefault(stream), checked(offset + dimension * componentSize));
        }

        foreach (var streamValue in streams)
        {
            if (streamValue is not IReadOnlyDictionary<string, object?> stream)
                continue;
            var index = GetInt(stream, "stream");
            var stride = GetInt(stream, "stride");
            if (stride > 0)
                strides[index] = stride;
        }

        var streamsUsed = channels
            .OfType<IReadOnlyDictionary<string, object?>>()
            .Where(channel => GetInt(channel, "dimension") > 0)
            .Select(channel => GetInt(channel, "stream"))
            .Distinct()
            .ToArray();
        if (streamsUsed.Length == 0)
            return false;

        var streamOffsets = new Dictionary<int, int>();
        var inferredOffset = 0;
        foreach (var streamIndex in streamsUsed.Order())
        {
            var stride = strides.GetValueOrDefault(streamIndex);
            if (stride <= 0)
                return false;

            var stream = streams
                .OfType<IReadOnlyDictionary<string, object?>>()
                .FirstOrDefault(candidate => GetInt(candidate, "stream") == streamIndex);
            var streamOffset = stream is null
                ? Align(inferredOffset, 16)
                : GetInt(stream, "offset");
            var streamLength = checked((long)vertexCount * stride);
            if (streamOffset < 0 || streamLength > data.Length - streamOffset)
                return false;

            streamOffsets[streamIndex] = streamOffset;
            inferredOffset = checked(streamOffset + (int)streamLength);
        }

        var positions = new (double X, double Y, double Z)[vertexCount];
        var textureCoordinates = uvChannel is null
            ? null
            : new (double U, double V)[vertexCount];
        for (var vertex = 0; vertex < vertexCount; vertex++)
        {
            var vertexOffset = streamOffsets[GetInt(vertexChannel, "stream")] +
                               checked(vertex * strides[GetInt(vertexChannel, "stream")]);
            if (!TryReadChannel(data, vertexOffset, strides[GetInt(vertexChannel, "stream")], vertexChannel, 3, out var position))
                return false;
            positions[vertex] = (position[0], position[1], position[2]);
            if (uvChannel is not null)
            {
                var uvStream = GetInt(uvChannel, "stream");
                var uvOffset = streamOffsets[uvStream] + checked(vertex * strides[uvStream]);
                if (!TryReadChannel(data, uvOffset, strides[uvStream], uvChannel, 2, out var uv))
                    return false;
                textureCoordinates![vertex] = (uv[0], uv[1]);
            }
        }

        mesh.Vertices.AddRange(positions);
        if (textureCoordinates is not null)
            mesh.TextureCoordinates.AddRange(textureCoordinates.Select(value => ((double U, double V)?)value));

        var indexBuffer = GetByteArray(fields, "m_IndexBuffer");
        var indexFormat = GetInt(fields, "m_IndexFormat");
        var indexSize = indexFormat == 1 ? 4 : 2;
        var submeshes = GetList(fields, "m_SubMeshes");
        if (submeshes.Count == 0)
            return false;

        for (var submeshIndex = 0; submeshIndex < submeshes.Count; submeshIndex++)
        {
            if (submeshes[submeshIndex] is not IReadOnlyDictionary<string, object?> submesh)
                return false;
            if (GetInt(submesh, "topology") != 0)
                continue;

            var firstByte = GetLong(submesh, "firstByte");
            var indexCount = GetInt(submesh, "indexCount");
            var baseVertex = GetInt(submesh, "baseVertex");
            if (firstByte < 0 || indexCount < 0 || indexCount % 3 != 0 ||
                firstByte > indexBuffer.Length ||
                (long)indexCount * indexSize > indexBuffer.Length - firstByte)
                throw new InvalidDataException($"Unity mesh '{name}' has an invalid submesh index range.");

            var firstIndex = mesh.Triangles.Count;
            for (var index = 0; index < indexCount; index += 3)
            {
                var a = ReadIndex(indexBuffer, checked((int)(firstByte + index * indexSize)), indexSize) + baseVertex;
                var b = ReadIndex(indexBuffer, checked((int)(firstByte + (index + 1) * indexSize)), indexSize) + baseVertex;
                var c = ReadIndex(indexBuffer, checked((int)(firstByte + (index + 2) * indexSize)), indexSize) + baseVertex;
                if ((uint)a >= vertexCount || (uint)b >= vertexCount || (uint)c >= vertexCount)
                    throw new InvalidDataException($"Unity mesh '{name}' references a vertex outside its vertex buffer.");
                mesh.Triangles.Add(a);
                mesh.Triangles.Add(b);
                mesh.Triangles.Add(c);
            }

            if (mesh.Triangles.Count > firstIndex)
                mesh.Groups.Add(new(
                    string.IsNullOrWhiteSpace(name) ? "UnityMesh" : name,
                    $"{(string.IsNullOrWhiteSpace(name) ? "UnityMesh" : name)}_Submesh_{submeshIndex}",
                    Models.MeshMaterial.DefaultName,
                    firstIndex,
                    mesh.Triangles.Count - firstIndex));
        }

        if (mesh.Triangles.Count == 0)
            return false;
        mesh.EnsureDefaultGroupAndMaterial(string.IsNullOrWhiteSpace(name) ? "UnityMesh" : name);
        return true;
    }

    private static int ReadIndex(byte[] data, int offset, int indexSize) =>
        indexSize == 4
            ? checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4)))
            : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));

    private static int GetVertexComponentSize(int format) =>
        format switch
        {
            0 or 6 or 10 => 4,
            1 => 2,
            2 or 3 or 7 => 1,
            4 or 5 or 8 or 9 => 2,
            _ => 0
        };

    private static int Align(int value, int alignment) =>
        checked((value + alignment - 1) / alignment * alignment);

    private static IReadOnlyDictionary<string, object?>? FindChannel(IReadOnlyList<object?> channels, int index)
    {
        if ((uint)index >= channels.Count ||
            channels[index] is not IReadOnlyDictionary<string, object?> channel ||
            GetInt(channel, "dimension") < 2)
            return null;
        return channel;
    }

    private static bool TryReadChannel(
        byte[] source,
        int baseOffset,
        int stride,
        IReadOnlyDictionary<string, object?> channel,
        int requiredDimension,
        out double[] values)
    {
        values = [];
        var dimension = GetInt(channel, "dimension");
        var format = GetInt(channel, "format");
        var offset = GetInt(channel, "offset");
        var componentSize = GetVertexComponentSize(format);
        if (dimension < requiredDimension || componentSize == 0 || offset < 0 ||
            (long)offset + (long)dimension * componentSize > stride)
            return false;

        values = new double[requiredDimension];
        var position = checked(baseOffset + offset);
        for (var component = 0; component < requiredDimension; component++)
        {
            var item = source.AsSpan(position + component * componentSize, componentSize);
            values[component] = format switch
            {
                0 => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(item)),
                1 => (double)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(item)),
                2 or 6 => item[0] / (format == 2 ? 255d : 1d),
                3 or 7 => unchecked((sbyte)item[0]) / (format == 3 ? 127d : 1d),
                4 or 8 => BinaryPrimitives.ReadUInt16LittleEndian(item) / (format == 4 ? 65535d : 1d),
                5 or 9 => BinaryPrimitives.ReadInt16LittleEndian(item) / (format == 5 ? 32767d : 1d),
                10 => BinaryPrimitives.ReadUInt32LittleEndian(item),
                11 => BinaryPrimitives.ReadInt32LittleEndian(item),
                _ => throw new NotSupportedException($"Unity vertex format {format} is not supported.")
            };
            if (!double.IsFinite(values[component]))
                return false;
        }
        return true;
    }

    private static byte[] DecodeTexture(IReadOnlyDictionary<string, object?> fields, byte[] imageData)
    {
        var width = GetInt(fields, "m_Width");
        var height = GetInt(fields, "m_Height");
        var format = GetInt(fields, "m_TextureFormat");
        if (width <= 0 || height <= 0 || width > MaxImageDimension || height > MaxImageDimension ||
            (long)width * height > MaxImagePixels)
            throw new InvalidDataException("Unity Texture2D dimensions exceed supported safety limits.");

        var pixelCount = checked(width * height);
        switch (format)
        {
            case 1:
                if (imageData.Length < pixelCount)
                    throw new InvalidDataException("Unity Alpha8 texture data is truncated.");
                var alphaPixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var offset = index * 4;
                    alphaPixels[offset] = 255;
                    alphaPixels[offset + 1] = 255;
                    alphaPixels[offset + 2] = 255;
                    alphaPixels[offset + 3] = imageData[index];
                }
                return alphaPixels;
            case 3:
                if (imageData.Length < pixelCount * 3)
                    throw new InvalidDataException("Unity RGB24 texture data is truncated.");
                var rgbPixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var sourceOffset = index * 3;
                    var destinationOffset = index * 4;
                    rgbPixels[destinationOffset] = imageData[sourceOffset + 2];
                    rgbPixels[destinationOffset + 1] = imageData[sourceOffset + 1];
                    rgbPixels[destinationOffset + 2] = imageData[sourceOffset];
                    rgbPixels[destinationOffset + 3] = 255;
                }
                return rgbPixels;
            case 4:
                if (imageData.Length < pixelCount * 4)
                    throw new InvalidDataException("Unity RGBA32 texture data is truncated.");
                var rgbaPixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var offset = index * 4;
                    rgbaPixels[offset] = imageData[offset + 2];
                    rgbaPixels[offset + 1] = imageData[offset + 1];
                    rgbaPixels[offset + 2] = imageData[offset];
                    rgbaPixels[offset + 3] = imageData[offset + 3];
                }
                return rgbaPixels;
            case 5:
                if (imageData.Length < pixelCount * 4)
                    throw new InvalidDataException("Unity ARGB32 texture data is truncated.");
                var argbPixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var sourceOffset = index * 4;
                    var destinationOffset = index * 4;
                    argbPixels[destinationOffset] = imageData[sourceOffset + 3];
                    argbPixels[destinationOffset + 1] = imageData[sourceOffset + 2];
                    argbPixels[destinationOffset + 2] = imageData[sourceOffset + 1];
                    argbPixels[destinationOffset + 3] = imageData[sourceOffset];
                }
                return argbPixels;
            case 7:
                if (imageData.Length < pixelCount * 2)
                    throw new InvalidDataException("Unity RGB565 texture data is truncated.");
                var rgb565Pixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var packed = BinaryPrimitives.ReadUInt16LittleEndian(imageData.AsSpan(index * 2, 2));
                    var destinationOffset = index * 4;
                    var red = (packed >> 11) & 0x1F;
                    var green = (packed >> 5) & 0x3F;
                    var blue = packed & 0x1F;
                    rgb565Pixels[destinationOffset] = (byte)((blue << 3) | (blue >> 2));
                    rgb565Pixels[destinationOffset + 1] = (byte)((green << 2) | (green >> 4));
                    rgb565Pixels[destinationOffset + 2] = (byte)((red << 3) | (red >> 2));
                    rgb565Pixels[destinationOffset + 3] = 255;
                }
                return rgb565Pixels;
            case 13:
                if (imageData.Length < pixelCount * 2)
                    throw new InvalidDataException("Unity RGBA4444 texture data is truncated.");
                var rgba4444Pixels = new byte[pixelCount * 4];
                for (var index = 0; index < pixelCount; index++)
                {
                    var sourceOffset = index * 2;
                    var destinationOffset = index * 4;
                    rgba4444Pixels[destinationOffset] = (byte)((imageData[sourceOffset] & 0xF0) | (imageData[sourceOffset] >> 4));
                    rgba4444Pixels[destinationOffset + 1] = (byte)((imageData[sourceOffset + 1] & 0x0F) * 17);
                    rgba4444Pixels[destinationOffset + 2] = (byte)((imageData[sourceOffset + 1] & 0xF0) | (imageData[sourceOffset + 1] >> 4));
                    rgba4444Pixels[destinationOffset + 3] = (byte)((imageData[sourceOffset] & 0x0F) * 17);
                }
                return rgba4444Pixels;
            case 34:
                if (EtcDecoder.DecompressETC<ColorRGBA<byte>, byte>(
                        imageData,
                        width,
                        height,
                        out var etcPixels) == 0)
                    throw new InvalidDataException("Unity ETC1 texture data could not be decoded.");
                return ConvertRgbaToBgra(etcPixels, pixelCount);
            case 47:
                if (EtcDecoder.DecompressETC2A8<ColorRGBA<byte>, byte>(
                        imageData,
                        width,
                        height,
                        out var etc2Pixels) == 0)
                    throw new InvalidDataException("Unity ETC2 RGBA texture data could not be decoded.");
                return ConvertRgbaToBgra(etc2Pixels, pixelCount);
            default:
                throw new NotSupportedException($"Unity Texture2D format {format} is not supported.");
        }
    }

    private static byte[] ConvertRgbaToBgra(byte[] source, int pixelCount)
    {
        if (source.Length < pixelCount * 4)
            throw new InvalidDataException("Unity compressed texture decoder returned truncated pixels.");
        var pixels = new byte[pixelCount * 4];
        for (var index = 0; index < pixelCount; index++)
        {
            var offset = index * 4;
            pixels[offset] = source[offset + 2];
            pixels[offset + 1] = source[offset + 1];
            pixels[offset + 2] = source[offset];
            pixels[offset + 3] = source[offset + 3];
        }
        return pixels;
    }

    private static void WritePng(string path, int width, int height, byte[] bgraPixels)
    {
        var bitmap = BitmapSource.Create(
            width,
            height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            bgraPixels,
            checked(width * 4));
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }

    private static byte[] ResolveStreamData(
        IReadOnlyDictionary<string, object?> fields,
        IReadOnlyList<string> resources)
    {
        var stream = GetDictionary(fields, "m_StreamData");
        var resourceName = GetString(stream, "path");
        var offset = GetLong(stream, "offset");
        var size = GetLong(stream, "size");
        if (string.IsNullOrWhiteSpace(resourceName) || size <= 0 || size > MaxObjectSize || offset < 0)
            return [];

        var basename = Path.GetFileName(resourceName.Replace('\\', '/').Replace(':', '/'));
        var path = resources.FirstOrDefault(candidate =>
        {
            var leaf = Path.GetFileName(candidate);
            return string.Equals(leaf, basename, StringComparison.OrdinalIgnoreCase) ||
                   leaf.EndsWith($"_{basename}", StringComparison.OrdinalIgnoreCase);
        });
        if (path is null)
            return [];

        var fileLength = new FileInfo(path).Length;
        if (offset > fileLength || size > fileLength - offset)
            return [];
        using var input = File.OpenRead(path);
        input.Position = offset;
        var result = new byte[checked((int)size)];
        input.ReadExactly(result);
        return result;
    }

    private static string SafeFileStem(string value, string fallback)
    {
        var invalidCharacters = Path.GetInvalidFileNameChars().ToHashSet();
        var stem = new string(value
            .Select(character => invalidCharacters.Contains(character) ? '_' : character)
            .Where(character => character is not '/' and not '\\' and not ':')
            .ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(stem) || stem is "." or "..")
            return fallback;
        return stem.Length > 120 ? stem[..120] : stem;
    }

    private static Dictionary<string, object?> GetDictionary(
        IReadOnlyDictionary<string, object?> fields,
        string name) =>
        fields.TryGetValue(name, out var value) && value is Dictionary<string, object?> dictionary
            ? dictionary
            : [];

    private static List<object?> GetList(
        IReadOnlyDictionary<string, object?> fields,
        string name) =>
        fields.TryGetValue(name, out var value) && value is List<object?> list
            ? list
            : [];

    private static byte[] GetByteArray(IReadOnlyDictionary<string, object?> fields, string name) =>
        fields.TryGetValue(name, out var value) && value is byte[] data
            ? data
            : [];

    private static string GetString(IReadOnlyDictionary<string, object?> fields, string name) =>
        fields.TryGetValue(name, out var value) && value is string text ? text : "";

    private static int GetInt(IReadOnlyDictionary<string, object?> fields, string name) =>
        fields.TryGetValue(name, out var value) && value is IConvertible convertible
            ? convertible.ToInt32(System.Globalization.CultureInfo.InvariantCulture)
            : 0;

    private static long GetLong(IReadOnlyDictionary<string, object?> fields, string name) =>
        fields.TryGetValue(name, out var value) && value is IConvertible convertible
            ? convertible.ToInt64(System.Globalization.CultureInfo.InvariantCulture)
            : 0;

    private sealed record ParsedSerializedFile(
        int Version,
        string EngineVersion,
        bool BigEndian,
        IReadOnlyList<SerializedType> Types,
        IReadOnlyList<SerializedObject> Objects);

    private sealed record SerializedType(int ClassId, TypeTreeNode? Tree);
    private sealed record SerializedObject(long PathId, int ClassId, int DataOffset, int Size);
    private sealed record RawTypeTreeNode(
        int Level,
        uint TypeOffset,
        uint NameOffset,
        int ByteSize,
        int MetaFlags);

    private sealed record TypeTreeNode(
        int Level,
        string Type,
        string Name,
        int ByteSize,
        int MetaFlags,
        List<TypeTreeNode> Children);

    private sealed class SerializedReader
    {
        private readonly byte[] _data;
        private readonly int _end;
        private readonly bool _bigEndian;

        public SerializedReader(byte[] data, int position, int end, bool bigEndian)
        {
            _data = data;
            Position = position;
            _end = end;
            _bigEndian = bigEndian;
        }

        public int Position { get; private set; }

        public byte ReadByte() => ReadSpan(1)[0];
        public bool ReadBoolean() => ReadByte() != 0;
        public ushort ReadUInt16() => ReadUInt16(ReadSpan(2));
        public short ReadInt16() => unchecked((short)ReadUInt16());
        public uint ReadUInt32() => ReadUInt32(ReadSpan(4));
        public int ReadInt32() => unchecked((int)ReadUInt32());
        public ulong ReadUInt64() => ReadUInt64(ReadSpan(8));
        public long ReadInt64() => unchecked((long)ReadUInt64());

        public int ReadBoundedCount(int maximum, string description)
        {
            var count = ReadInt32();
            if (count < 0 || count > maximum)
                throw new InvalidDataException($"Unity serialized file has an invalid {description} count.");
            return count;
        }

        public byte[] ReadBytes(int count) => ReadSpan(count).ToArray();

        public string ReadNullTerminatedString(int maximumLength)
        {
            var length = 0;
            while (Position + length < _end && length <= maximumLength && _data[Position + length] != 0)
                length++;
            if (length > maximumLength || Position + length >= _end)
                throw new InvalidDataException("Unity serialized file contains an invalid string.");
            var result = Encoding.UTF8.GetString(_data, Position, length);
            Position += length + 1;
            return result;
        }

        public void Align(int alignment)
        {
            var position = checked((Position + alignment - 1) / alignment * alignment);
            if (position > _end)
                throw new InvalidDataException("Unity serialized metadata alignment exceeds the file.");
            Position = position;
        }

        public void Skip(int count)
        {
            if (count < 0 || count > _end - Position)
                throw new InvalidDataException("Unity serialized metadata is truncated.");
            Position += count;
        }

        private ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (count < 0 || count > _end - Position)
                throw new InvalidDataException("Unity serialized metadata is truncated.");
            var span = _data.AsSpan(Position, count);
            Position += count;
            return span;
        }

        private ushort ReadUInt16(ReadOnlySpan<byte> span) =>
            _bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(span) : BinaryPrimitives.ReadUInt16LittleEndian(span);
        private uint ReadUInt32(ReadOnlySpan<byte> span) =>
            _bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(span) : BinaryPrimitives.ReadUInt32LittleEndian(span);
        private ulong ReadUInt64(ReadOnlySpan<byte> span) =>
            _bigEndian ? BinaryPrimitives.ReadUInt64BigEndian(span) : BinaryPrimitives.ReadUInt64LittleEndian(span);
    }

    private sealed class ValueReader
    {
        private readonly byte[] _data;
        private readonly bool _bigEndian;
        private int _position;

        public ValueReader(ReadOnlySpan<byte> data, bool bigEndian)
        {
            _data = data.ToArray();
            _bigEndian = bigEndian;
        }

        public object? Read(TypeTreeNode node, int depth = 0)
        {
            if (depth > 128)
                throw new InvalidDataException("Unity object type tree is too deeply nested.");
            object? value;
            if (TryReadPrimitive(node.Type, out value))
            {
                // Primitive value has been read.
            }
            else if (node.Type == "Array" && node.Children.Count == 2)
            {
                value = ReadArray(node.Children[1], depth + 1);
            }
            else if (node.Children.Count > 0 && node.Children[0].Type == "Array")
            {
                value = Read(node.Children[0], depth + 1);
            }
            else if (node.Children.Count == 0 && node.ByteSize >= 0)
            {
                value = ReadBytes(node.ByteSize);
            }
            else if (node.Children.Count == 0)
            {
                throw new InvalidDataException(
                    $"Unity object contains unsupported variable-sized value '{node.Type}' at field '{node.Name}'.");
            }
            else
            {
                var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var child in node.Children)
                    fields[child.Name] = Read(child, depth + 1);
                value = fields;
            }

            if ((node.MetaFlags & 0x4000) != 0)
                Align(4);
            return value;
        }

        private object? ReadArray(TypeTreeNode element, int depth)
        {
            var count = ReadInt32();
            if (count < 0 || count > MaxArrayElements)
                throw new InvalidDataException("Unity object contains an invalid array length.");
            if (element.Type is "UInt8" or "char" or "SInt8")
                return ReadBytes(count);
            var values = new List<object?>(count);
            for (var index = 0; index < count; index++)
                values.Add(Read(element, depth + 1));
            return values;
        }

        private bool TryReadPrimitive(string type, out object? value)
        {
            switch (type)
            {
                case "bool":
                    value = ReadByte() != 0;
                    return true;
                case "char":
                case "UInt8":
                    value = ReadByte();
                    return true;
                case "SInt8":
                    value = unchecked((sbyte)ReadByte());
                    return true;
                case "short":
                case "SInt16":
                    value = ReadInt16();
                    return true;
                case "unsigned short":
                case "UInt16":
                    value = ReadUInt16();
                    return true;
                case "int":
                case "SInt32":
                    value = ReadInt32();
                    return true;
                case "unsigned int":
                case "UInt32":
                case "Type*":
                    value = ReadUInt32();
                    return true;
                case "long long":
                case "SInt64":
                    value = ReadInt64();
                    return true;
                case "unsigned long long":
                case "UInt64":
                case "FileSize":
                    value = ReadUInt64();
                    return true;
                case "float":
                    value = BitConverter.Int32BitsToSingle(ReadInt32());
                    return true;
                case "double":
                    value = BitConverter.Int64BitsToDouble(ReadInt64());
                    return true;
                case "string":
                    value = ReadAlignedString();
                    return true;
                case "TypelessData":
                    var length = ReadInt32();
                    if (length < 0 || length > MaxObjectSize)
                        throw new InvalidDataException("Unity object contains an invalid typeless-data length.");
                    value = ReadBytes(length);
                    return true;
                default:
                    value = null;
                    return false;
            }
        }

        private string ReadAlignedString()
        {
            var length = ReadInt32();
            if (length < 0 || length > MaxObjectSize)
                throw new InvalidDataException("Unity object contains an invalid string length.");
            var text = Encoding.UTF8.GetString(ReadBytes(length));
            Align(4);
            return text;
        }

        private byte ReadByte() => ReadSpan(1)[0];
        private ushort ReadUInt16()
        {
            var bytes = ReadSpan(2);
            return _bigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(bytes)
                : BinaryPrimitives.ReadUInt16LittleEndian(bytes);
        }
        private short ReadInt16() => unchecked((short)ReadUInt16());
        private uint ReadUInt32()
        {
            var bytes = ReadSpan(4);
            return _bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(bytes)
                : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        }
        private int ReadInt32() => unchecked((int)ReadUInt32());
        private ulong ReadUInt64()
        {
            var bytes = ReadSpan(8);
            return _bigEndian
                ? BinaryPrimitives.ReadUInt64BigEndian(bytes)
                : BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        }
        private long ReadInt64() => unchecked((long)ReadUInt64());

        private byte[] ReadBytes(int count) => ReadSpan(count).ToArray();

        private ReadOnlySpan<byte> ReadSpan(int count)
        {
            if (count < 0 || count > _data.Length - _position)
                throw new InvalidDataException("Unity serialized object is truncated.");
            var result = _data.AsSpan(_position, count);
            _position += count;
            return result;
        }

        private void Align(int alignment) =>
            _position = checked((_position + alignment - 1) / alignment * alignment);
    }
}
