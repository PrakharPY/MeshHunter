using System.Buffers.Binary;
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
        return (document, stream.ToArray());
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
