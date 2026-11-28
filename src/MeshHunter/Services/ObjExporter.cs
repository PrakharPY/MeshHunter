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

        using var writer = new StreamWriter(destinationPath, false, new UTF8Encoding(false));
        writer.WriteLine("# Exported by MeshHunter");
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
        for (var i = 0; i + 2 < mesh.Triangles.Count; i += 3)
        {
            writer.Write("f");
            for (var corner = 0; corner < 3; corner++)
            {
                var vertex = mesh.Triangles[i + corner];
                if (vertex < 0 || vertex >= mesh.Vertices.Count)
                    throw new InvalidDataException("Mesh contains an invalid triangle index.");
                var texture = textureIndices[vertex];
                writer.Write(texture is { } textureIndex ? $" {vertex + 1}/{textureIndex}" : $" {vertex + 1}");
            }
            writer.WriteLine();
        }
    }
}
