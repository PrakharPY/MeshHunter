using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class GltfMeshReader
{
    private const uint GlbMagic = 0x46546C67;
    private const uint JsonChunkType = 0x4E4F534A;
    private const uint BinaryChunkType = 0x004E4942;
    private const int MaxFileSize = 256 * 1024 * 1024;
    private const int MaxAccessorCount = 4_000_000;
    private const int MaxNodeCount = 100_000;
    private const int MaxAnimationCount = 128;
    private const int MaxAnimationChannelCount = 100_000;
    private const long MaxAnimationKeyframeCount = 4_000_000;

    public static bool TryRead(string path, out ObjMesh mesh)
        => TryRead(path, out mesh, out _);

    public static bool TryRead(string path, out ObjMesh mesh, out string? error)
    {
        try
        {
            mesh = Read(path);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                                   FormatException or OverflowException or ArgumentException or
                                   InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            mesh = new ObjMesh();
            error = ex.Message;
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 2 || file.Length > MaxFileSize)
            throw new InvalidDataException("glTF file is empty or exceeds the 256 MiB read limit.");

        if (Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase))
            return ReadGltfJson(path);
        if (!Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase) || file.Length < 20)
            throw new InvalidDataException("Only glTF 2.0 JSON and binary files are supported.");

        var data = File.ReadAllBytes(path);
        if (BinaryPrimitives.ReadUInt32LittleEndian(data) != GlbMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != 2 ||
            BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != data.Length)
        {
            throw new InvalidDataException("Invalid GLB header.");
        }

        JsonDocument? jsonDocument = null;
        ReadOnlyMemory<byte> binaryChunk = default;
        var binaryChunkFound = false;
        var offset = 12;
        try
        {
            while (offset < data.Length)
            {
                if (data.Length - offset < 8)
                    throw new InvalidDataException("Truncated GLB chunk header.");

                var chunkLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset)));
                var chunkType = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset + 4));
                offset += 8;
                if (chunkLength < 0 || chunkLength % 4 != 0 || chunkLength > data.Length - offset)
                    throw new InvalidDataException("GLB chunk length is invalid or exceeds the file boundary.");

                var chunk = data.AsMemory(offset, chunkLength);
                if (chunkType == JsonChunkType)
                {
                    if (jsonDocument is not null)
                        throw new InvalidDataException("GLB contains multiple JSON chunks.");
                    jsonDocument = JsonDocument.Parse(chunk);
                }
                else if (chunkType == BinaryChunkType)
                {
                    if (binaryChunkFound)
                        throw new InvalidDataException("GLB contains multiple binary chunks.");
                    binaryChunkFound = true;
                    binaryChunk = chunk;
                }
                offset += chunkLength;
            }

            if (jsonDocument is null)
                throw new InvalidDataException("GLB does not contain a JSON chunk.");
            return ReadMesh(jsonDocument.RootElement, binaryChunk, isBinary: true);
        }
        finally
        {
            jsonDocument?.Dispose();
        }
    }

    private static ObjMesh ReadGltfJson(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var buffers = root.GetProperty("buffers");
        if (buffers.GetArrayLength() != 1 ||
            !buffers[0].TryGetProperty("uri", out var uriElement) ||
            uriElement.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException("Only glTF files with one data-URI or local binary buffer are supported.");
        }

        var uri = uriElement.GetString()
            ?? throw new InvalidDataException("glTF buffer URI is empty.");
        var binary = uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? ReadDataUri(uri)
            : ReadExternalBuffer(path, uri);
        return ReadMesh(root, binary, isBinary: false);
    }

    private static byte[] ReadDataUri(string uri)
    {
        var separator = uri.IndexOf(',');
        if (separator < 0 ||
            !uri[..separator].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ||
            !(uri[..separator].Equals("data:application/octet-stream;base64", StringComparison.OrdinalIgnoreCase) ||
              uri[..separator].Equals("data:application/gltf-buffer;base64", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidDataException("glTF buffer data URI must use a supported base64 media type.");
        }

        try
        {
            var encoded = uri[(separator + 1)..];
            if (encoded.Length > ((MaxFileSize + 2L) / 3) * 4)
                throw new InvalidDataException("glTF data URI exceeds the 256 MiB buffer limit.");
            return Convert.FromBase64String(encoded);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("glTF buffer data URI contains invalid base64 data.", ex);
        }
    }

    private static byte[] ReadExternalBuffer(string gltfPath, string uri)
    {
        if (string.IsNullOrWhiteSpace(uri) ||
            uri.Contains(':') ||
            uri.Contains('?') ||
            uri.Contains('#') ||
            Path.IsPathRooted(uri) ||
            uri.StartsWith("/", StringComparison.Ordinal) ||
            uri.StartsWith("\\", StringComparison.Ordinal))
        {
            throw new InvalidDataException("glTF external buffer URI must be a relative local path.");
        }

        var decodedUri = Uri.UnescapeDataString(uri);
        var directory = Path.GetDirectoryName(Path.GetFullPath(gltfPath))
            ?? throw new InvalidDataException("glTF source directory is unavailable.");
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var bufferPath = Path.GetFullPath(Path.Combine(directory, decodedUri));
        if (!bufferPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("glTF buffer URI resolves outside the source directory.");

        var file = new FileInfo(bufferPath);
        if (!file.Exists || file.Length == 0 || file.Length > MaxFileSize)
            throw new InvalidDataException("glTF external buffer is missing, empty, or exceeds the 256 MiB limit.");
        return File.ReadAllBytes(bufferPath);
    }

    private static ObjMesh ReadMesh(JsonElement root, ReadOnlyMemory<byte> binary, bool isBinary)
    {
        if (!root.TryGetProperty("asset", out var asset) ||
            !asset.TryGetProperty("version", out var version) ||
            version.GetString() != "2.0")
        {
            throw new InvalidDataException("Only glTF 2.0 meshes are supported.");
        }

        var buffers = root.GetProperty("buffers");
        if (buffers.GetArrayLength() != 1 ||
            isBinary && buffers[0].TryGetProperty("uri", out _) ||
            !isBinary && !buffers[0].TryGetProperty("uri", out _))
        {
            throw new InvalidDataException("Only one embedded GLB or local glTF binary buffer is supported.");
        }
        var bufferLength = buffers[0].GetProperty("byteLength").GetInt32();
        if (bufferLength < 0 || bufferLength > binary.Length)
            throw new InvalidDataException("GLB binary buffer is incomplete.");
        binary = binary[..bufferLength];

        var views = root.GetProperty("bufferViews");
        var accessors = root.GetProperty("accessors");
        var materials = root.TryGetProperty("materials", out var materialArray)
            ? materialArray
            : default;
        var mesh = new ObjMesh();
        var totalVertices = 0;
        var meshIndex = 0;
        var groupsBySourceMesh = new List<List<int>>();

        foreach (var meshElement in root.GetProperty("meshes").EnumerateArray())
        {
            if (meshIndex >= MaxNodeCount)
                throw new InvalidDataException("glTF mesh count exceeds the supported safety limit.");
            var sourceMeshGroups = new List<int>();
            groupsBySourceMesh.Add(sourceMeshGroups);
            var objectName = meshElement.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString() ?? $"Mesh_{meshIndex}"
                : $"Mesh_{meshIndex}";
            var primitives = meshElement.GetProperty("primitives");
            var primitiveCount = primitives.GetArrayLength();
            foreach (var primitive in primitives.EnumerateArray())
            {
                var mode = primitive.TryGetProperty("mode", out var modeElement)
                    ? modeElement.GetInt32()
                    : 4;
                if (mode != 4)
                    throw new InvalidDataException("Only triangle-list GLB primitives are supported.");

                var attributes = primitive.GetProperty("attributes");
                var positionAccessor = attributes.GetProperty("POSITION").GetInt32();
                var positions = ReadVector3(accessors, views, binary, positionAccessor);
                if (positions.Count == 0 || positions.Count > MaxAccessorCount ||
                    (long)totalVertices + positions.Count > MaxAccessorCount)
                {
                    throw new InvalidDataException("GLB vertex count is outside the supported range.");
                }

                List<(double U, double V)>? uvs = null;
                if (attributes.TryGetProperty("TEXCOORD_0", out var uvAccessor))
                {
                    uvs = ReadVector2(accessors, views, binary, uvAccessor.GetInt32());
                    if (uvs.Count != positions.Count)
                        throw new InvalidDataException("GLB texture-coordinate count does not match the vertex count.");
                }

                var indices = primitive.TryGetProperty("indices", out var indexAccessor)
                    ? ReadIndices(accessors, views, binary, indexAccessor.GetInt32())
                    : Enumerable.Range(0, positions.Count).ToList();
                if (indices.Count == 0 || indices.Count % 3 != 0 ||
                    indices.Any(index => index < 0 || index >= positions.Count))
                {
                    throw new InvalidDataException("GLB primitive contains invalid triangle indices.");
                }

                var materialIndex = primitive.TryGetProperty("material", out var materialElement)
                    ? materialElement.GetInt32()
                    : -1;
                var material = ReadMaterial(materials, materialIndex);
                var groupName = primitiveCount == 1
                    ? objectName
                    : $"{objectName}_{material.Name}";
                var firstIndex = mesh.Triangles.Count;
                var hasTextureCoordinates = mesh.TextureCoordinates.Count > 0 || uvs is not null;
                if (uvs is not null && mesh.TextureCoordinates.Count == 0)
                    mesh.TextureCoordinates.AddRange(Enumerable.Repeat<(double U, double V)?>(null, totalVertices));

                mesh.Vertices.AddRange(positions);
                if (hasTextureCoordinates)
                {
                    mesh.TextureCoordinates.AddRange(uvs is null
                        ? Enumerable.Repeat<(double U, double V)?>(null, positions.Count)
                        : uvs.Select(uv => ((double U, double V)?)uv));
                }

                foreach (var index in indices)
                    mesh.Triangles.Add(checked(index + totalVertices));

                sourceMeshGroups.Add(mesh.Groups.Count);
                mesh.Groups.Add(new MeshGroup(
                    objectName,
                    groupName,
                    material.Name,
                    firstIndex,
                    indices.Count));
                if (!mesh.Materials.Any(existing =>
                        string.Equals(existing.Name, material.Name, StringComparison.Ordinal)))
                {
                    mesh.Materials.Add(material);
                }

                totalVertices += positions.Count;
            }

            meshIndex++;
        }

        if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
            throw new InvalidDataException("GLB contains no supported triangle meshes.");

        ReadNodeHierarchy(mesh, root, groupsBySourceMesh);
        ReadAnimations(mesh, root, views, accessors, binary);
        mesh.EnsureDefaultGroupAndMaterial();
        return mesh;
    }

    private static void ReadNodeHierarchy(
        ObjMesh mesh,
        JsonElement root,
        IReadOnlyList<List<int>> groupsBySourceMesh)
    {
        if (!root.TryGetProperty("nodes", out var nodeElements))
        {
            if (root.TryGetProperty("animations", out var animations) &&
                animations.ValueKind == JsonValueKind.Array &&
                animations.GetArrayLength() > 0)
            {
                throw new InvalidDataException("glTF animation channels require a node hierarchy.");
            }
            return;
        }

        if (nodeElements.ValueKind != JsonValueKind.Array ||
            nodeElements.GetArrayLength() > MaxNodeCount)
        {
            throw new InvalidDataException("glTF node count exceeds the supported safety limit.");
        }

        var parentIndices = new int?[nodeElements.GetArrayLength()];
        var meshIndices = new int?[nodeElements.GetArrayLength()];
        var nodeIndex = 0;
        foreach (var element in nodeElements.EnumerateArray())
        {
            var name = element.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString() ?? $"Node_{nodeIndex}"
                : $"Node_{nodeIndex}";
            var translation = element.TryGetProperty("translation", out var translationElement)
                ? ReadVector3Value(translationElement, "node translation")
                : Vector3.Zero;
            var rotation = element.TryGetProperty("rotation", out var rotationElement)
                ? ReadQuaternionValue(rotationElement)
                : Quaternion.Identity;
            var scale = element.TryGetProperty("scale", out var scaleElement)
                ? ReadVector3Value(scaleElement, "node scale")
                : Vector3.One;
            Matrix4x4? matrix = null;
            if (element.TryGetProperty("matrix", out var matrixElement))
            {
                if (element.TryGetProperty("translation", out _) ||
                    element.TryGetProperty("rotation", out _) ||
                    element.TryGetProperty("scale", out _))
                {
                    throw new InvalidDataException("glTF node cannot define both a matrix and TRS transforms.");
                }
                matrix = ReadMatrixValue(matrixElement);
            }

            if (element.TryGetProperty("mesh", out var meshElement))
            {
                var sourceMeshIndex = meshElement.GetInt32();
                if (sourceMeshIndex < 0 || sourceMeshIndex >= groupsBySourceMesh.Count)
                    throw new InvalidDataException("glTF node references a missing mesh.");
                meshIndices[nodeIndex] = sourceMeshIndex;
            }

            mesh.Nodes.Add(new MeshNode(name, null, translation, rotation, scale, matrix));
            nodeIndex++;
        }

        nodeIndex = 0;
        foreach (var element in nodeElements.EnumerateArray())
        {
            if (element.TryGetProperty("children", out var children))
            {
                if (children.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("glTF node children must be an array.");
                var seenChildren = new HashSet<int>();
                foreach (var childElement in children.EnumerateArray())
                {
                    var child = childElement.GetInt32();
                    if (child < 0 || child >= mesh.Nodes.Count || child == nodeIndex ||
                        !seenChildren.Add(child) || parentIndices[child] is not null)
                    {
                        throw new InvalidDataException("glTF node hierarchy contains an invalid or repeated child.");
                    }
                    parentIndices[child] = nodeIndex;
                }
            }
            nodeIndex++;
        }

        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            mesh.Nodes[index] = mesh.Nodes[index] with { ParentIndex = parentIndices[index] };
            var ancestor = parentIndices[index];
            var depth = 0;
            while (ancestor is { } parent)
            {
                if (parent == index || ++depth > mesh.Nodes.Count)
                    throw new InvalidDataException("glTF node hierarchy contains a cycle.");
                ancestor = parentIndices[parent];
            }
        }

        var sceneIndex = 0;
        if (root.TryGetProperty("scene", out var activeScene))
            sceneIndex = activeScene.GetInt32();
        if (root.TryGetProperty("scenes", out var scenes))
        {
            if (scenes.ValueKind != JsonValueKind.Array ||
                sceneIndex < 0 || sceneIndex >= scenes.GetArrayLength())
            {
                throw new InvalidDataException("glTF active scene index is outside the scene list.");
            }
            if (scenes[sceneIndex].TryGetProperty("nodes", out var roots))
            {
                if (roots.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("glTF scene root nodes must be an array.");
                var seenRoots = new HashSet<int>();
                foreach (var rootElement in roots.EnumerateArray())
                {
                    var rootNode = rootElement.GetInt32();
                    if (rootNode < 0 || rootNode >= mesh.Nodes.Count ||
                        parentIndices[rootNode] is not null || !seenRoots.Add(rootNode))
                    {
                        throw new InvalidDataException("glTF scene references an invalid root node.");
                    }
                    mesh.SceneRoots.Add(rootNode);
                }
            }
        }
        else
        {
            for (var index = 0; index < mesh.Nodes.Count; index++)
                if (parentIndices[index] is null)
                    mesh.SceneRoots.Add(index);
        }

        var attachedMeshes = new HashSet<int>();
        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            if (meshIndices[index] is not { } sourceMesh)
                continue;
            var groupIndices = groupsBySourceMesh[sourceMesh];
            if (groupIndices.Count == 0)
                continue;
            if (attachedMeshes.Add(sourceMesh))
            {
                foreach (var groupIndex in groupIndices)
                    mesh.Groups[groupIndex] = mesh.Groups[groupIndex] with { NodeIndex = index };
            }
            else
            {
                CloneGroupsToNode(mesh, groupIndices, index);
            }
        }

        for (var sourceMesh = 0; sourceMesh < groupsBySourceMesh.Count; sourceMesh++)
        {
            if (groupsBySourceMesh[sourceMesh].Count == 0 || attachedMeshes.Contains(sourceMesh))
                continue;
            var name = mesh.Groups[groupsBySourceMesh[sourceMesh][0]].ObjectName;
            var syntheticIndex = mesh.Nodes.Count;
            mesh.Nodes.Add(new MeshNode(name, null, Vector3.Zero, Quaternion.Identity, Vector3.One));
            mesh.SceneRoots.Add(syntheticIndex);
            foreach (var groupIndex in groupsBySourceMesh[sourceMesh])
                mesh.Groups[groupIndex] = mesh.Groups[groupIndex] with { NodeIndex = syntheticIndex };
        }
    }

    private static void CloneGroupsToNode(ObjMesh mesh, IReadOnlyList<int> groupIndices, int nodeIndex)
    {
        var vertexMap = new Dictionary<int, int>();
        foreach (var groupIndex in groupIndices)
        {
            var sourceGroup = mesh.Groups[groupIndex];
            var firstIndex = mesh.Triangles.Count;
            for (var index = sourceGroup.FirstIndex; index < sourceGroup.FirstIndex + sourceGroup.IndexCount; index++)
            {
                var sourceVertex = mesh.Triangles[index];
                if (!vertexMap.TryGetValue(sourceVertex, out var targetVertex))
                {
                    targetVertex = mesh.Vertices.Count;
                    vertexMap.Add(sourceVertex, targetVertex);
                    mesh.Vertices.Add(mesh.Vertices[sourceVertex]);
                    if (mesh.TextureCoordinates.Count > 0)
                        mesh.TextureCoordinates.Add(mesh.TextureCoordinates[sourceVertex]);
                }
                mesh.Triangles.Add(targetVertex);
            }
            mesh.Groups.Add(sourceGroup with
            {
                FirstIndex = firstIndex,
                IndexCount = mesh.Triangles.Count - firstIndex,
                NodeIndex = nodeIndex
            });
        }
    }

    private static void ReadAnimations(
        ObjMesh mesh,
        JsonElement root,
        JsonElement views,
        JsonElement accessors,
        ReadOnlyMemory<byte> binary)
    {
        if (!root.TryGetProperty("animations", out var animations))
            return;
        if (animations.ValueKind != JsonValueKind.Array ||
            animations.GetArrayLength() > MaxAnimationCount)
        {
            throw new InvalidDataException("glTF animation count exceeds the supported safety limit.");
        }

        var animationIndex = 0;
        long totalKeyframeCount = 0;
        foreach (var animation in animations.EnumerateArray())
        {
            var name = animation.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString() ?? $"Animation_{animationIndex}"
                : $"Animation_{animationIndex}";
            var samplers = animation.GetProperty("samplers");
            var channels = animation.GetProperty("channels");
            if (samplers.ValueKind != JsonValueKind.Array ||
                channels.ValueKind != JsonValueKind.Array ||
                channels.GetArrayLength() == 0 ||
                channels.GetArrayLength() > MaxAnimationChannelCount)
            {
                throw new InvalidDataException("glTF animation channels are missing, malformed, or too numerous.");
            }

            var parsedChannels = new List<MeshAnimationChannel>();
            var targets = new HashSet<(int Node, AnimationTargetPath Path)>();
            var duration = 0f;
            foreach (var channelElement in channels.EnumerateArray())
            {
                var samplerIndex = channelElement.GetProperty("sampler").GetInt32();
                if (samplerIndex < 0 || samplerIndex >= samplers.GetArrayLength())
                    throw new InvalidDataException("glTF animation channel references a missing sampler.");
                var target = channelElement.GetProperty("target");
                var targetNode = target.GetProperty("node").GetInt32();
                if (targetNode < 0 || targetNode >= mesh.Nodes.Count)
                    throw new InvalidDataException("glTF animation channel references a missing node.");
                var targetPath = target.GetProperty("path").GetString() switch
                {
                    "translation" => AnimationTargetPath.Translation,
                    "rotation" => AnimationTargetPath.Rotation,
                    "scale" => AnimationTargetPath.Scale,
                    "weights" => throw new InvalidDataException("glTF morph-weight animation is not supported."),
                    _ => throw new InvalidDataException("glTF animation channel targets an unsupported property.")
                };
                if (mesh.Nodes[targetNode].Matrix is not null)
                    throw new InvalidDataException("glTF animation cannot target a node with a matrix transform.");
                if (!targets.Add((targetNode, targetPath)))
                    throw new InvalidDataException("glTF animation contains duplicate channels for one node property.");

                var sampler = samplers[samplerIndex];
                var interpolation = sampler.TryGetProperty("interpolation", out var interpolationElement)
                    ? interpolationElement.GetString()
                    : "LINEAR";
                var interpolationMode = interpolation switch
                {
                    "LINEAR" => AnimationInterpolation.Linear,
                    "STEP" => AnimationInterpolation.Step,
                    "CUBICSPLINE" => AnimationInterpolation.CubicSpline,
                    _ => throw new InvalidDataException($"glTF animation interpolation '{interpolation}' is unsupported.")
                };
                var times = ReadAnimationTimes(
                    accessors,
                    views,
                    binary,
                    sampler.GetProperty("input").GetInt32());
                if (times.Count == 0 || times[0] < 0)
                    throw new InvalidDataException("glTF animation input accessor has no non-negative key times.");
                totalKeyframeCount = checked(totalKeyframeCount + times.Count);
                if (totalKeyframeCount > MaxAnimationKeyframeCount)
                    throw new InvalidDataException("glTF animation keyframe count exceeds the supported safety limit.");
                for (var index = 1; index < times.Count; index++)
                    if (times[index] <= times[index - 1])
                        throw new InvalidDataException("glTF animation key times must increase strictly.");

                var components = targetPath == AnimationTargetPath.Rotation ? 4 : 3;
                var output = ReadAnimationValues(
                    accessors,
                    views,
                    binary,
                    sampler.GetProperty("output").GetInt32(),
                    components);
                var expectedOutputCount = checked(times.Count *
                    (interpolationMode == AnimationInterpolation.CubicSpline ? 3 : 1));
                if (output.Count != expectedOutputCount)
                    throw new InvalidDataException("glTF animation output count does not match its input keys.");

                var keyframes = new List<MeshAnimationKeyframe>(times.Count);
                for (var index = 0; index < times.Count; index++)
                {
                    var valueIndex = interpolationMode == AnimationInterpolation.CubicSpline
                        ? checked(index * 3 + 1)
                        : index;
                    var value = output[valueIndex];
                    var inTangent = interpolationMode == AnimationInterpolation.CubicSpline
                        ? output[valueIndex - 1]
                        : Vector4.Zero;
                    var outTangent = interpolationMode == AnimationInterpolation.CubicSpline
                        ? output[valueIndex + 1]
                        : Vector4.Zero;
                    if (targetPath == AnimationTargetPath.Rotation)
                        ValidateQuaternion(value);
                    keyframes.Add(new MeshAnimationKeyframe(times[index], value, inTangent, outTangent));
                }

                duration = Math.Max(duration, times[^1]);
                parsedChannels.Add(new MeshAnimationChannel(
                    targetNode,
                    targetPath,
                    interpolationMode,
                    keyframes));
            }

            mesh.Animations.Add(new MeshAnimationClip(name, duration, parsedChannels));
            animationIndex++;
        }
    }

    private static List<float> ReadAnimationTimes(
        JsonElement accessors,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int accessorIndex)
    {
        var accessor = GetAccessor(accessors, accessorIndex, "SCALAR", 5126);
        var (bytes, stride, count) = GetAccessorBytes(accessor, views, binary, 1, sizeof(float));
        var values = new List<float>(count);
        for (var index = 0; index < count; index++)
            values.Add(checked((float)ReadSingle(bytes.Span.Slice(checked(index * stride), sizeof(float)))));
        return values;
    }

    private static List<Vector4> ReadAnimationValues(
        JsonElement accessors,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int accessorIndex,
        int componentCount)
    {
        var accessor = GetAccessor(
            accessors,
            accessorIndex,
            componentCount == 4 ? "VEC4" : "VEC3",
            5126);
        var (bytes, stride, count) = GetAccessorBytes(accessor, views, binary, componentCount, sizeof(float));
        var values = new List<Vector4>(count);
        for (var index = 0; index < count; index++)
        {
            var item = bytes.Span.Slice(checked(index * stride), checked(componentCount * sizeof(float)));
            values.Add(new Vector4(
                (float)ReadSingle(item),
                (float)ReadSingle(item[4..]),
                (float)ReadSingle(item[8..]),
                componentCount == 4 ? (float)ReadSingle(item[12..]) : 0));
        }
        return values;
    }

    private static Vector3 ReadVector3Value(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 3)
            throw new InvalidDataException($"glTF {propertyName} must contain three numeric values.");
        var value = new Vector3(
            ReadFiniteFloat(element[0]),
            ReadFiniteFloat(element[1]),
            ReadFiniteFloat(element[2]));
        return value;
    }

    private static Quaternion ReadQuaternionValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 4)
            throw new InvalidDataException("glTF node rotation must contain four numeric values.");
        var value = new Vector4(
            ReadFiniteFloat(element[0]),
            ReadFiniteFloat(element[1]),
            ReadFiniteFloat(element[2]),
            ReadFiniteFloat(element[3]));
        ValidateQuaternion(value);
        return Quaternion.Normalize(new Quaternion(value.X, value.Y, value.Z, value.W));
    }

    private static Matrix4x4 ReadMatrixValue(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() != 16)
            throw new InvalidDataException("glTF node matrix must contain sixteen numeric values.");
        var values = element.EnumerateArray().Select(ReadFiniteFloat).ToArray();
        return new Matrix4x4(
            values[0], values[4], values[8], values[12],
            values[1], values[5], values[9], values[13],
            values[2], values[6], values[10], values[14],
            values[3], values[7], values[11], values[15]);
    }

    private static float ReadFiniteFloat(JsonElement element)
    {
        var value = element.GetSingle();
        if (!float.IsFinite(value))
            throw new InvalidDataException("glTF node transform contains a non-finite value.");
        return value;
    }

    private static void ValidateQuaternion(Vector4 value)
    {
        var lengthSquared = value.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared < 1e-12f)
            throw new InvalidDataException("glTF animation contains an invalid quaternion.");
    }

    private static List<(double X, double Y, double Z)> ReadVector3(
        JsonElement accessors,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int accessorIndex)
    {
        var accessor = GetAccessor(accessors, accessorIndex, "VEC3", 5126);
        var (bytes, stride, count) = GetAccessorBytes(accessor, views, binary, 3, sizeof(float));
        var values = new List<(double X, double Y, double Z)>(count);
        for (var index = 0; index < count; index++)
        {
            var item = bytes.Span.Slice(checked(index * stride), 12);
            values.Add((
                ReadSingle(item),
                ReadSingle(item[4..]),
                ReadSingle(item[8..])));
        }
        return values;
    }

    private static List<(double U, double V)> ReadVector2(
        JsonElement accessors,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int accessorIndex)
    {
        var accessor = GetAccessor(accessors, accessorIndex, "VEC2", 5126);
        var (bytes, stride, count) = GetAccessorBytes(accessor, views, binary, 2, sizeof(float));
        var values = new List<(double U, double V)>(count);
        for (var index = 0; index < count; index++)
        {
            var item = bytes.Span.Slice(checked(index * stride), 8);
            values.Add((ReadSingle(item), ReadSingle(item[4..])));
        }
        return values;
    }

    private static List<int> ReadIndices(
        JsonElement accessors,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int accessorIndex)
    {
        if (accessorIndex < 0 || accessorIndex >= accessors.GetArrayLength())
            throw new InvalidDataException("GLB index accessor is out of range.");

        var accessor = accessors[accessorIndex];
        if (!string.Equals(accessor.GetProperty("type").GetString(), "SCALAR", StringComparison.Ordinal))
            throw new InvalidDataException("GLB index accessor must be scalar.");

        var componentType = accessor.GetProperty("componentType").GetInt32();
        var componentSize = componentType switch
        {
            5121 => 1,
            5123 => 2,
            5125 => 4,
            _ => throw new InvalidDataException("Unsupported GLB index component type.")
        };
        var (bytes, stride, count) = GetAccessorBytes(accessor, views, binary, 1, componentSize);
        var indices = new List<int>(count);
        for (var index = 0; index < count; index++)
        {
            var item = bytes.Span.Slice(checked(index * stride), componentSize);
            indices.Add(componentSize switch
            {
                1 => item[0],
                2 => BinaryPrimitives.ReadUInt16LittleEndian(item),
                _ => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(item))
            });
        }
        return indices;
    }

    private static JsonElement GetAccessor(JsonElement accessors, int index, string type, int componentType)
    {
        if (index < 0 || index >= accessors.GetArrayLength())
            throw new InvalidDataException("GLB vertex accessor is out of range.");
        var accessor = accessors[index];
        if (!string.Equals(accessor.GetProperty("type").GetString(), type, StringComparison.Ordinal) ||
            accessor.GetProperty("componentType").GetInt32() != componentType)
        {
            throw new InvalidDataException($"GLB attribute accessor must contain {type} float values.");
        }
        return accessor;
    }

    private static (ReadOnlyMemory<byte> Bytes, int Stride, int Count) GetAccessorBytes(
        JsonElement accessor,
        JsonElement views,
        ReadOnlyMemory<byte> binary,
        int componentCount,
        int componentSize)
    {
        if (accessor.TryGetProperty("sparse", out _))
            throw new InvalidDataException("Sparse GLB accessors are not supported.");

        var count = accessor.GetProperty("count").GetInt32();
        var viewIndex = accessor.GetProperty("bufferView").GetInt32();
        if (count < 0 || count > MaxAccessorCount || viewIndex < 0 || viewIndex >= views.GetArrayLength())
            throw new InvalidDataException("GLB accessor count or buffer view is outside the supported range.");

        var view = views[viewIndex];
        if (view.TryGetProperty("buffer", out var bufferIndex) && bufferIndex.GetInt32() != 0)
            throw new InvalidDataException("External GLB buffers are not supported.");

        var viewOffset = view.TryGetProperty("byteOffset", out var viewOffsetElement)
            ? viewOffsetElement.GetInt32()
            : 0;
        var viewLength = view.GetProperty("byteLength").GetInt32();
        var elementSize = checked(componentCount * componentSize);
        var stride = view.TryGetProperty("byteStride", out var strideElement)
            ? strideElement.GetInt32()
            : elementSize;
        var accessorOffset = accessor.TryGetProperty("byteOffset", out var accessorOffsetElement)
            ? accessorOffsetElement.GetInt32()
            : 0;
        if (stride < elementSize || viewOffset < 0 || viewLength < 0 || accessorOffset < 0)
            throw new InvalidDataException("GLB buffer view has invalid byte bounds.");

        var start = checked(viewOffset + accessorOffset);
        var finalByte = count == 0
            ? start
            : checked(start + (long)(count - 1) * stride + elementSize);
        var viewEnd = checked((long)viewOffset + viewLength);
        if (start < viewOffset || finalByte > viewEnd || viewEnd > binary.Length)
            throw new InvalidDataException("GLB accessor references data outside the binary buffer.");

        return (binary.Slice(start, checked((int)(finalByte - start))), stride, count);
    }

    private static MeshMaterial ReadMaterial(JsonElement materials, int index)
    {
        if (index < 0)
            return new MeshMaterial(MeshMaterial.DefaultName);
        if (materials.ValueKind != JsonValueKind.Array || index >= materials.GetArrayLength())
            throw new InvalidDataException("GLB primitive references a missing material.");

        var element = materials[index];
        var name = element.TryGetProperty("name", out var nameElement)
            ? nameElement.GetString() ?? $"Material_{index}"
            : $"Material_{index}";
        var color = (R: 1d, G: 1d, B: 1d, A: 1d);
        var metallic = 0d;
        var roughness = 1d;
        if (element.TryGetProperty("pbrMetallicRoughness", out var pbr))
        {
            if (pbr.TryGetProperty("baseColorFactor", out var factors) &&
                factors.ValueKind == JsonValueKind.Array && factors.GetArrayLength() >= 4)
            {
                color = (
                    factors[0].GetDouble(),
                    factors[1].GetDouble(),
                    factors[2].GetDouble(),
                    factors[3].GetDouble());
            }
            if (pbr.TryGetProperty("metallicFactor", out var metallicElement))
                metallic = metallicElement.GetDouble();
            if (pbr.TryGetProperty("roughnessFactor", out var roughnessElement))
                roughness = roughnessElement.GetDouble();
        }

        if (!double.IsFinite(color.R) || !double.IsFinite(color.G) ||
            !double.IsFinite(color.B) || !double.IsFinite(color.A) ||
            !double.IsFinite(metallic) || !double.IsFinite(roughness))
        {
            throw new InvalidDataException("GLB material contains non-finite properties.");
        }

        return new MeshMaterial(name)
        {
            BaseColorFactor = color,
            MetallicFactor = metallic,
            RoughnessFactor = roughness
        };
    }

    private static double ReadSingle(ReadOnlySpan<byte> bytes)
    {
        var value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes));
        if (!float.IsFinite(value))
            throw new InvalidDataException("GLB mesh contains a non-finite vertex attribute.");
        return value;
    }
}
