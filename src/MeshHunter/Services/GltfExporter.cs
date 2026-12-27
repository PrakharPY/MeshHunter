using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using MeshHunter.Models;

namespace MeshHunter.Services;

/// <summary>Writes grouped, material-aware glTF 2.0 and binary GLB files.</summary>
public sealed class GltfExporter : IModelExporter
{
    private const int ArrayBufferTarget = 34962;
    private const int ElementArrayBufferTarget = 34963;
    private const int FloatComponentType = 5126;
    private const int UnsignedIntComponentType = 5125;

    public string Format => "glTF 2.0 / GLB";
    public string FileExtension => ".gltf";

    public void Export(ObjMesh mesh, string destinationPath)
    {
        var binaryPath = Path.ChangeExtension(destinationPath, ".bin");
        var document = BuildDocument(
            mesh,
            Path.GetExtension(destinationPath).Equals(".glb", StringComparison.OrdinalIgnoreCase)
                ? null
                : Path.GetFileName(binaryPath));
        if (Path.GetExtension(destinationPath).Equals(".glb", StringComparison.OrdinalIgnoreCase))
            ExportGlb(document.Json, document.Binary, destinationPath);
        else
        {
            File.WriteAllBytes(binaryPath, document.Binary);
            File.WriteAllText(
                destinationPath,
                JsonSerializer.Serialize(
                    document.Json,
                    new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
    }

    private static (object Json, byte[] Binary) BuildDocument(ObjMesh mesh, string? bufferUri)
    {
        if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
            throw new InvalidDataException("Cannot export an empty mesh.");
        if (mesh.Animations.Count > 0 && mesh.Nodes.Count == 0)
            throw new InvalidDataException("Animated meshes require a node hierarchy for glTF export.");
        if (mesh.TextureCoordinates.Count != 0 && mesh.TextureCoordinates.Count != mesh.Vertices.Count)
            throw new InvalidDataException("Mesh texture coordinates must be empty or match the vertex count.");

        var groups = mesh.GetEffectiveGroups();
        ValidateGroups(mesh, groups);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        var bufferViews = new List<object>();
        var accessors = new List<object>();
        var meshDocuments = new List<object>();
        var nodes = new List<Dictionary<string, object>>();
        var sceneRoots = new List<int>();
        var objectNodes = new Dictionary<string, (int NodeIndex, List<int> Children)>(StringComparer.Ordinal);
        var objectGroupCounts = groups
            .GroupBy(group => group.ObjectName, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var materials = new List<object>();
        var materialIndices = new Dictionary<string, int>(StringComparer.Ordinal);
        var textureUris = new List<string>();
        var textureIndices = new Dictionary<string, int>(StringComparer.Ordinal);

        int GetMaterialIndex(MeshMaterial material)
        {
            if (materialIndices.TryGetValue(material.Name, out var existing))
                return existing;

            var pbr = new Dictionary<string, object>
            {
                ["baseColorFactor"] = new[]
                {
                    ToFactor(material.BaseColorFactor.R),
                    ToFactor(material.BaseColorFactor.G),
                    ToFactor(material.BaseColorFactor.B),
                    ToFactor(material.BaseColorFactor.A)
                },
                ["metallicFactor"] = ToFactor(material.MetallicFactor),
                ["roughnessFactor"] = ToFactor(material.RoughnessFactor)
            };
            if (!string.IsNullOrWhiteSpace(material.BaseColorTexture))
            {
                var uri = FormatTextureUri(material.BaseColorTexture);
                if (!textureIndices.TryGetValue(uri, out var textureIndex))
                {
                    textureIndex = textureUris.Count;
                    textureUris.Add(uri);
                    textureIndices.Add(uri, textureIndex);
                }
                pbr["baseColorTexture"] = new { index = textureIndex };
            }

            var color = material.BaseColorFactor;
            var materialDocument = new Dictionary<string, object>
            {
                ["name"] = material.Name,
                ["pbrMetallicRoughness"] = pbr
            };
            if (color.A < 1)
                materialDocument["alphaMode"] = "BLEND";
            var index = materials.Count;
            materials.Add(materialDocument);
            materialIndices.Add(material.Name, index);
            return index;
        }

        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var group = groups[groupIndex];
            var groupIndices = new int[group.IndexCount];
            var remappedVertices = new Dictionary<int, int>();
            var sourceVertices = new List<int>();
            for (var index = 0; index < group.IndexCount; index++)
            {
                var sourceVertex = mesh.Triangles[group.FirstIndex + index];
                if (sourceVertex < 0 || sourceVertex >= mesh.Vertices.Count)
                    throw new InvalidDataException("Mesh contains an invalid triangle index.");
                if (!remappedVertices.TryGetValue(sourceVertex, out var remapped))
                {
                    remapped = sourceVertices.Count;
                    remappedVertices.Add(sourceVertex, remapped);
                    sourceVertices.Add(sourceVertex);
                }
                groupIndices[index] = remapped;
            }

            var positionsOffset = checked((int)stream.Position);
            var min = new[] { float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity };
            var max = new[] { float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity };
            foreach (var sourceVertex in sourceVertices)
            {
                var (x, y, z) = mesh.Vertices[sourceVertex];
                var values = new[] { ToFiniteFloat(x), ToFiniteFloat(y), ToFiniteFloat(z) };
                for (var axis = 0; axis < 3; axis++)
                {
                    min[axis] = Math.Min(min[axis], values[axis]);
                    max[axis] = Math.Max(max[axis], values[axis]);
                    writer.Write(values[axis]);
                }
            }

            var positionView = bufferViews.Count;
            bufferViews.Add(new
            {
                buffer = 0,
                byteOffset = positionsOffset,
                byteLength = sourceVertices.Count * 3 * sizeof(float),
                target = ArrayBufferTarget
            });
            var attributes = new Dictionary<string, int>
            {
                ["POSITION"] = accessors.Count
            };
            accessors.Add(new
            {
                bufferView = positionView,
                byteOffset = 0,
                componentType = FloatComponentType,
                count = sourceVertices.Count,
                type = "VEC3",
                min,
                max
            });

            if (mesh.TextureCoordinates.Count > 0)
            {
                if (sourceVertices.Any(vertex => mesh.TextureCoordinates[vertex] is null))
                    throw new InvalidDataException("glTF cannot represent missing per-vertex texture coordinates.");
                var textureOffset = checked((int)stream.Position);
                foreach (var sourceVertex in sourceVertices)
                {
                    var (u, v) = mesh.TextureCoordinates[sourceVertex]!.Value;
                    writer.Write(ToFiniteFloat(u));
                    writer.Write(ToFiniteFloat(v));
                }
                var textureView = bufferViews.Count;
                bufferViews.Add(new
                {
                    buffer = 0,
                    byteOffset = textureOffset,
                    byteLength = sourceVertices.Count * 2 * sizeof(float),
                    target = ArrayBufferTarget
                });
                attributes["TEXCOORD_0"] = accessors.Count;
                accessors.Add(new
                {
                    bufferView = textureView,
                    byteOffset = 0,
                    componentType = FloatComponentType,
                    count = sourceVertices.Count,
                    type = "VEC2"
                });
            }

            while (stream.Position % 4 != 0)
                writer.Write((byte)0);
            var indexOffset = checked((int)stream.Position);
            foreach (var index in groupIndices)
                writer.Write((uint)index);

            var indexView = bufferViews.Count;
            bufferViews.Add(new
            {
                buffer = 0,
                byteOffset = indexOffset,
                byteLength = groupIndices.Length * sizeof(uint),
                target = ElementArrayBufferTarget
            });
            var indexAccessor = accessors.Count;
            accessors.Add(new
            {
                bufferView = indexView,
                byteOffset = 0,
                componentType = UnsignedIntComponentType,
                count = groupIndices.Length,
                type = "SCALAR"
            });

            var materialIndex = GetMaterialIndex(mesh.GetMaterial(group.MaterialName));
            meshDocuments.Add(new
            {
                name = group.Name,
                primitives = new[]
                {
                    new
                    {
                        attributes,
                        indices = indexAccessor,
                        material = materialIndex,
                        mode = 4
                    }
                }
            });

            if (mesh.Nodes.Count > 0)
                continue;

            if (objectGroupCounts[group.ObjectName] == 1 &&
                string.Equals(group.Name, group.ObjectName, StringComparison.Ordinal))
            {
                var nodeIndex = nodes.Count;
                nodes.Add(new Dictionary<string, object>
                {
                    ["name"] = group.ObjectName,
                    ["mesh"] = groupIndex
                });
                sceneRoots.Add(nodeIndex);
            }
            else
            {
                if (!objectNodes.TryGetValue(group.ObjectName, out var objectNode))
                {
                    objectNode = (nodes.Count, []);
                    objectNodes.Add(group.ObjectName, objectNode);
                    nodes.Add(new Dictionary<string, object>
                    {
                        ["name"] = group.ObjectName,
                        ["children"] = objectNode.Children
                    });
                    sceneRoots.Add(objectNode.NodeIndex);
                }

                var childNode = nodes.Count;
                nodes.Add(new Dictionary<string, object>
                {
                    ["name"] = group.Name,
                    ["mesh"] = groupIndex
                });
                objectNode.Children.Add(childNode);
            }
        }

        if (mesh.Nodes.Count > 0)
            AddSourceNodes(mesh, groups, nodes, sceneRoots);
        var animationDocuments = mesh.Animations
            .Select(clip => BuildAnimationDocument(
                clip,
                mesh.Nodes,
                writer,
                stream,
                bufferViews,
                accessors))
            .ToArray();

        writer.Flush();
        var document = new Dictionary<string, object>
        {
            ["asset"] = new { version = "2.0", generator = "MeshHunter" },
            ["scene"] = 0,
            ["scenes"] = new[] { new { nodes = sceneRoots } },
            ["nodes"] = nodes,
            ["meshes"] = meshDocuments,
            ["materials"] = materials,
            ["buffers"] = bufferUri is null
                ? new[] { new Dictionary<string, object> { ["byteLength"] = stream.Length } }
                : new[] { new Dictionary<string, object> { ["byteLength"] = stream.Length, ["uri"] = bufferUri } },
            ["bufferViews"] = bufferViews,
            ["accessors"] = accessors
        };
        if (textureUris.Count > 0)
        {
            document["images"] = textureUris.Select(uri => (object)new { uri }).ToArray();
            document["textures"] = textureUris
                .Select((_, index) => (object)new { source = index })
                .ToArray();
        }
        if (animationDocuments.Length > 0)
            document["animations"] = animationDocuments;
        return (document, stream.ToArray());
    }

    private static void AddSourceNodes(
        ObjMesh mesh,
        IReadOnlyList<MeshGroup> groups,
        List<Dictionary<string, object>> nodes,
        List<int> sceneRoots)
    {
        var childLists = Enumerable.Range(0, mesh.Nodes.Count)
            .Select(_ => new List<int>())
            .ToArray();
        nodes.AddRange(Enumerable.Range(0, mesh.Nodes.Count)
            .Select(_ => new Dictionary<string, object>()));
        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            var sourceNode = mesh.Nodes[index];
            if (sourceNode.ParentIndex is { } parent &&
                (parent < 0 || parent >= mesh.Nodes.Count || parent == index))
            {
                throw new InvalidDataException("Mesh hierarchy contains an invalid parent node.");
            }
            var node = new Dictionary<string, object> { ["name"] = sourceNode.Name };
            if (sourceNode.Matrix is { } matrix)
            {
                node["matrix"] = new[]
                {
                    matrix.M11, matrix.M21, matrix.M31, matrix.M41,
                    matrix.M12, matrix.M22, matrix.M32, matrix.M42,
                    matrix.M13, matrix.M23, matrix.M33, matrix.M43,
                    matrix.M14, matrix.M24, matrix.M34, matrix.M44
                };
            }
            else
            {
                node["translation"] = new[]
                {
                    sourceNode.Translation.X, sourceNode.Translation.Y, sourceNode.Translation.Z
                };
                node["rotation"] = new[]
                {
                    sourceNode.Rotation.X, sourceNode.Rotation.Y,
                    sourceNode.Rotation.Z, sourceNode.Rotation.W
                };
                node["scale"] = new[] { sourceNode.Scale.X, sourceNode.Scale.Y, sourceNode.Scale.Z };
            }

            var nodeGroups = groups
                .Select((group, groupIndex) => (group, groupIndex))
                .Where(item => item.group.NodeIndex == index)
                .ToArray();
            if (nodeGroups.Length == 1)
            {
                node["mesh"] = nodeGroups[0].groupIndex;
            }
            else if (nodeGroups.Length > 1)
            {
                foreach (var (group, groupIndex) in nodeGroups)
                {
                    var childIndex = nodes.Count;
                    nodes.Add(new Dictionary<string, object>
                    {
                        ["name"] = group.Name,
                        ["mesh"] = groupIndex
                    });
                    childLists[index].Add(childIndex);
                }
            }

            nodes[index] = node;
        }

        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            var parent = mesh.Nodes[index].ParentIndex;
            if (parent is { } parentIndex)
            {
                childLists[parentIndex].Add(index);
            }
            var ancestor = parent;
            var depth = 0;
            while (ancestor is { } ancestorIndex)
            {
                if (ancestorIndex == index || ++depth > mesh.Nodes.Count)
                    throw new InvalidDataException("Mesh hierarchy contains a cycle.");
                ancestor = mesh.Nodes[ancestorIndex].ParentIndex;
            }
        }

        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            if (childLists[index].Count > 0)
                nodes[index]["children"] = childLists[index];
        }

        foreach (var group in groups)
        {
            if (group.NodeIndex is not { } nodeIndex ||
                nodeIndex < 0 || nodeIndex >= mesh.Nodes.Count)
            {
                throw new InvalidDataException("Animated mesh groups must be attached to a valid hierarchy node.");
            }
        }

        if (mesh.SceneRoots.Count > 0)
        {
            foreach (var root in mesh.SceneRoots)
            {
                if (root < 0 || root >= mesh.Nodes.Count ||
                    mesh.Nodes[root].ParentIndex is not null)
                {
                    throw new InvalidDataException("Mesh hierarchy contains an invalid scene root.");
                }
                sceneRoots.Add(root);
            }
        }
        else
        {
            for (var index = 0; index < mesh.Nodes.Count; index++)
                if (mesh.Nodes[index].ParentIndex is null)
                    sceneRoots.Add(index);
        }
    }

    private static object BuildAnimationDocument(
        MeshAnimationClip clip,
        IReadOnlyList<MeshNode> nodes,
        BinaryWriter writer,
        MemoryStream stream,
        List<object> bufferViews,
        List<object> accessors)
    {
        if (clip.Channels.Count == 0 ||
            !float.IsFinite(clip.Duration) ||
            clip.Duration < 0)
        {
            throw new InvalidDataException("Animation clip has no channels or an invalid duration.");
        }

        var samplers = new List<object>();
        var channels = new List<object>();
        var targetProperties = new HashSet<(int Node, AnimationTargetPath Path)>();
        long totalKeys = 0;
        foreach (var channel in clip.Channels)
        {
            if (channel.Keyframes.Count == 0)
                throw new InvalidDataException("Cannot export an animation channel without keyframes.");
            var times = channel.Keyframes.Select(keyframe => ToFiniteFloat(keyframe.Time)).ToArray();
            for (var index = 1; index < times.Length; index++)
                if (times[index] <= times[index - 1])
                    throw new InvalidDataException("Animation keyframe times must increase strictly.");
            if (channel.NodeIndex < 0)
                throw new InvalidDataException("Animation channel references an invalid node.");
            if (channel.NodeIndex >= nodes.Count)
                throw new InvalidDataException("Animation channel references a node outside the hierarchy.");
            if (nodes[channel.NodeIndex].Matrix is not null)
                throw new InvalidDataException("Animation channels cannot target a node with a matrix transform.");
            if (!targetProperties.Add((channel.NodeIndex, channel.Path)))
                throw new InvalidDataException("Animation contains duplicate channels for one node property.");
            totalKeys = checked(totalKeys + channel.Keyframes.Count);
            if (totalKeys > 4_000_000)
                throw new InvalidDataException("Animation keyframe count exceeds the supported safety limit.");
            if (times[0] < 0 || times[^1] > clip.Duration)
                throw new InvalidDataException("Animation keyframe times are outside the clip duration.");

            var inputAccessor = AddFloatAccessor(
                writer,
                stream,
                bufferViews,
                accessors,
                times,
                "SCALAR",
                min: [times[0]],
                max: [times[^1]]);
            var isRotation = channel.Path == AnimationTargetPath.Rotation;
            var components = isRotation ? 4 : 3;
            var outputValues = new List<float>(
                checked(channel.Keyframes.Count * components *
                        (channel.Interpolation == AnimationInterpolation.CubicSpline ? 3 : 1)));
            foreach (var keyframe in channel.Keyframes)
            {
                if (channel.Interpolation == AnimationInterpolation.CubicSpline)
                    AppendValue(outputValues, keyframe.InTangent, components);
                AppendValue(outputValues, keyframe.Value, components);
                if (channel.Interpolation == AnimationInterpolation.CubicSpline)
                    AppendValue(outputValues, keyframe.OutTangent, components);
            }
            var outputAccessor = AddFloatAccessor(
                writer,
                stream,
                bufferViews,
                accessors,
                outputValues.ToArray(),
                components == 4 ? "VEC4" : "VEC3",
                min: null,
                max: null);
            var samplerIndex = samplers.Count;
            samplers.Add(new
            {
                input = inputAccessor,
                output = outputAccessor,
                interpolation = channel.Interpolation switch
                {
                    AnimationInterpolation.Linear => "LINEAR",
                    AnimationInterpolation.Step => "STEP",
                    AnimationInterpolation.CubicSpline => "CUBICSPLINE",
                    _ => throw new InvalidDataException("Animation uses an unsupported interpolation mode.")
                }
            });
            channels.Add(new
            {
                sampler = samplerIndex,
                target = new
                {
                    node = channel.NodeIndex,
                    path = channel.Path switch
                    {
                        AnimationTargetPath.Translation => "translation",
                        AnimationTargetPath.Rotation => "rotation",
                        AnimationTargetPath.Scale => "scale",
                        _ => throw new InvalidDataException("Animation targets an unsupported node property.")
                    }
                }
            });
        }

        return new { name = clip.Name, samplers, channels };
    }

    private static int AddFloatAccessor(
        BinaryWriter writer,
        MemoryStream stream,
        List<object> bufferViews,
        List<object> accessors,
        IReadOnlyList<float> values,
        string type,
        float[]? min,
        float[]? max)
    {
        while (stream.Position % 4 != 0)
            writer.Write((byte)0);
        var byteOffset = checked((int)stream.Position);
        foreach (var value in values)
            writer.Write(ToFiniteFloat(value));
        var components = type switch
        {
            "SCALAR" => 1,
            "VEC3" => 3,
            "VEC4" => 4,
            _ => throw new InvalidDataException("Animation accessor has an unsupported value type.")
        };
        if (values.Count == 0 || values.Count % components != 0)
            throw new InvalidDataException("Animation accessor values have an invalid component count.");
        var viewIndex = bufferViews.Count;
        bufferViews.Add(new
        {
            buffer = 0,
            byteOffset,
            byteLength = checked(values.Count * sizeof(float))
        });
        var accessorIndex = accessors.Count;
        var accessor = new Dictionary<string, object>
        {
            ["bufferView"] = viewIndex,
            ["byteOffset"] = 0,
            ["componentType"] = FloatComponentType,
            ["count"] = values.Count / components,
            ["type"] = type
        };
        if (min is not null)
            accessor["min"] = min;
        if (max is not null)
            accessor["max"] = max;
        accessors.Add(accessor);
        return accessorIndex;
    }

    private static void AppendValue(List<float> values, Vector4 value, int components)
    {
        values.Add(ToFiniteFloat(value.X));
        values.Add(ToFiniteFloat(value.Y));
        values.Add(ToFiniteFloat(value.Z));
        if (components == 4)
            values.Add(ToFiniteFloat(value.W));
    }

    private static void ValidateGroups(ObjMesh mesh, IReadOnlyList<MeshGroup> groups)
    {
        var expectedIndex = 0;
        foreach (var group in groups.OrderBy(group => group.FirstIndex))
        {
            if (group.FirstIndex != expectedIndex ||
                group.IndexCount <= 0 ||
                group.IndexCount % 3 != 0 ||
                (long)group.FirstIndex + group.IndexCount > mesh.Triangles.Count)
            {
                throw new InvalidDataException("Mesh groups must cover contiguous triangle ranges.");
            }
            expectedIndex += group.IndexCount;
        }
        if (expectedIndex != mesh.Triangles.Count)
            throw new InvalidDataException("Mesh groups do not cover the mesh triangle data.");
    }

    private static float ToFiniteFloat(double value)
    {
        var result = (float)value;
        if (!double.IsFinite(value) || !float.IsFinite(result))
            throw new InvalidDataException("Mesh contains a non-finite or out-of-range value.");
        return result;
    }

    private static double ToFactor(double value)
    {
        if (!double.IsFinite(value))
            throw new InvalidDataException("Material contains a non-finite factor.");
        return Math.Clamp(value, 0, 1);
    }

    private static string FormatTextureUri(string uri)
    {
        var segments = uri.Trim().Replace('\\', '/').Split('/');
        return string.Join("/", segments.Select(segment =>
            segment is "." or ".." ? segment : Uri.EscapeDataString(segment)));
    }

    private static void ExportGlb(object document, byte[] binary, string destinationPath)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(document);
        var jsonLength = (json.Length + 3) & ~3;
        var binaryLength = (binary.Length + 3) & ~3;
        var totalLength = checked(12 + 8 + jsonLength + 8 + binaryLength);

        using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: false);
        writer.Write(0x46546C67);
        writer.Write(2);
        writer.Write(totalLength);
        writer.Write(jsonLength);
        writer.Write(0x4E4F534A);
        writer.Write(json);
        for (var index = json.Length; index < jsonLength; index++)
            writer.Write((byte)0x20);
        writer.Write(binaryLength);
        writer.Write(0x004E4942);
        writer.Write(binary);
        for (var index = binary.Length; index < binaryLength; index++)
            writer.Write((byte)0);
    }
}
