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
        var faces = new List<FaceRecord>();
        var materialLibraries = new List<string>();
        var objectName = "Mesh";
        var groupName = objectName;
        var explicitGroup = false;
        var materialName = MeshMaterial.DefaultName;

        foreach (var rawLine in File.ReadLines(path))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
                continue;

            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;

            switch (parts[0])
            {
                case "v" when parts.Length >= 4:
                    positions.Add((Parse(parts[1]), Parse(parts[2]), Parse(parts[3])));
                    break;
                case "vt" when parts.Length >= 3:
                    textureCoordinates.Add((Parse(parts[1]), Parse(parts[2])));
                    break;
                case "o":
                    objectName = JoinName(parts, 1, "Mesh");
                    if (!explicitGroup)
                        groupName = objectName;
                    break;
                case "g":
                    groupName = JoinName(parts, 1, objectName);
                    explicitGroup = true;
                    break;
                case "usemtl":
                    materialName = JoinName(parts, 1, MeshMaterial.DefaultName);
                    break;
                case "mtllib":
                    materialLibraries.AddRange(parts.Skip(1));
                    break;
                case "f":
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
                        faces.Add(new(objectName, groupName, materialName, corners));
                    break;
            }
        }

        var mesh = new ObjMesh();
        LoadMaterials(mesh, path, materialLibraries);
        var remappedVertices = new Dictionary<(int Vertex, int Texture), int>();
        var referencedPositions = new HashSet<int>();
        var hasFaceTextureCoordinates = faces.Any(face => face.Corners.Any(corner => corner.Texture is not null));
        foreach (var faceGroup in faces.GroupBy(face => (face.ObjectName, face.GroupName, face.MaterialName)))
        {
            var firstIndex = mesh.Triangles.Count;
            foreach (var face in faceGroup)
            {
                var faceIndices = new int[face.Corners.Count];
                for (var cornerIndex = 0; cornerIndex < face.Corners.Count; cornerIndex++)
                {
                    var (vertex, texture) = face.Corners[cornerIndex];
                    referencedPositions.Add(vertex);
                    var key = (vertex, texture ?? -1);
                    if (!remappedVertices.TryGetValue(key, out var mapped))
                    {
                        mapped = mesh.Vertices.Count;
                        remappedVertices.Add(key, mapped);
                        mesh.Vertices.Add(positions[vertex]);
                        if (hasFaceTextureCoordinates)
                        {
                            mesh.TextureCoordinates.Add(
                                texture is { } textureIndex ? textureCoordinates[textureIndex] : null);
                        }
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

            var indexCount = mesh.Triangles.Count - firstIndex;
            if (indexCount > 0)
            {
                mesh.Groups.Add(new MeshGroup(
                    faceGroup.Key.ObjectName,
                    faceGroup.Key.GroupName,
                    faceGroup.Key.MaterialName,
                    firstIndex,
                    indexCount));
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
            mesh.Vertices.AddRange(positions);
        if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
            throw new InvalidOperationException($"OBJ file '{path}' does not contain any usable triangle data.");

        mesh.EnsureDefaultGroupAndMaterial();
        return mesh;
    }

    private static void LoadMaterials(ObjMesh mesh, string objPath, IReadOnlyList<string> libraries)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(objPath))!;
        var materials = new Dictionary<string, MeshMaterial>(StringComparer.Ordinal);
        foreach (var library in libraries)
        {
            var libraryPath = Path.Combine(directory, library.Trim('"'));
            if (!File.Exists(libraryPath))
                continue;

            MeshMaterial? current = null;
            foreach (var rawLine in File.ReadLines(libraryPath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;
                if (parts[0] == "newmtl")
                {
                    if (current is not null)
                        materials[current.Name] = current;
                    current = new MeshMaterial(JoinName(parts, 1, MeshMaterial.DefaultName));
                    continue;
                }

                if (current is null)
                    continue;

                switch (parts[0])
                {
                    case "Kd" when parts.Length >= 4:
                        current = current with
                        {
                            BaseColorFactor = (
                                ClampColor(Parse(parts[1])),
                                ClampColor(Parse(parts[2])),
                                ClampColor(Parse(parts[3])),
                                current.BaseColorFactor.A)
                        };
                        break;
                    case "d" when parts.Length >= 2:
                        current = current with
                        {
                            BaseColorFactor = (
                                current.BaseColorFactor.R,
                                current.BaseColorFactor.G,
                                current.BaseColorFactor.B,
                                ClampColor(Parse(parts[1])))
                        };
                        break;
                    case "Tr" when parts.Length >= 2:
                        current = current with
                        {
                            BaseColorFactor = (
                                current.BaseColorFactor.R,
                                current.BaseColorFactor.G,
                                current.BaseColorFactor.B,
                                1 - ClampColor(Parse(parts[1])))
                        };
                        break;
                    case "Ns" when parts.Length >= 2:
                        var shininess = Math.Max(Parse(parts[1]), 0);
                        current = current with { RoughnessFactor = Math.Sqrt(2 / (shininess + 2)) };
                        break;
                    case "map_Kd":
                        var texture = line["map_Kd".Length..].Trim().Trim('"');
                        if (texture.Length > 0)
                            current = current with { BaseColorTexture = texture };
                        break;
                }
            }

            if (current is not null)
                materials[current.Name] = current;
        }

        mesh.Materials.AddRange(materials.Values);
    }

    private static string JoinName(string[] parts, int start, string fallback) =>
        start < parts.Length ? string.Join(' ', parts.Skip(start)) : fallback;

    private static double ClampColor(double value) => Math.Clamp(value, 0, 1);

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

    private sealed record FaceRecord(
        string ObjectName,
        string GroupName,
        string MaterialName,
        IReadOnlyList<(int Vertex, int? Texture)> Corners);
}
