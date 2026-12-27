using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class StlMeshReader
{
    private const int MaxFileSize = 256 * 1024 * 1024;
    private const int MaxVertexCount = 4_000_000;

    public static bool TryRead(string path, out ObjMesh mesh)
    {
        try
        {
            mesh = Read(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or
                                   FormatException or OverflowException or ArgumentException)
        {
            mesh = new ObjMesh();
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < 15 || file.Length > MaxFileSize)
            throw new InvalidDataException("STL file size is outside the supported safety limits.");

        var data = File.ReadAllBytes(path);
        var mesh = new ObjMesh();
        if (TryReadBinary(data, mesh))
            return mesh;

        ReadAscii(data, mesh);
        mesh.EnsureDefaultGroupAndMaterial("STL");
        return mesh;
    }

    private static bool TryReadBinary(byte[] data, ObjMesh mesh)
    {
        if (data.Length < 84)
            return false;

        var triangleCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(80));
        if (triangleCount > MaxVertexCount / 3 ||
            84L + triangleCount * 50L != data.Length)
        {
            return false;
        }

        var firstIndex = mesh.Triangles.Count;
        var offset = 84;
        for (var triangle = 0; triangle < triangleCount; triangle++)
        {
            offset += 12;
            for (var corner = 0; corner < 3; corner++)
            {
                var vertex = (
                    ReadFloat(data.AsSpan(offset)),
                    ReadFloat(data.AsSpan(offset + 4)),
                    ReadFloat(data.AsSpan(offset + 8)));
                offset += 12;
                mesh.Triangles.Add(mesh.Vertices.Count);
                mesh.Vertices.Add(vertex);
            }
            offset += 2;
        }

        if (triangleCount == 0)
            throw new InvalidDataException("STL contains no triangles.");

        mesh.Groups.Add(new MeshGroup(
            "STL",
            "STL",
            MeshMaterial.DefaultName,
            firstIndex,
            mesh.Triangles.Count - firstIndex));
        mesh.EnsureDefaultGroupAndMaterial("STL");
        return true;
    }

    private static void ReadAscii(byte[] data, ObjMesh mesh)
    {
        using var stream = new MemoryStream(data, writable: false);
        using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false);
        var solidName = "STL";
        string? groupName = null;
        var firstIndex = 0;
        var facetVertices = new List<(double X, double Y, double Z)>(3);
        var sawSolid = false;
        var solidOpen = false;
        var insideFacet = false;
        var insideLoop = false;

        while (reader.ReadLine() is { } rawLine)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            switch (parts[0])
            {
                case "solid":
                    if (solidOpen || insideFacet)
                        throw new InvalidDataException("STL solid declaration appears before the previous solid ended.");
                    solidName = parts.Length > 1 ? string.Join(' ', parts.Skip(1)) : "STL";
                    groupName = null;
                    sawSolid = true;
                    solidOpen = true;
                    break;
                case "facet":
                    if (!solidOpen || insideFacet || parts.Length != 5 || parts[1] != "normal")
                        throw new InvalidDataException("STL facet declaration is malformed.");
                    insideFacet = true;
                    break;
                case "outer":
                    if (!insideFacet || insideLoop || parts.Length != 2 || parts[1] != "loop")
                        throw new InvalidDataException("STL outer loop declaration is malformed.");
                    insideLoop = true;
                    break;
                case "vertex":
                    if (!insideLoop || parts.Length != 4 || facetVertices.Count == 3)
                        throw new InvalidDataException("STL facet must contain exactly three vertices.");
                    facetVertices.Add((
                        ParseFinite(parts[1]),
                        ParseFinite(parts[2]),
                        ParseFinite(parts[3])));
                    break;
                case "endfacet":
                    if (!insideFacet || insideLoop || facetVertices.Count != 3)
                        throw new InvalidDataException("STL facet does not contain three vertices.");
                    if (mesh.Vertices.Count > MaxVertexCount - 3)
                        throw new InvalidDataException("STL vertex count exceeds the supported safety limit.");
                    if (!string.Equals(groupName, solidName, StringComparison.Ordinal))
                    {
                        AddGroup(mesh, groupName, firstIndex);
                        groupName = solidName;
                        firstIndex = mesh.Triangles.Count;
                    }
                    foreach (var vertex in facetVertices)
                    {
                        mesh.Triangles.Add(mesh.Vertices.Count);
                        mesh.Vertices.Add(vertex);
                    }
                    facetVertices.Clear();
                    insideFacet = false;
                    break;
                case "endloop":
                    if (!insideLoop || facetVertices.Count != 3)
                        throw new InvalidDataException("STL facet loop does not contain three vertices.");
                    insideLoop = false;
                    break;
                case "endsolid":
                    if (!solidOpen || insideFacet || insideLoop || facetVertices.Count != 0)
                        throw new InvalidDataException("STL solid ended before all facets were complete.");
                    AddGroup(mesh, groupName, firstIndex);
                    groupName = null;
                    solidOpen = false;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported STL text record '{parts[0]}'.");
            }
        }

        AddGroup(mesh, groupName, firstIndex);
        if (!sawSolid || solidOpen || insideFacet || insideLoop || facetVertices.Count != 0 || mesh.Triangles.Count == 0)
            throw new InvalidDataException("STL is not a complete ASCII triangle mesh.");

        mesh.EnsureDefaultGroupAndMaterial("STL");
    }

    private static void AddGroup(ObjMesh mesh, string? name, int firstIndex)
    {
        var count = mesh.Triangles.Count - firstIndex;
        if (name is null || count == 0)
            return;

        mesh.Groups.Add(new MeshGroup(
            name,
            name,
            MeshMaterial.DefaultName,
            firstIndex,
            count));
    }

    private static double ParseFinite(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ||
            !double.IsFinite(result))
        {
            throw new InvalidDataException("STL contains an invalid vertex coordinate.");
        }
        return result;
    }

    private static float ReadFloat(ReadOnlySpan<byte> data)
    {
        var value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data));
        if (!float.IsFinite(value))
            throw new InvalidDataException("STL contains a non-finite vertex coordinate.");
        return value;
    }
}
