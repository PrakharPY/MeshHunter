using System.Buffers.Binary;
using System.IO.Compression;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class NfsNoLimitsM3gReader
{
    private const int WrapperHeaderSize = 6;
    private const int MaxFileSize = 256 * 1024 * 1024;
    private const int MaxObjectCount = 200_000;
    private const int MaxVertexCount = 2_000_000;
    private const int MaxIndexCount = 30_000_000;
    private const int MaxHeaderSize = 128;
    private const int VertexArrayType = 20;
    private const int VertexBufferType = 21;
    private const int TriangleStripArrayType = 11;
    private const int MeshType = 14;
    private const int SubmeshType = 100;
    private const int IndexBufferType = 101;
    private static ReadOnlySpan<byte> Magic => [0xAB, 0x49, 0x4D, 0x33, 0x4D, 0x33, 0x47, 0xBB, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool IsValidContainer(string path)
    {
        try
        {
            if (new FileInfo(path).Length > MaxFileSize)
                return false;
            var data = Unwrap(File.ReadAllBytes(path));
            return data.AsSpan().StartsWith(Magic);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false;
        }
    }

    public static bool TryRead(string path, out ObjMesh mesh)
    {
        try
        {
            mesh = Read(path);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            mesh = new ObjMesh();
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var file = new FileInfo(path);
        if (file.Length > MaxFileSize)
            throw new InvalidDataException("NFS No Limits M3G exceeds the 256 MiB input safety limit.");
        return ReadDecoded(Unwrap(File.ReadAllBytes(path)));
    }

    public static ObjMesh Read(ReadOnlySpan<byte> input) => ReadDecoded(Unwrap(input));

    private static ObjMesh ReadDecoded(byte[] data)
    {
        if (!data.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("Unsupported NFS No Limits M3G header.");

        var objects = ReadObjects(data);
        var objectTypes = objects.Select((item, index) => (Id: index + 1, item.Type))
            .ToDictionary(item => item.Id, item => item.Type);
        var sceneGraph = ReadWorldTransforms(objects);

        var arrays = new Dictionary<int, VertexArray>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type != VertexArrayType)
                continue;
            for (var offset = 0; offset <= MaxHeaderSize && offset < objects[index].Payload.Length; offset++)
            {
                if (TryReadVertexArray(objects[index].Payload, offset, out var array))
                {
                    arrays.Add(index + 1, array);
                    break;
                }
            }
        }

        var buffers = new Dictionary<int, VertexBuffer>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type != VertexBufferType)
                continue;
            for (var offset = 0; offset <= MaxHeaderSize && offset < objects[index].Payload.Length; offset++)
            {
                if (TryReadVertexBuffer(objects[index].Payload, offset, arrays, out var buffer))
                {
                    buffers.Add(index + 1, buffer);
                    break;
                }
            }
        }

        var indexBuffers = new Dictionary<int, IReadOnlyList<uint>>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type is not (IndexBufferType or TriangleStripArrayType))
                continue;
            if (TryReadIndexBuffer(objects[index].Payload, objects[index].Type, out var indices))
                indexBuffers.Add(index + 1, indices);
        }

        var strips = new Dictionary<int, TriangleStrip>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type != TriangleStripArrayType)
                continue;
            for (var offset = 0; offset <= MaxHeaderSize && offset < objects[index].Payload.Length; offset++)
            {
                if (TryReadTriangleStrip(objects[index].Payload, offset, out var strip))
                {
                    strips.Add(index + 1, strip);
                    break;
                }
            }
        }

        var meshes = new List<M3gMesh>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type == MeshType &&
                TryReadMesh(objects[index].Payload, objectTypes, out var mesh))
            {
                meshes.Add(mesh with { ObjectId = index + 1 });
            }
        }

        if (meshes.Count == 0)
        {
            foreach (var (bufferId, _) in buffers.OrderBy(entry => entry.Key))
            {
                var nextBufferId = buffers.Keys.Where(id => id > bufferId).DefaultIfEmpty(int.MaxValue).Min();
                var submeshes = strips.Keys.Where(id => id > bufferId && id < nextBufferId).Order().ToArray();
                if (submeshes.Length > 0)
                    meshes.Add(new M3gMesh(0, bufferId, submeshes));
            }
        }

        var externalImages = new Dictionary<int, string>();
        var appearances = new Dictionary<int, M3gAppearance>();
        var textureImages = new Dictionary<int, int>();
        for (var index = 0; index < objects.Count; index++)
        {
            var objectId = index + 1;
            var item = objects[index];
            if (item.Type == 10 && TryReadExternalImagePath(item.Payload, out var imagePath))
                externalImages.Add(objectId, imagePath);
            else if (item.Type == 17 &&
                     TryReadTextureImageReference(item.Payload, objectTypes, out var imageId))
                textureImages.Add(objectId, imageId);
            else if (item.Type == 3 &&
                     TryReadAppearance(item.Payload, objectTypes, out var appearance))
                appearances.Add(objectId, appearance);
        }

        var result = new ObjMesh();
        foreach (var sourceMesh in meshes)
        {
            if (!buffers.TryGetValue(sourceMesh.VertexBuffer, out var buffer) ||
                !arrays.TryGetValue(buffer.Positions, out var positions))
                continue;
            if (positions.VertexCount < 3 || positions.ComponentCount < 3)
                continue;

            var vertexOffset = result.Vertices.Count;
            var transform = sceneGraph.Transforms.TryGetValue(sourceMesh.ObjectId, out var sourceTransform)
                ? sourceTransform
                : IdentityMatrix();
            for (var vertex = 0; vertex < positions.VertexCount; vertex++)
            {
                var valueOffset = vertex * positions.ComponentCount;
                var x = positions.Values[valueOffset] * buffer.PositionScale + buffer.PositionBias[0];
                var y = positions.Values[valueOffset + 1] * buffer.PositionScale + buffer.PositionBias[1];
                var z = positions.Values[valueOffset + 2] * buffer.PositionScale + buffer.PositionBias[2];
                if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
                    throw new InvalidDataException("M3G position data contains a non-finite value.");
                result.Vertices.Add(TransformPosition(transform, x, y, z));
            }

            var uvArrayId = 0;
            if (buffer.TextureCoordinates.Count > 0)
                uvArrayId = buffer.TextureCoordinates[0].ArrayId;
            var hasTextureCoordinates = uvArrayId != 0 &&
                                        arrays.TryGetValue(uvArrayId, out var candidateUvArray) &&
                                        candidateUvArray.VertexCount == positions.VertexCount &&
                                        candidateUvArray.ComponentCount >= 2;
            if (hasTextureCoordinates && result.TextureCoordinates.Count == 0 && vertexOffset > 0)
            {
                result.TextureCoordinates.AddRange(
                    Enumerable.Repeat<(double U, double V)?>(null, vertexOffset));
            }
            if (buffer.TextureCoordinates.Count > 0 &&
                hasTextureCoordinates)
            {
                var uvArray = arrays[uvArrayId];
                var uv = buffer.TextureCoordinates[0];
                for (var vertex = 0; vertex < uvArray.VertexCount; vertex++)
                {
                    var valueOffset = vertex * uvArray.ComponentCount;
                    result.TextureCoordinates.Add((
                        uvArray.Values[valueOffset] * uv.Scale + uv.BiasU,
                        uvArray.Values[valueOffset + 1] * uv.Scale + uv.BiasV));
                }
            }
            else if (!hasTextureCoordinates && result.TextureCoordinates.Count > 0)
            {
                result.TextureCoordinates.AddRange(
                    Enumerable.Repeat<(double U, double V)?>(null, positions.VertexCount));
            }

            var objectName = sceneGraph.MeshNames.TryGetValue(sourceMesh.ObjectId, out var meshName)
                ? meshName
                : $"Mesh_{sourceMesh.ObjectId}";
            for (var submeshIndex = 0; submeshIndex < sourceMesh.Submeshes.Count; submeshIndex++)
            {
                var submeshId = sourceMesh.Submeshes[submeshIndex];
                IReadOnlyList<uint>? submeshIndices = null;
                var appearanceId = 0;
                if (objectTypes.TryGetValue(submeshId, out var submeshType) && submeshType == SubmeshType)
                {
                    if (!TryReadSubmesh(objects[submeshId - 1].Payload, out var submesh) ||
                        !indexBuffers.TryGetValue(submesh.IndexBufferId, out submeshIndices))
                        continue;
                    appearanceId = submesh.AppearanceId;
                }
                else if (strips.TryGetValue(submeshId, out var strip))
                {
                    submeshIndices = strip.Indices;
                }

                if (submeshIndices is null)
                    continue;
                var firstIndex = result.Triangles.Count;
                foreach (var triangleIndex in submeshIndices)
                {
                    if (triangleIndex >= positions.VertexCount)
                        throw new InvalidDataException("M3G triangle references a vertex outside its vertex array.");
                    result.Triangles.Add(checked((int)triangleIndex + vertexOffset));
                }

                var indexCount = result.Triangles.Count - firstIndex;
                if (indexCount == 0)
                    continue;

                var materialName = MeshMaterial.DefaultName;
                if (appearances.TryGetValue(appearanceId, out var appearance))
                {
                    materialName = string.IsNullOrWhiteSpace(appearance.Name)
                        ? $"Appearance_{appearanceId}"
                        : appearance.Name;
                    var textureUri = appearance.TextureId != 0 &&
                                     textureImages.TryGetValue(appearance.TextureId, out var imageId) &&
                                     externalImages.TryGetValue(imageId, out var imagePath)
                        ? imagePath
                        : null;
                    var material = new MeshMaterial(materialName)
                    {
                        BaseColorFactor = appearance.BaseColor,
                        BaseColorTexture = textureUri
                    };
                    materialName = AddMaterial(result, material);
                }
                else if (!result.Materials.Any(material =>
                             string.Equals(material.Name, materialName, StringComparison.Ordinal)))
                {
                    result.Materials.Add(new MeshMaterial(materialName));
                }

                var groupName = sourceMesh.Submeshes.Count == 1
                    ? objectName
                    : $"{objectName}_Submesh_{submeshIndex + 1}";
                result.Groups.Add(new MeshGroup(objectName, groupName, materialName, firstIndex, indexCount));
            }
        }

        if (result.Triangles.Count == 0)
            throw new InvalidDataException(
                $"The M3G object graph contains no supported mesh geometry (objects: {objects.Count}, vertex arrays: {arrays.Count}, vertex buffers: {buffers.Count}, triangle strips: {strips.Count}, meshes: {meshes.Count}).");
        result.EnsureDefaultGroupAndMaterial();
        return result;
    }

    private static SceneGraph ReadWorldTransforms(IReadOnlyList<RawObject> objects)
    {
        var nodes = new Dictionary<int, SceneNode>();
        var parents = new Dictionary<int, int>();
        for (var index = 0; index < objects.Count; index++)
        {
            if (objects[index].Type != 9 || !TryReadGroup(objects[index].Payload, out var node))
                continue;
            var objectId = index + 1;
            nodes[objectId] = node;
            foreach (var child in node.Children)
            {
                if (child > 0 && child <= objects.Count)
                    parents.TryAdd(child, objectId);
            }
        }

        var cache = new Dictionary<int, float[]>();
        var active = new HashSet<int>();
        float[] GetWorld(int objectId, int depth)
        {
            if (cache.TryGetValue(objectId, out var cached))
                return cached;
            if (depth > 256 || !active.Add(objectId))
                throw new InvalidDataException("M3G scene graph contains a cycle or is too deeply nested.");

            var local = nodes.TryGetValue(objectId, out var node) ? node.Transform : IdentityMatrix();
            var world = parents.TryGetValue(objectId, out var parentId)
                ? Multiply(GetWorld(parentId, depth + 1), local)
                : local;
            active.Remove(objectId);
            cache[objectId] = world;
            return world;
        }

        var transforms = new Dictionary<int, float[]>();
        for (var objectId = 1; objectId <= objects.Count; objectId++)
        {
            if (objects[objectId - 1].Type == MeshType)
                transforms.Add(objectId, GetWorld(objectId, 0));
        }

        var meshNames = new Dictionary<int, string>();
        foreach (var meshId in transforms.Keys)
        {
            var parentId = parents.TryGetValue(meshId, out var directParent) ? directParent : 0;
            var depth = 0;
            while (parentId != 0 && depth++ <= 256)
            {
                if (nodes.TryGetValue(parentId, out var node) && !string.IsNullOrWhiteSpace(node.Name))
                {
                    meshNames[meshId] = node.Name;
                    break;
                }
                parentId = parents.TryGetValue(parentId, out var nextParent) ? nextParent : 0;
            }
        }
        return new SceneGraph(transforms, meshNames);
    }

    private static bool TryReadGroup(byte[] payload, out SceneNode result)
    {
        result = default!;
        var reader = new Cursor(payload);
        if (!TryReadObjectMetadata(ref reader, out var name, out _))
            return false;

        var transform = IdentityMatrix();
        if (!reader.TryReadByte(out var hasTransform) || hasTransform > 1)
            return false;
        if (hasTransform != 0)
        {
            var translation = new float[3];
            var scale = new float[3];
            for (var index = 0; index < 3; index++)
                if (!reader.TryReadSingle(out translation[index]) || !float.IsFinite(translation[index]))
                    return false;
            for (var index = 0; index < 3; index++)
                if (!reader.TryReadSingle(out scale[index]) || !float.IsFinite(scale[index]))
                    return false;
            if (!reader.TryReadSingle(out var angle) || !float.IsFinite(angle))
                return false;
            var axis = new float[3];
            for (var index = 0; index < 3; index++)
                if (!reader.TryReadSingle(out axis[index]) || !float.IsFinite(axis[index]))
                    return false;
            transform = ComposeTransform(translation, scale, angle, axis);
        }

        if (!reader.TryReadByte(out var hasMatrix) || hasMatrix > 1)
            return false;
        if (hasMatrix != 0)
        {
            var matrix = new float[16];
            for (var row = 0; row < 4; row++)
            for (var column = 0; column < 4; column++)
            {
                if (!reader.TryReadSingle(out var value) || !float.IsFinite(value))
                    return false;
                matrix[column * 4 + row] = value;
            }
            transform = Multiply(transform, matrix);
        }

        if (!reader.TrySkip(7) ||
            !reader.TryReadByte(out _) ||
            !reader.TryReadUInt32(out var childCount) ||
            childCount > 100_000)
            return false;
        var children = new int[checked((int)childCount)];
        for (var index = 0; index < children.Length; index++)
        {
            if (!reader.TryReadUInt32(out var child) || child > int.MaxValue)
                return false;
            children[index] = (int)child;
        }
        if (reader.Remaining > 8)
            return false;

        result = new SceneNode(transform, children, name);
        return true;
    }

    private static bool TryReadObjectMetadata(
        ref Cursor reader,
        out string? name,
        out (double R, double G, double B, double A) baseColor)
    {
        name = null;
        baseColor = (1, 1, 1, 1);
        if (!reader.TryReadUInt32(out _) ||
            !reader.TryReadUInt32(out var trackCount) ||
            trackCount > 1024 ||
            !reader.TrySkip(checked((int)trackCount * sizeof(uint))) ||
            !reader.TryReadUInt32(out var parameterCount) ||
            parameterCount > 256)
        {
            return false;
        }

        for (var index = 0; index < parameterCount; index++)
        {
            if (!reader.TryReadUInt32(out var parameterId) ||
                !reader.TryReadUInt32(out var size) ||
                size > 1024 * 1024 ||
                !reader.TryReadBytes((int)size, out var value))
            {
                return false;
            }

            if (parameterId == 0 && value.Length > 0)
            {
                var text = System.Text.Encoding.UTF8.GetString(value).TrimEnd('\0');
                if (text.Length > 0 && text.All(character => !char.IsControl(character)))
                    name = text;
            }
            else if (parameterId == 601 && value.Length == 4 * sizeof(float))
            {
                var channels = new double[4];
                for (var channel = 0; channel < channels.Length; channel++)
                {
                    var raw = BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(channel * sizeof(float)));
                    var component = BitConverter.UInt32BitsToSingle(raw);
                    if (!float.IsFinite(component))
                        return false;
                    channels[channel] = component;
                }
                baseColor = (channels[0], channels[1], channels[2], channels[3]);
            }
        }

        return true;
    }

    private static bool TryReadAppearance(
        byte[] payload,
        IReadOnlyDictionary<int, byte> objectTypes,
        out M3gAppearance appearance)
    {
        appearance = default!;
        var reader = new Cursor(payload);
        if (!TryReadObjectMetadata(ref reader, out var name, out var baseColor))
        {
            return false;
        }

        var textureId = FindReference(payload, reader.Position, objectTypes, expectedType: 17);
        appearance = new M3gAppearance(name, baseColor, textureId);
        return true;
    }

    private static int FindReference(
        byte[] payload,
        int start,
        IReadOnlyDictionary<int, byte> objectTypes,
        byte expectedType)
    {
        var end = Math.Min(payload.Length - sizeof(uint), start + 256);
        for (var offset = start; offset <= end; offset++)
        {
            var candidate = BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(offset));
            if (candidate <= int.MaxValue &&
                objectTypes.TryGetValue((int)candidate, out var type) &&
                type == expectedType)
            {
                return (int)candidate;
            }
        }
        return 0;
    }

    private static bool TryReadTextureImageReference(
        byte[] payload,
        IReadOnlyDictionary<int, byte> objectTypes,
        out int objectId)
    {
        objectId = 0;
        if (payload.Length < 16)
            return false;

        var candidate = BinaryPrimitives.ReadUInt16LittleEndian(payload.AsSpan(14));
        if (!objectTypes.TryGetValue(candidate, out var type) || type != 10)
            return false;

        objectId = candidate;
        return true;
    }

    private static bool TryReadExternalImagePath(byte[] payload, out string path)
    {
        path = string.Empty;
        var candidates = new List<string>();
        var start = -1;
        for (var index = 0; index <= payload.Length; index++)
        {
            var isText = index < payload.Length && payload[index] is >= 0x20 and <= 0x7E;
            if (isText && start < 0)
                start = index;
            else if (!isText && start >= 0)
            {
                if (index - start >= 4)
                    candidates.Add(System.Text.Encoding.ASCII.GetString(payload, start, index - start));
                start = -1;
            }
        }

        var imagePath = candidates.FirstOrDefault(candidate =>
            candidate.Contains('/') && Path.GetExtension(candidate).Length > 0);
        if (imagePath is null)
            return false;
        path = imagePath.Replace('\\', '/');
        return true;
    }

    private static string AddMaterial(ObjMesh mesh, MeshMaterial material)
    {
        var existing = mesh.Materials.FirstOrDefault(item =>
            string.Equals(item.Name, material.Name, StringComparison.Ordinal));
        if (existing is null)
        {
            mesh.Materials.Add(material);
            return material.Name;
        }
        if (existing == material)
            return existing.Name;

        var uniqueName = $"{material.Name}_{mesh.Materials.Count + 1}";
        mesh.Materials.Add(material with { Name = uniqueName });
        return uniqueName;
    }

    private static float[] ComposeTransform(float[] translation, float[] scale, float angle, float[] axis)
    {
        var translationMatrix = IdentityMatrix();
        translationMatrix[12] = translation[0];
        translationMatrix[13] = translation[1];
        translationMatrix[14] = translation[2];

        var scaleMatrix = IdentityMatrix();
        scaleMatrix[0] = scale[0];
        scaleMatrix[5] = scale[1];
        scaleMatrix[10] = scale[2];

        var rotation = IdentityMatrix();
        var axisLength = MathF.Sqrt(axis[0] * axis[0] + axis[1] * axis[1] + axis[2] * axis[2]);
        if (axisLength > 1e-6f && MathF.Abs(angle) > 1e-6f)
        {
            var x = axis[0] / axisLength;
            var y = axis[1] / axisLength;
            var z = axis[2] / axisLength;
            var radians = angle * MathF.PI / 180;
            var cosine = MathF.Cos(radians);
            var sine = MathF.Sin(radians);
            var oneMinusCosine = 1 - cosine;
            rotation[0] = cosine + x * x * oneMinusCosine;
            rotation[4] = x * y * oneMinusCosine - z * sine;
            rotation[8] = x * z * oneMinusCosine + y * sine;
            rotation[1] = y * x * oneMinusCosine + z * sine;
            rotation[5] = cosine + y * y * oneMinusCosine;
            rotation[9] = y * z * oneMinusCosine - x * sine;
            rotation[2] = z * x * oneMinusCosine - y * sine;
            rotation[6] = z * y * oneMinusCosine + x * sine;
            rotation[10] = cosine + z * z * oneMinusCosine;
        }
        return Multiply(translationMatrix, Multiply(rotation, scaleMatrix));
    }

    private static float[] IdentityMatrix() =>
        [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];

    private static float[] Multiply(float[] left, float[] right)
    {
        var result = new float[16];
        for (var column = 0; column < 4; column++)
        for (var row = 0; row < 4; row++)
        for (var index = 0; index < 4; index++)
            result[column * 4 + row] += left[index * 4 + row] * right[column * 4 + index];
        return result;
    }

    private static (double X, double Y, double Z) TransformPosition(float[] matrix, float x, float y, float z) =>
        (matrix[0] * x + matrix[4] * y + matrix[8] * z + matrix[12],
         matrix[1] * x + matrix[5] * y + matrix[9] * z + matrix[13],
         matrix[2] * x + matrix[6] * y + matrix[10] * z + matrix[14]);

    private static byte[] Unwrap(ReadOnlySpan<byte> file)
    {
        if (file.Length < WrapperHeaderSize + 2 || file.Length > MaxFileSize ||
            file[0] != 0x1F || file[1] != 0x8C)
            throw new InvalidDataException("Invalid NFS No Limits M3G gzip wrapper.");

        var expectedLength = BinaryPrimitives.ReadUInt32LittleEndian(file[2..]);
        if (expectedLength < Magic.Length || expectedLength > MaxFileSize)
            throw new InvalidDataException("NFS No Limits M3G declares an invalid decoded length.");

        using var source = new MemoryStream(file[WrapperHeaderSize..].ToArray(), writable: false);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var decoded = new MemoryStream(checked((int)expectedLength));
        var buffer = new byte[81920];
        int read;
        while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (decoded.Length + read > expectedLength)
                throw new InvalidDataException("NFS No Limits M3G expands beyond its declared length.");
            decoded.Write(buffer, 0, read);
        }

        if (decoded.Length != expectedLength)
            throw new InvalidDataException("NFS No Limits M3G decoded length does not match its wrapper.");
        return decoded.ToArray();
    }

    private static List<RawObject> ReadObjects(byte[] data)
    {
        var objects = new List<RawObject>();
        var position = Magic.Length;
        while (position < data.Length)
        {
            if (data.Length - position < 9)
                throw new InvalidDataException("M3G contains a truncated section header.");

            var scheme = data[position];
            var totalLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position + 1));
            var uncompressedLength = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position + 5));
            if (totalLength < 13 || totalLength > data.Length - position ||
                uncompressedLength > MaxFileSize)
                throw new InvalidDataException("M3G section length is invalid.");

            var bodyLength = checked((int)totalLength - 13);
            var body = data.AsSpan(position + 9, bodyLength);
            byte[] objectData;
            if (scheme == 0)
            {
                objectData = body.ToArray();
            }
            else if (scheme == 1)
            {
                objectData = DecompressZlib(body, checked((int)uncompressedLength));
            }
            else
            {
                throw new InvalidDataException("M3G section uses an unsupported compression scheme.");
            }

            var cursor = new Cursor(objectData);
            while (cursor.Remaining > 0)
            {
                if (!cursor.TryReadByte(out var type) || !cursor.TryReadUInt32(out var length) ||
                    length > int.MaxValue || length > (uint)cursor.Remaining ||
                    objects.Count >= MaxObjectCount)
                    throw new InvalidDataException("M3G object record is truncated or exceeds the supported count.");
                if (!cursor.TryReadBytes((int)length, out var payload))
                    throw new InvalidDataException("M3G object payload is truncated.");
                objects.Add(new RawObject(type, payload));
            }

            position += checked((int)totalLength);
        }

        if (objects.Count == 0)
            throw new InvalidDataException("M3G contains no object records.");
        return objects;
    }

    private static byte[] DecompressZlib(ReadOnlySpan<byte> compressed, int expectedLength)
    {
        using var source = new MemoryStream(compressed.ToArray(), writable: false);
        using var zlib = new ZLibStream(source, CompressionMode.Decompress);
        using var decoded = new MemoryStream(expectedLength);
        var buffer = new byte[81920];
        int read;
        while ((read = zlib.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (decoded.Length + read > expectedLength)
                throw new InvalidDataException("Compressed M3G section exceeds its declared length.");
            decoded.Write(buffer, 0, read);
        }
        return decoded.ToArray();
    }

    private static bool TryReadVertexArray(byte[] payload, int offset, out VertexArray result)
    {
        result = default!;
        var reader = new Cursor(payload, offset);
        if (!reader.TryReadByte(out var componentSize) ||
            !reader.TryReadByte(out var componentCount) ||
            !reader.TryReadByte(out var encoding) ||
            !reader.TryReadUInt16(out var vertexCount) ||
            (componentSize != 1 && componentSize != 2 && componentSize != 4) ||
            componentCount is < 2 or > 4 || encoding > 1 || vertexCount == 0 ||
            (encoding == 1 && componentSize == 4))
            return false;

        var count = checked(vertexCount * componentCount);
        var byteCount = checked(count * componentSize);
        if (byteCount > reader.Remaining || reader.Remaining - byteCount > 8)
            return false;

        var values = new float[count];
        var previous = new float[componentCount];
        for (var index = 0; index < count; index++)
        {
            float value;
            if (componentSize == 1)
            {
                if (!reader.TryReadSByte(out var item)) return false;
                value = item;
            }
            else if (componentSize == 2)
            {
                if (!reader.TryReadInt16(out var item)) return false;
                value = item;
            }
            else
            {
                if (!reader.TryReadSingle(out value) || !float.IsFinite(value)) return false;
            }

            var component = index % componentCount;
            if (encoding == 1)
            {
                previous[component] += value;
                value = previous[component];
            }
            values[index] = value;
        }

        result = new VertexArray(componentSize, componentCount, vertexCount, values);
        return true;
    }

    private static bool TryReadVertexBuffer(
        byte[] payload,
        int offset,
        IReadOnlyDictionary<int, VertexArray> arrays,
        out VertexBuffer result)
    {
        result = default!;
        var reader = new Cursor(payload, offset);
        if (!reader.TrySkip(4) ||
            !reader.TryReadUInt32(out var positionsId) ||
            !reader.TryReadSingle(out var biasX) ||
            !reader.TryReadSingle(out var biasY) ||
            !reader.TryReadSingle(out var biasZ) ||
            !reader.TryReadSingle(out var positionScale) ||
            !reader.TryReadUInt32(out var normalsId) ||
            !reader.TryReadUInt32(out var colorsId) ||
            !reader.TryReadInt32(out var textureSetCount))
            return false;
        var textureCount = textureSetCount < 0 ? (uint)-textureSetCount : (uint)textureSetCount;
        if (textureCount > 8 ||
            positionsId > int.MaxValue || normalsId > int.MaxValue || colorsId > int.MaxValue ||
            !arrays.TryGetValue(checked((int)positionsId), out var positions) ||
            positions.ComponentCount < 3 ||
            !float.IsFinite(biasX) || !float.IsFinite(biasY) || !float.IsFinite(biasZ) ||
            !float.IsFinite(positionScale) || positionScale == 0)
            return false;

        var textureCoordinates = new List<TextureBuffer>((int)textureCount);
        for (var index = 0; index < textureCount; index++)
        {
            if (!reader.TryReadUInt32(out var arrayId) ||
                !reader.TryReadSingle(out var uBias) ||
                !reader.TryReadSingle(out var vBias) ||
                !reader.TryReadSingle(out _) ||
                !reader.TryReadSingle(out var scale) ||
                arrayId > int.MaxValue ||
                !float.IsFinite(uBias) || !float.IsFinite(vBias) || !float.IsFinite(scale) ||
                (arrayId != 0 && !arrays.ContainsKey(checked((int)arrayId))))
                return false;
            textureCoordinates.Add(new(checked((int)arrayId), uBias, vBias, scale));
        }

        if (reader.Remaining > 8)
            return false;
        result = new VertexBuffer(
            checked((int)positionsId),
            checked((int)normalsId),
            checked((int)colorsId),
            [biasX, biasY, biasZ],
            positionScale,
            textureCoordinates);
        return true;
    }

    private static bool TryReadTriangleStrip(byte[] payload, int offset, out TriangleStrip result)
    {
        result = default!;
        var reader = new Cursor(payload, offset);
        if (!reader.TryReadByte(out var encoding) ||
            encoding is not (0 or 1 or 2 or 128 or 129 or 130))
            return false;

        uint firstIndex = 0;
        var indices = new List<uint>();
        if (encoding == 0)
        {
            if (!reader.TryReadUInt32(out firstIndex)) return false;
        }
        else if (encoding == 1)
        {
            if (!reader.TryReadByte(out var first)) return false;
            firstIndex = first;
        }
        else if (encoding == 2)
        {
            if (!reader.TryReadUInt16(out var first)) return false;
            firstIndex = first;
        }
        else
        {
            if (!reader.TryReadUInt32(out var indexCount) || indexCount is 0 or > MaxIndexCount)
                return false;
            for (var index = 0; index < indexCount; index++)
            {
                uint value;
                if (encoding == 128)
                {
                    if (!reader.TryReadUInt32(out value)) return false;
                }
                else if (encoding == 129)
                {
                    if (!reader.TryReadByte(out var byteValue)) return false;
                    value = byteValue;
                }
                else
                {
                    if (!reader.TryReadUInt16(out var shortValue)) return false;
                    value = shortValue;
                }
                indices.Add(value);
            }
        }

        if (!reader.TryReadUInt32(out var stripCount) || stripCount is 0 or > 200_000)
            return false;
        var lengths = new uint[checked((int)stripCount)];
        ulong totalIndexCount = 0;
        for (var index = 0; index < lengths.Length; index++)
        {
            if (!reader.TryReadUInt32(out var length) || length < 3 || length > MaxIndexCount)
                return false;
            lengths[index] = length;
            totalIndexCount += length;
        }
        if ((!indices.Any() && totalIndexCount > MaxIndexCount) ||
            (indices.Count > 0 && totalIndexCount != (ulong)indices.Count) ||
            reader.Remaining > 8)
            return false;

        var triangles = new List<uint>();
        ulong cursor = 0;
        foreach (var length in lengths)
        {
            for (uint index = 0; index + 2 < length; index++)
            {
                var a = indices.Count == 0 ? checked(firstIndex + (uint)cursor + index) : indices[checked((int)(cursor + index))];
                var b = indices.Count == 0 ? checked(a + 1) : indices[checked((int)(cursor + index + 1))];
                var c = indices.Count == 0 ? checked(a + 2) : indices[checked((int)(cursor + index + 2))];
                if (a == b || b == c || a == c)
                    continue;
                if ((index & 1) != 0)
                    (b, c) = (c, b);
                triangles.Add(a);
                triangles.Add(b);
                triangles.Add(c);
                if (triangles.Count > MaxIndexCount)
                    return false;
            }
            cursor += length;
        }
        if (triangles.Count == 0)
            return false;

        result = new TriangleStrip(triangles);
        return true;
    }

    private static bool TryReadMesh(byte[] payload, IReadOnlyDictionary<int, byte> objectTypes, out M3gMesh result)
    {
        result = default!;
        for (var offset = 0; offset <= payload.Length - 8; offset++)
        {
            var reader = new Cursor(payload, offset);
            if (!reader.TryReadUInt32(out var vertexBufferId) ||
                !reader.TryReadUInt32(out var submeshCount) ||
                submeshCount is 0 or > 256 ||
                vertexBufferId > int.MaxValue ||
                !objectTypes.TryGetValue((int)vertexBufferId, out var bufferType) ||
                bufferType != VertexBufferType ||
                (long)submeshCount * 4 > reader.Remaining)
                continue;

            var submeshes = new int[checked((int)submeshCount)];
            var valid = true;
            for (var index = 0; index < submeshes.Length; index++)
            {
                if (!reader.TryReadUInt32(out var submeshId) ||
                    submeshId > int.MaxValue ||
                    !objectTypes.TryGetValue((int)submeshId, out var submeshType) ||
                    submeshType is not (TriangleStripArrayType or SubmeshType))
                {
                    valid = false;
                    break;
                }
                submeshes[index] = (int)submeshId;
            }
            if (valid && reader.Remaining <= 8)
            {
                result = new M3gMesh(0, (int)vertexBufferId, submeshes);
                return true;
            }

            reader = new Cursor(payload, offset);
            _ = reader.TryReadUInt32(out _);
            _ = reader.TryReadUInt32(out _);
            valid = true;
            for (var index = 0; index < submeshes.Length; index++)
            {
                if (!reader.TryReadUInt32(out var submeshId) ||
                    !reader.TryReadUInt32(out _) ||
                    submeshId > int.MaxValue ||
                    !objectTypes.TryGetValue((int)submeshId, out var submeshType) ||
                    submeshType != TriangleStripArrayType)
                {
                    valid = false;
                    break;
                }
                submeshes[index] = (int)submeshId;
            }
            if (valid && reader.Remaining <= 8)
            {
                result = new M3gMesh(0, (int)vertexBufferId, submeshes);
                return true;
            }
        }
        return false;
    }

    private static bool TryReadSubmesh(byte[] payload, out M3gSubmesh submesh)
    {
        submesh = default;
        var reader = new Cursor(payload, 8);
        if (!reader.TryReadUInt32(out var parameterCount) || parameterCount > 256)
            return false;
        for (var index = 0; index < parameterCount; index++)
        {
            if (!reader.TryReadUInt32(out _) ||
                !reader.TryReadUInt32(out var size) ||
                size > int.MaxValue ||
                !reader.TrySkip((int)size))
                return false;
        }
        if (!reader.TryReadUInt32(out var rawIndexBufferId) ||
            !reader.TryReadUInt32(out var rawAppearanceId) ||
            rawIndexBufferId == 0 || rawIndexBufferId > int.MaxValue ||
            rawAppearanceId > int.MaxValue ||
            reader.Remaining > 8)
            return false;
        submesh = new M3gSubmesh((int)rawIndexBufferId, (int)rawAppearanceId);
        return true;
    }

    private static bool TryReadIndexBuffer(byte[] payload, byte type, out IReadOnlyList<uint> indices)
    {
        indices = [];
        var reader = new Cursor(payload, 12);
        if (!reader.TryReadByte(out var encoding) ||
            encoding is not (0 or 1 or 2 or 128 or 129 or 130))
            return false;

        var rawIndices = new List<uint>();
        if (encoding >= 128)
        {
            if (!reader.TryReadUInt32(out var count) || count > MaxIndexCount)
                return false;
            for (var index = 0; index < count; index++)
            {
                uint value;
                if (encoding == 128)
                {
                    if (!reader.TryReadUInt32(out value)) return false;
                }
                else if (encoding == 129)
                {
                    if (!reader.TryReadByte(out var byteValue)) return false;
                    value = byteValue;
                }
                else
                {
                    if (!reader.TryReadUInt16(out var shortValue)) return false;
                    value = shortValue;
                }
                rawIndices.Add(value);
            }
        }
        else
        {
            uint first;
            if (encoding == 0)
            {
                if (!reader.TryReadUInt32(out first)) return false;
            }
            else if (encoding == 1)
            {
                if (!reader.TryReadByte(out var value)) return false;
                first = value;
            }
            else
            {
                if (!reader.TryReadUInt16(out var value)) return false;
                first = value;
            }
            if (!reader.TryReadUInt32(out var runCount) || runCount > 1_000_000)
                return false;

            for (var run = 0; run < runCount; run++)
            {
                if (!reader.TryReadUInt32(out var count) || count > 1_000_000)
                    return false;
                for (uint index = 2; index < count; index++)
                {
                    var a = checked(first + index - 2);
                    var b = checked(first + index - 1);
                    var c = checked(first + index);
                    if ((index & 1) != 0)
                        (b, c) = (c, b);
                    rawIndices.Add(a);
                    rawIndices.Add(b);
                    rawIndices.Add(c);
                    if (rawIndices.Count > MaxIndexCount)
                        return false;
                }
                first = checked(first + count);
            }
            indices = rawIndices;
            return rawIndices.Count > 0;
        }

        if (type == TriangleStripArrayType)
        {
            if (!reader.TryReadUInt32(out var runCount) || runCount > 1_000_000)
                return false;
            var sourceIndices = rawIndices.ToArray();
            var triangles = new List<uint>();
            var start = 0;
            for (var run = 0; run < runCount; run++)
            {
                if (!reader.TryReadUInt32(out var count) || count < 3 || (long)start + count > sourceIndices.Length)
                    return false;
                for (uint index = 2; index < count; index++)
                {
                    var a = sourceIndices[start + checked((int)index) - 2];
                    var b = sourceIndices[start + checked((int)index) - 1];
                    var c = sourceIndices[start + checked((int)index)];
                    if ((index & 1) != 0)
                        (b, c) = (c, b);
                    triangles.Add(a);
                    triangles.Add(b);
                    triangles.Add(c);
                }
                start += checked((int)count);
            }
            rawIndices = triangles;
        }
        indices = rawIndices;
        return rawIndices.Count > 0;
    }

    private sealed record RawObject(byte Type, byte[] Payload);
    private sealed record VertexArray(int ComponentSize, int ComponentCount, int VertexCount, float[] Values);
    private sealed record TextureBuffer(int ArrayId, float BiasU, float BiasV, float Scale);
    private sealed record VertexBuffer(
        int Positions,
        int Normals,
        int Colors,
        float[] PositionBias,
        float PositionScale,
        IReadOnlyList<TextureBuffer> TextureCoordinates);
    private sealed record TriangleStrip(IReadOnlyList<uint> Indices);
    private sealed record M3gMesh(int ObjectId, int VertexBuffer, IReadOnlyList<int> Submeshes);
    private readonly record struct M3gSubmesh(int IndexBufferId, int AppearanceId);
    private sealed record M3gAppearance(
        string? Name,
        (double R, double G, double B, double A) BaseColor,
        int TextureId);
    private sealed record SceneNode(float[] Transform, IReadOnlyList<int> Children, string? Name);
    private sealed record SceneGraph(
        IReadOnlyDictionary<int, float[]> Transforms,
        IReadOnlyDictionary<int, string> MeshNames);

    private ref struct Cursor
    {
        private readonly ReadOnlySpan<byte> _data;

        public Cursor(ReadOnlySpan<byte> data, int position = 0)
        {
            _data = data;
            Position = position;
        }

        public int Position { get; private set; }
        public int Remaining => _data.Length - Position;

        public bool TryReadByte(out byte value)
        {
            value = 0;
            if (Remaining < 1) return false;
            value = _data[Position++];
            return true;
        }

        public bool TryReadSByte(out sbyte value)
        {
            value = 0;
            if (!TryReadByte(out var raw)) return false;
            value = unchecked((sbyte)raw);
            return true;
        }

        public bool TryReadUInt16(out ushort value)
        {
            value = 0;
            if (Remaining < sizeof(ushort)) return false;
            value = BinaryPrimitives.ReadUInt16LittleEndian(_data[Position..]);
            Position += sizeof(ushort);
            return true;
        }

        public bool TryReadInt16(out short value)
        {
            value = 0;
            if (Remaining < sizeof(short)) return false;
            value = BinaryPrimitives.ReadInt16LittleEndian(_data[Position..]);
            Position += sizeof(short);
            return true;
        }

        public bool TryReadInt32(out int value)
        {
            value = 0;
            if (Remaining < sizeof(int)) return false;
            value = BinaryPrimitives.ReadInt32LittleEndian(_data[Position..]);
            Position += sizeof(int);
            return true;
        }

        public bool TryReadUInt32(out uint value)
        {
            value = 0;
            if (Remaining < sizeof(uint)) return false;
            value = BinaryPrimitives.ReadUInt32LittleEndian(_data[Position..]);
            Position += sizeof(uint);
            return true;
        }

        public bool TryReadSingle(out float value)
        {
            value = 0;
            if (!TryReadUInt32(out var raw)) return false;
            value = BitConverter.UInt32BitsToSingle(raw);
            return true;
        }

        public bool TryReadBytes(int count, out byte[] value)
        {
            value = [];
            if (count < 0 || count > Remaining) return false;
            value = _data.Slice(Position, count).ToArray();
            Position += count;
            return true;
        }

        public bool TrySkip(int count)
        {
            if (count < 0 || count > Remaining) return false;
            Position += count;
            return true;
        }
    }
}
