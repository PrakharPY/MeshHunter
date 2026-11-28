using System.Globalization;
using System.Text;
using MeshHunter.Models;

namespace MeshHunter.Services;

public sealed class ObjExporter : IModelExporter
{
    public string Format => "Wavefront OBJ";
    public string FileExtension => ".obj";

    public void Export(ObjMesh mesh, string destinationPath)
    {
        if (mesh.TextureCoordinates.Count != 0 && mesh.TextureCoordinates.Count != mesh.Vertices.Count)
            throw new InvalidDataException("Mesh texture coordinates must be empty or match the vertex count.");

        var groups = mesh.GetEffectiveGroups();
        ValidateGroups(mesh, groups);
        var materials = groups
            .Select(group => mesh.GetMaterial(group.MaterialName))
            .DistinctBy(material => material.Name, StringComparer.Ordinal)
            .ToArray();
        var materialPath = Path.ChangeExtension(destinationPath, ".mtl");
        var materialFileName = Path.GetFileName(materialPath);

        using (var writer = new StreamWriter(destinationPath, false, new UTF8Encoding(false)))
        {
            writer.WriteLine("# Exported by MeshHunter");
            writer.WriteLine($"mtllib {materialFileName}");
            foreach (var (x, y, z) in mesh.Vertices)
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"v {x:R} {y:R} {z:R}"));

            var textureIndices = new int?[mesh.Vertices.Count];
            var nextTextureIndex = 0;
            for (var i = 0; i < mesh.TextureCoordinates.Count; i++)
            {
                if (mesh.TextureCoordinates[i] is not { } uv)
                    continue;
                if (!double.IsFinite(uv.U) || !double.IsFinite(uv.V))
                    throw new InvalidDataException("Mesh contains a non-finite texture coordinate.");
                textureIndices[i] = ++nextTextureIndex;
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"vt {uv.U:R} {uv.V:R}"));
            }

            string? currentObject = null;
            foreach (var group in groups)
            {
                if (!string.Equals(currentObject, group.ObjectName, StringComparison.Ordinal))
                {
                    currentObject = group.ObjectName;
                    writer.WriteLine($"o {FormatName(group.ObjectName)}");
                }
                writer.WriteLine($"g {FormatName(group.Name)}");
                writer.WriteLine($"usemtl {FormatName(group.MaterialName)}");

                var end = group.FirstIndex + group.IndexCount;
                for (var i = group.FirstIndex; i < end; i += 3)
                {
                    writer.Write("f");
                    for (var corner = 0; corner < 3; corner++)
                    {
                        var vertex = mesh.Triangles[i + corner];
                        if (vertex < 0 || vertex >= mesh.Vertices.Count)
                            throw new InvalidDataException("Mesh contains an invalid triangle index.");
                        var texture = textureIndices[vertex];
                        writer.Write(texture is { } textureIndex
                            ? $" {vertex + 1}/{textureIndex}"
                            : $" {vertex + 1}");
                    }
                    writer.WriteLine();
                }
            }
        }

        WriteMaterials(materials, materialPath);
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

    private static void WriteMaterials(IReadOnlyList<MeshMaterial> materials, string materialPath)
    {
        using var writer = new StreamWriter(materialPath, false, new UTF8Encoding(false));
        foreach (var material in materials)
        {
            ValidateMaterial(material);
            writer.WriteLine($"newmtl {FormatName(material.Name)}");
            writer.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"Kd {material.BaseColorFactor.R:R} {material.BaseColorFactor.G:R} {material.BaseColorFactor.B:R}"));
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"d {material.BaseColorFactor.A:R}"));
            var roughness = Math.Clamp(material.RoughnessFactor, 0.001, 1);
            var shininess = Math.Min(1000, 2 / (roughness * roughness) - 2);
            writer.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Ns {shininess:R}"));
            if (!string.IsNullOrWhiteSpace(material.BaseColorTexture))
                writer.WriteLine($"map_Kd {material.BaseColorTexture.Replace('\\', '/')}");
            writer.WriteLine();
        }
    }

    private static void ValidateMaterial(MeshMaterial material)
    {
        var color = material.BaseColorFactor;
        if (!double.IsFinite(color.R) || !double.IsFinite(color.G) ||
            !double.IsFinite(color.B) || !double.IsFinite(color.A) ||
            !double.IsFinite(material.MetallicFactor) || !double.IsFinite(material.RoughnessFactor))
        {
            throw new InvalidDataException($"Material '{material.Name}' contains non-finite properties.");
        }
    }

    private static string FormatName(string name) =>
        string.IsNullOrWhiteSpace(name) ? MeshMaterial.DefaultName : name.Replace('\r', '_').Replace('\n', '_');
}
