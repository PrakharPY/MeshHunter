namespace MeshHunter.Models;

public sealed class ObjMesh
{
    public List<(double X, double Y, double Z)> Vertices { get; } = new();
    public List<(double U, double V)?> TextureCoordinates { get; } = new();
    public List<int> Triangles { get; } = new();
    public List<MeshGroup> Groups { get; } = new();
    public List<MeshMaterial> Materials { get; } = new();

    public IReadOnlyList<MeshGroup> GetEffectiveGroups() =>
        Groups.Count > 0
            ? Groups
            : Triangles.Count > 0
                ? [new("Mesh", "Mesh", MeshMaterial.DefaultName, 0, Triangles.Count)]
                : [];

    public MeshMaterial GetMaterial(string name) =>
        Materials.FirstOrDefault(material => string.Equals(material.Name, name, StringComparison.Ordinal))
        ?? new MeshMaterial(name);

    public void EnsureDefaultGroupAndMaterial(string objectName = "Mesh")
    {
        if (Groups.Count == 0 && Triangles.Count > 0)
        {
            Groups.Add(new MeshGroup(
                objectName,
                objectName,
                MeshMaterial.DefaultName,
                0,
                Triangles.Count));
        }

        foreach (var group in Groups)
        {
            if (!Materials.Any(material =>
                    string.Equals(material.Name, group.MaterialName, StringComparison.Ordinal)))
            {
                Materials.Add(new MeshMaterial(group.MaterialName));
            }
        }
    }

    public void Append(ObjMesh source, string? objectName = null)
    {
        var vertexOffset = Vertices.Count;
        var triangleOffset = Triangles.Count;
        var sourceGroups = source.GetEffectiveGroups();
        var expectedIndex = 0;
        foreach (var group in sourceGroups.OrderBy(group => group.FirstIndex))
        {
            if (group.FirstIndex != expectedIndex || group.IndexCount <= 0 ||
                group.IndexCount % 3 != 0 ||
                (long)group.FirstIndex + group.IndexCount > source.Triangles.Count)
            {
                throw new InvalidDataException("Mesh groups must cover contiguous triangle ranges.");
            }
            expectedIndex += group.IndexCount;
        }
        if (expectedIndex != source.Triangles.Count)
            throw new InvalidDataException("Mesh groups do not cover the mesh triangle data.");
        if (source.TextureCoordinates.Count != 0 &&
            source.TextureCoordinates.Count != source.Vertices.Count)
        {
            throw new InvalidDataException("Mesh texture coordinates must be empty or match the vertex count.");
        }

        var hasTextureCoordinates = TextureCoordinates.Count > 0 || source.TextureCoordinates.Count > 0;
        if (hasTextureCoordinates && TextureCoordinates.Count == 0 && vertexOffset > 0)
            TextureCoordinates.AddRange(Enumerable.Repeat<(double U, double V)?>(null, vertexOffset));

        Vertices.AddRange(source.Vertices);
        if (hasTextureCoordinates)
        {
            if (source.TextureCoordinates.Count == 0)
                TextureCoordinates.AddRange(Enumerable.Repeat<(double U, double V)?>(null, source.Vertices.Count));
            else
                TextureCoordinates.AddRange(source.TextureCoordinates);
        }

        var materialNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in sourceGroups)
        {
            if (group.FirstIndex < 0 ||
                group.IndexCount < 0 ||
                (long)group.FirstIndex + group.IndexCount > source.Triangles.Count)
            {
                throw new InvalidDataException("Mesh group index range is outside its triangle array.");
            }

            var sourceMaterial = source.GetMaterial(group.MaterialName);
            if (!materialNames.TryGetValue(sourceMaterial.Name, out var targetMaterialName))
            {
                var existing = Materials.FirstOrDefault(material =>
                    string.Equals(material.Name, sourceMaterial.Name, StringComparison.Ordinal));
                targetMaterialName = sourceMaterial.Name;
                if (existing is not null && !MaterialsEquivalent(existing, sourceMaterial))
                {
                    var suffix = 2;
                    do
                    {
                        targetMaterialName = $"{objectName ?? "Mesh"}_{sourceMaterial.Name}_{suffix++}";
                    }
                    while (Materials.Any(material =>
                               string.Equals(material.Name, targetMaterialName, StringComparison.Ordinal)));
                }
                if (!Materials.Any(material =>
                        string.Equals(material.Name, targetMaterialName, StringComparison.Ordinal)))
                {
                    Materials.Add(sourceMaterial with { Name = targetMaterialName });
                }
                materialNames.Add(sourceMaterial.Name, targetMaterialName);
            }

            var firstIndex = Triangles.Count;
            for (var index = group.FirstIndex; index < group.FirstIndex + group.IndexCount; index++)
                Triangles.Add(checked(source.Triangles[index] + vertexOffset));
            Groups.Add(group with
            {
                ObjectName = objectName ?? group.ObjectName,
                MaterialName = targetMaterialName,
                FirstIndex = firstIndex
            });
        }

        if (sourceGroups.Count == 0 && source.Triangles.Count > 0)
            throw new InvalidDataException("Mesh has triangles but no groups to append.");
        if (Triangles.Count == triangleOffset && source.Triangles.Count > 0)
            throw new InvalidDataException("Mesh groups do not reference any triangles.");
    }

    private static bool MaterialsEquivalent(MeshMaterial left, MeshMaterial right) =>
        left.BaseColorFactor == right.BaseColorFactor &&
        left.MetallicFactor == right.MetallicFactor &&
        left.RoughnessFactor == right.RoughnessFactor &&
        string.Equals(left.BaseColorTexture, right.BaseColorTexture, StringComparison.Ordinal);
}

public sealed record MeshGroup(
    string ObjectName,
    string Name,
    string MaterialName,
    int FirstIndex,
    int IndexCount);

public sealed record MeshMaterial(string Name)
{
    public const string DefaultName = "DefaultMaterial";

    public (double R, double G, double B, double A) BaseColorFactor { get; init; } = (1, 1, 1, 1);
    public double MetallicFactor { get; init; }
    public double RoughnessFactor { get; init; } = 1;
    public string? BaseColorTexture { get; init; }
}
