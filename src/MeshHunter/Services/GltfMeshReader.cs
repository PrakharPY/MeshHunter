using System.Buffers.Binary;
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

    public static bool TryRead(string path, out ObjMesh mesh)
    {
        try
        {
            mesh = Read(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or
                                   FormatException or OverflowException or ArgumentException or
                                   InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
        {
            mesh = new ObjMesh();
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 20 || file.Length > MaxFileSize)
            throw new InvalidDataException("GLB file is empty, truncated, or exceeds the 256 MiB read limit.");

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
            return ReadMesh(jsonDocument.RootElement, binaryChunk);
        }
        finally
        {
            jsonDocument?.Dispose();
        }
    }

    private static ObjMesh ReadMesh(JsonElement root, ReadOnlyMemory<byte> binary)
    {
        if (!root.TryGetProperty("asset", out var asset) ||
            !asset.TryGetProperty("version", out var version) ||
            version.GetString() != "2.0")
        {
            throw new InvalidDataException("Only glTF 2.0 binary meshes are supported.");
        }

        var buffers = root.GetProperty("buffers");
        if (buffers.GetArrayLength() != 1 || buffers[0].TryGetProperty("uri", out _))
            throw new InvalidDataException("Only a single embedded GLB binary buffer is supported.");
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

        foreach (var meshElement in root.GetProperty("meshes").EnumerateArray())
        {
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
                if (uvs is not null && mesh.TextureCoordinates.Count == 0)
                    mesh.TextureCoordinates.AddRange(Enumerable.Repeat<(double U, double V)?>(null, totalVertices));

                mesh.Vertices.AddRange(positions);
                if (mesh.TextureCoordinates.Count > 0)
                {
                    mesh.TextureCoordinates.AddRange(uvs is null
                        ? Enumerable.Repeat<(double U, double V)?>(null, positions.Count)
                        : uvs.Select(uv => ((double U, double V)?)uv));
                }

                foreach (var index in indices)
                    mesh.Triangles.Add(checked(index + totalVertices));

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

        mesh.EnsureDefaultGroupAndMaterial();
        return mesh;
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
