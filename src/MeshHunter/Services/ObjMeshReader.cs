using System.Globalization;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class ObjMeshReader
{
    public static bool TryRead(string path, out ObjMesh mesh)
    {
        try
        {
            mesh = Read(path);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or OverflowException)
        {
            mesh = new ObjMesh();
            return false;
        }
    }

    public static ObjMesh Read(string path)
    {
        var positions = new List<(double X, double Y, double Z)>();
        var textureCoordinates = new List<(double U, double V)>();
        var faces = new List<(int Vertex, int? Texture)[]>();

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            if (parts[0] == "v" && parts.Length >= 4)
            {
                positions.Add((Parse(parts[1]), Parse(parts[2]), Parse(parts[3])));
                continue;
            }

            if (parts[0] == "vt" && parts.Length >= 3)
            {
                textureCoordinates.Add((Parse(parts[1]), Parse(parts[2])));
                continue;
            }

            if (parts[0] == "f")
            {
                var corners = new List<(int Vertex, int? Texture)>();
                foreach (var token in parts.Skip(1))
                {
                    var fields = token.Split('/');
                    var vertex = ResolveIndex(fields[0], positions.Count, path, token);
                    int? texture = fields.Length > 1 && fields[1].Length > 0
                        ? ResolveIndex(fields[1], textureCoordinates.Count, path, token)
                        : null;
                    corners.Add((vertex, texture));
                }

                if (corners.Count >= 3)
                    faces.Add(corners.ToArray());
            }
        }

        var mesh = new ObjMesh();
        var remappedVertices = new Dictionary<(int Vertex, int Texture), int>();
        var referencedPositions = new HashSet<int>();
        var hasFaceTextureCoordinates = faces.Any(face => face.Any(corner => corner.Texture is not null));
        foreach (var face in faces)
        {
            var faceIndices = new int[face.Length];
            for (var cornerIndex = 0; cornerIndex < face.Length; cornerIndex++)
            {
                var (vertex, texture) = face[cornerIndex];
                referencedPositions.Add(vertex);
                var key = (vertex, texture ?? -1);
                if (!remappedVertices.TryGetValue(key, out var mapped))
                {
                    mapped = mesh.Vertices.Count;
                    remappedVertices.Add(key, mapped);
                    mesh.Vertices.Add(positions[vertex]);
                    if (hasFaceTextureCoordinates)
                        mesh.TextureCoordinates.Add(texture is { } textureIndex ? textureCoordinates[textureIndex] : null);
                }
                faceIndices[cornerIndex] = mapped;
            }

            for (var i = 1; i + 1 < faceIndices.Length; i++)
            {
                mesh.Triangles.Add(faceIndices[0]);
                mesh.Triangles.Add(faceIndices[i]);
                mesh.Triangles.Add(faceIndices[i + 1]);
            }
        }

        for (var vertex = 0; vertex < positions.Count; vertex++)
        {
            if (referencedPositions.Contains(vertex))
                continue;
            mesh.Vertices.Add(positions[vertex]);
            if (hasFaceTextureCoordinates)
                mesh.TextureCoordinates.Add(null);
        }

        if (mesh.Vertices.Count == 0)
        {
            mesh.Vertices.AddRange(positions);
        }

        if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
            throw new InvalidOperationException($"OBJ file '{path}' does not contain any usable triangle data.");

        return mesh;
    }

    private static int ResolveIndex(string value, int count, string path, string token)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) || index == 0)
            throw new InvalidOperationException($"Invalid face index in {Path.GetFileName(path)}: '{token}'.");

        var resolved = index > 0 ? index - 1 : count + index;
        if (resolved < 0 || resolved >= count)
            throw new InvalidOperationException($"Face index out of range in {Path.GetFileName(path)}: '{token}'.");
        return resolved;
    }

    private static double Parse(string value)
    {
        var parsed = double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!double.IsFinite(parsed))
            throw new FormatException("OBJ numeric values must be finite.");
        return parsed;
    }
}
