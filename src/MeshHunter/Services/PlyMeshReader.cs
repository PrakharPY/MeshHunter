using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class PlyMeshReader
{
    private const int MaxFileSize = 256 * 1024 * 1024;
    private const int MaxHeaderSize = 64 * 1024;
    private const int MaxVertexCount = 4_000_000;
    private const int MaxElementCount = 4_000_000;
    private const int MaxFaceVertexCount = 1_000_000;
    private const int MaxTotalFaceVertexCount = 12_000_000;
    private const int MaxTriangleCount = 4_000_000;

    private sealed record Property(string Name, string ValueType, string? CountType, string? ItemType)
    {
        public bool IsList => CountType is not null;
    }

    private sealed record Element(string Name, int Count, List<Property> Properties);
    private sealed record Face(int MaterialIndex, int[] VertexIndices);

    public static bool TryRead(string path, out ObjMesh mesh)
    {
        try
        {
            mesh = Read(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or
                                   FormatException or OverflowException or ArgumentException)
        {
            mesh = new ObjMesh();
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 12 || file.Length > MaxFileSize)
            throw new InvalidDataException("PLY file size is outside the supported safety limits.");

        var data = File.ReadAllBytes(path);
        var (elements, offset, ascii, bigEndian) = ReadHeader(data);
        var reader = new DataReader(data, offset, ascii, bigEndian);
        var vertices = new List<(double X, double Y, double Z)>();
        var textureCoordinates = new List<(double U, double V)>();
        var faces = new List<Face>();
        var hasTextureCoordinates = false;
        var vertexElementFound = false;
        var faceElementFound = false;
        var hasFaceMaterials = false;
        var totalFaceVertexCount = 0;

        foreach (var element in elements)
        {
            if (element.Name == "vertex")
            {
                if (vertexElementFound || element.Count == 0 || element.Count > MaxVertexCount)
                    throw new InvalidDataException("PLY vertex element is duplicated, empty, or too large.");
                vertexElementFound = true;

                var x = FindScalar(element, "x");
                var y = FindScalar(element, "y");
                var z = FindScalar(element, "z");
                var uv = FindUvProperties(element);
                hasTextureCoordinates = uv is not null;
                foreach (var _ in Enumerable.Range(0, element.Count))
                {
                    var values = new Dictionary<string, double>(StringComparer.Ordinal);
                    foreach (var property in element.Properties)
                    {
                        if (property.IsList)
                        {
                            reader.SkipList(property);
                            continue;
                        }
                        var value = reader.ReadScalar(property.ValueType);
                        if (property.Name is "x" or "y" or "z" ||
                            uv is { } uvProperties &&
                            (property.Name == uvProperties.U || property.Name == uvProperties.V))
                        {
                            values.Add(property.Name, value);
                        }
                    }

                    vertices.Add((values[x.Name], values[y.Name], values[z.Name]));
                    if (uv is { } uvNames)
                        textureCoordinates.Add((values[uvNames.U], values[uvNames.V]));
                }
            }
            else if (element.Name == "face")
            {
                if (faceElementFound || element.Count == 0 || element.Count > MaxElementCount)
                    throw new InvalidDataException("PLY face element is duplicated, empty, or too large.");
                faceElementFound = true;
                var indicesProperty = element.Properties.SingleOrDefault(property =>
                    property.IsList && property.Name is "vertex_indices" or "vertex_index")
                    ?? throw new InvalidDataException("PLY face element has no vertex index list.");
                var materialProperty = element.Properties.SingleOrDefault(property =>
                    !property.IsList && property.Name == "material_index");
                hasFaceMaterials = materialProperty is not null;

                foreach (var _ in Enumerable.Range(0, element.Count))
                {
                    var indices = Array.Empty<int>();
                    var materialIndex = -1;
                    foreach (var property in element.Properties)
                    {
                        if (property.IsList)
                        {
                            if (ReferenceEquals(property, indicesProperty))
                            {
                                var remaining = MaxTotalFaceVertexCount - totalFaceVertexCount;
                                indices = reader.ReadList(property, Math.Min(MaxFaceVertexCount, remaining));
                                totalFaceVertexCount = checked(totalFaceVertexCount + indices.Length);
                            }
                            else
                            {
                                reader.SkipList(property);
                            }
                        }
                        else
                        {
                            var value = reader.ReadScalar(property.ValueType);
                            if (ReferenceEquals(property, materialProperty))
                            {
                                if (value < 0 || value > int.MaxValue || value != Math.Truncate(value))
                                    throw new InvalidDataException("PLY face material index is invalid.");
                                materialIndex = checked((int)value);
                            }
                        }
                    }
                    if (indices.Length < 3 || materialIndex < -1)
                        throw new InvalidDataException("PLY face has too few vertices or an invalid material index.");
                    faces.Add(new Face(materialIndex, indices));
                }
            }
            else
            {
                for (var row = 0; row < element.Count; row++)
                    foreach (var property in element.Properties)
                    {
                        if (property.IsList)
                            reader.SkipList(property);
                        else
                            reader.ReadScalar(property.ValueType);
                    }
            }
        }

        if (!vertexElementFound || !faceElementFound || vertices.Count == 0 || faces.Count == 0)
            throw new InvalidDataException("PLY contains no supported vertex and face elements.");

        var mesh = new ObjMesh();
        mesh.Vertices.AddRange(vertices);
        if (hasTextureCoordinates)
            mesh.TextureCoordinates.AddRange(textureCoordinates.Select(uv => ((double U, double V)?)uv));

        var currentMaterialIndex = int.MinValue;
        var groupFirstIndex = 0;
        foreach (var face in faces)
        {
            if (face.VertexIndices.Any(index => index < 0 || index >= vertices.Count))
                throw new InvalidDataException("PLY face references a vertex outside the vertex element.");
            var triangleCount = face.VertexIndices.Length - 2;
            if ((long)mesh.Triangles.Count / 3 + triangleCount > MaxTriangleCount)
                throw new InvalidDataException("PLY triangle count exceeds the supported safety limit.");
            if (hasFaceMaterials && face.MaterialIndex != currentMaterialIndex)
            {
                AddGroup(mesh, currentMaterialIndex, groupFirstIndex);
                currentMaterialIndex = face.MaterialIndex;
                groupFirstIndex = mesh.Triangles.Count;
            }

            for (var index = 1; index + 1 < face.VertexIndices.Length; index++)
            {
                mesh.Triangles.Add(face.VertexIndices[0]);
                mesh.Triangles.Add(face.VertexIndices[index]);
                mesh.Triangles.Add(face.VertexIndices[index + 1]);
            }
        }
        AddGroup(mesh, currentMaterialIndex, groupFirstIndex);

        if (!hasFaceMaterials)
            mesh.Groups.Add(new MeshGroup("PLY", "PLY", MeshMaterial.DefaultName, 0, mesh.Triangles.Count));
        mesh.EnsureDefaultGroupAndMaterial("PLY");
        return mesh;
    }

    private static (List<Element> Elements, int Offset, bool Ascii, bool BigEndian) ReadHeader(byte[] data)
    {
        var offset = 0;
        string? format = null;
        var elements = new List<Element>();
        Element? currentElement = null;
        var lineNumber = 0;
        while (offset < data.Length && offset <= MaxHeaderSize)
        {
            var end = Array.IndexOf(data, (byte)'\n', offset);
            if (end < 0 || end + 1 > MaxHeaderSize)
                throw new InvalidDataException("PLY header is truncated.");
            var line = Encoding.ASCII.GetString(data, offset, end - offset).TrimEnd('\r');
            offset = end + 1;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            if (lineNumber++ == 0 && (parts.Length != 1 || parts[0] != "ply"))
                throw new InvalidDataException("PLY magic header is missing.");

            switch (parts[0])
            {
                case "ply":
                    if (lineNumber != 1)
                        throw new InvalidDataException("PLY magic header is not in the first line.");
                    break;
                case "format":
                    if (parts.Length != 3 || parts[2] != "1.0" || format is not null || elements.Count != 0)
                        throw new InvalidDataException("PLY format declaration is unsupported or malformed.");
                    format = parts[1];
                    break;
                case "element":
                    if (parts.Length != 3 ||
                        !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                        count < 0 || count > MaxElementCount)
                        throw new InvalidDataException("PLY element declaration is malformed or too large.");
                    currentElement = new Element(parts[1], count, []);
                    elements.Add(currentElement);
                    break;
                case "property":
                    if (currentElement is null)
                        throw new InvalidDataException("PLY property appears before an element declaration.");
                    if (parts.Length == 3)
                    {
                        ValidateType(parts[1]);
                        EnsureUniqueProperty(currentElement, parts[2]);
                        currentElement.Properties.Add(new Property(parts[2], parts[1], null, null));
                    }
                    else if (parts.Length == 5 && parts[1] == "list")
                    {
                        ValidateType(parts[2]);
                        ValidateType(parts[3]);
                        EnsureUniqueProperty(currentElement, parts[4]);
                        currentElement.Properties.Add(new Property(parts[4], string.Empty, parts[2], parts[3]));
                    }
                    else
                    {
                        throw new InvalidDataException("PLY property declaration is malformed.");
                    }
                    break;
                case "end_header":
                    if (parts.Length != 1 || format is null || elements.Count == 0)
                        throw new InvalidDataException("PLY header is incomplete.");
                    return format switch
                    {
                        "ascii" => (elements, offset, true, false),
                        "binary_little_endian" => (elements, offset, false, false),
                        "binary_big_endian" => (elements, offset, false, true),
                        _ => throw new InvalidDataException("PLY encoding is unsupported.")
                    };
                case "comment":
                case "obj_info":
                    break;
                default:
                    throw new InvalidDataException($"Unsupported PLY header record '{parts[0]}'.");
            }
        }

        throw new InvalidDataException("PLY header is missing end_header or exceeds 64 KiB.");
    }

    private static Property FindScalar(Element element, string name) =>
        element.Properties.SingleOrDefault(property => !property.IsList && property.Name == name)
        ?? throw new InvalidDataException($"PLY vertex element has no scalar '{name}' property.");

    private static void EnsureUniqueProperty(Element element, string name)
    {
        if (element.Properties.Any(property => property.Name == name))
            throw new InvalidDataException($"PLY element '{element.Name}' has duplicate property '{name}'.");
    }

    private static (string U, string V)? FindUvProperties(Element element)
    {
        foreach (var pair in new[] { ("u", "v"), ("s", "t"), ("texture_u", "texture_v") })
        {
            if (element.Properties.Any(property => !property.IsList && property.Name == pair.Item1) &&
                element.Properties.Any(property => !property.IsList && property.Name == pair.Item2))
                return pair;
        }
        return null;
    }

    private static void AddGroup(ObjMesh mesh, int materialIndex, int firstIndex)
    {
        var indexCount = mesh.Triangles.Count - firstIndex;
        if (indexCount == 0)
            return;
        var name = materialIndex < 0 ? MeshMaterial.DefaultName : $"Material_{materialIndex}";
        mesh.Groups.Add(new MeshGroup(
            "PLY",
            name,
            name,
            firstIndex,
            indexCount));
    }

    private static void ValidateType(string type)
    {
        if (type is not ("char" or "int8" or "uchar" or "uint8" or
            "short" or "int16" or "ushort" or "uint16" or
            "int" or "int32" or "uint" or "uint32" or "float" or "float32" or
            "double" or "float64"))
        {
            throw new InvalidDataException($"PLY scalar type '{type}' is unsupported.");
        }
    }

    private sealed class DataReader(byte[] data, int offset, bool ascii, bool bigEndian)
    {
        private int _offset = offset;

        public double ReadScalar(string type)
        {
            if (ascii)
            {
                var token = ReadToken();
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    !IsValidAsciiValue(type, value))
                    throw new InvalidDataException("PLY contains an invalid numeric value.");
                return value;
            }

            return type switch
            {
                "char" or "int8" => unchecked((sbyte)ReadByte()),
                "uchar" or "uint8" => ReadByte(),
                "short" or "int16" => ReadInt16(),
                "ushort" or "uint16" => ReadUInt16(),
                "int" or "int32" => ReadInt32(),
                "uint" or "uint32" => ReadUInt32(),
                "float" or "float32" => ReadSingle(),
                "double" or "float64" => ReadDouble(),
                _ => throw new InvalidDataException($"PLY scalar type '{type}' is unsupported.")
            };
        }

        public int[] ReadList(Property property, int maxCount)
        {
            var countValue = ReadScalar(property.CountType!);
            if (countValue < 0 || countValue > maxCount || countValue != Math.Truncate(countValue))
                throw new InvalidDataException("PLY list length is outside the supported range.");
            var count = checked((int)countValue);
            var values = new int[count];
            for (var index = 0; index < count; index++)
            {
                var value = ReadScalar(property.ItemType!);
                if (value < 0 || value > int.MaxValue || value != Math.Truncate(value))
                    throw new InvalidDataException("PLY list contains an invalid integer value.");
                values[index] = checked((int)value);
            }
            return values;
        }

        public void SkipList(Property property)
        {
            var countValue = ReadScalar(property.CountType!);
            if (countValue < 0 || countValue > MaxFaceVertexCount || countValue != Math.Truncate(countValue))
                throw new InvalidDataException("PLY list length is outside the supported range.");
            for (var index = 0; index < (int)countValue; index++)
                ReadScalar(property.ItemType!);
        }

        private string ReadToken()
        {
            while (_offset < data.Length && char.IsWhiteSpace((char)data[_offset]))
                _offset++;
            var start = _offset;
            while (_offset < data.Length && !char.IsWhiteSpace((char)data[_offset]))
                _offset++;
            if (start == _offset)
                throw new InvalidDataException("PLY ASCII data is truncated.");
            return Encoding.ASCII.GetString(data, start, _offset - start);
        }

        private static bool IsValidAsciiValue(string type, double value)
        {
            if (!double.IsFinite(value))
                return false;
            return type switch
            {
                "char" or "int8" => IsIntegerInRange(value, sbyte.MinValue, sbyte.MaxValue),
                "uchar" or "uint8" => IsIntegerInRange(value, byte.MinValue, byte.MaxValue),
                "short" or "int16" => IsIntegerInRange(value, short.MinValue, short.MaxValue),
                "ushort" or "uint16" => IsIntegerInRange(value, ushort.MinValue, ushort.MaxValue),
                "int" or "int32" => IsIntegerInRange(value, int.MinValue, int.MaxValue),
                "uint" or "uint32" => IsIntegerInRange(value, uint.MinValue, uint.MaxValue),
                "float" or "float32" => float.IsFinite((float)value),
                "double" or "float64" => true,
                _ => false
            };
        }

        private static bool IsIntegerInRange(double value, double minimum, double maximum) =>
            value >= minimum && value <= maximum && value == Math.Truncate(value);

        private byte ReadByte()
        {
            EnsureAvailable(1);
            return data[_offset++];
        }

        private short ReadInt16() => unchecked((short)ReadUInt16());

        private ushort ReadUInt16()
        {
            EnsureAvailable(2);
            var value = bigEndian
                ? BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(_offset))
                : BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(_offset));
            _offset += 2;
            return value;
        }

        private int ReadInt32() => unchecked((int)ReadUInt32());

        private uint ReadUInt32()
        {
            EnsureAvailable(4);
            var value = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(_offset))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(_offset));
            _offset += 4;
            return value;
        }

        private float ReadSingle()
        {
            var value = BitConverter.Int32BitsToSingle(ReadInt32());
            if (!float.IsFinite(value))
                throw new InvalidDataException("PLY contains a non-finite numeric value.");
            return value;
        }

        private double ReadDouble()
        {
            EnsureAvailable(8);
            var bits = bigEndian
                ? BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(_offset))
                : BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(_offset));
            _offset += 8;
            var value = BitConverter.Int64BitsToDouble(bits);
            if (!double.IsFinite(value))
                throw new InvalidDataException("PLY contains a non-finite numeric value.");
            return value;
        }

        private void EnsureAvailable(int length)
        {
            if (length > data.Length - _offset)
                throw new InvalidDataException("PLY binary data is truncated.");
        }
    }
}
