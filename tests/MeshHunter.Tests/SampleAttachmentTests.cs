using MeshHunter.Models;
using MeshHunter.Services;
using Xunit;
using Xunit.Abstractions;

namespace MeshHunter.Tests;

public sealed class SampleAttachmentTests
{
    private readonly ITestOutputHelper _output;

    public SampleAttachmentTests(ITestOutputHelper output) => _output = output;

    [SampleFact("MESHHUNTER_ASPHALT_BAR", "MESHHUNTER_ASPHALT_TEXTURES")]
    public void ExtractsValidatedAsphaltArchiveEntriesAndEmbeddedImages()
    {
        using var workspace = new TemporaryDirectory();
        var analyzer = new AssetAnalyzer();
        var barResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_ASPHALT_BAR")!],
            workspace.Path);
        var bar = Assert.Single(barResults, asset => asset.Format == "Asphalt 4 BAR");
        Assert.Contains("Extracted 764 of 804 entries", bar.Description);
        Assert.Contains("40 entries", bar.Description);
        var models = barResults.Where(asset => asset.Format == "Asphalt 4 binary OBJ").ToArray();
        Assert.Equal(72, models.Length);
        Assert.Equal(37_887, models.Sum(asset => MeshFormatReader.Read(asset.Path).Triangles.Count / 3));

        var textureResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_ASPHALT_TEXTURES")!],
            workspace.Path);
        Assert.Contains(textureResults, asset => asset.Format == "Embedded PNG/JPEG collection");
        Assert.Equal(160, textureResults.Count(asset => asset.Format == "PNG"));
        Assert.Equal(0, textureResults.Count(asset => asset.Format == "JPEG"));
    }

    [SampleFact("MESHHUNTER_RAGING_THUNDER_1")]
    public void ExtractsRagingThunderOneModelsAndPngTextures()
    {
        var results = Analyze(Environment.GetEnvironmentVariable("MESHHUNTER_RAGING_THUNDER_1")!);

        Assert.Contains(results, asset => asset.Format == "Raging Thunder 1 FUFS");
        Assert.Equal(406, results.Count(asset => asset.Kind == AssetKind.Mesh && asset.Format == "PIFF"));
        Assert.Equal(134, results.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));
    }

    [SampleFact("MESHHUNTER_RAGING_THUNDER_2")]
    public void ExtractsRagingThunderTwoDdsAndPngTextures()
    {
        using var workspace = new TemporaryDirectory();
        var archivePath = Environment.GetEnvironmentVariable("MESHHUNTER_RAGING_THUNDER_2")!;
        var extracted = Path.Combine(workspace.Path, "extracted-vfs");
        Assert.True(GameArchiveExtractor.TryExtractRagingThunderVfs(archivePath, extracted, out _));
        var pxcPath = Assert.Single(Directory.GetFiles(extracted, "*.pxc"));
        var extractedMesh = RagingThunderPxcMeshReader.Read(pxcPath);
        Assert.NotEmpty(extractedMesh.Triangles);

        var results = new AssetAnalyzer().Analyze([archivePath], workspace.Path);

        Assert.Contains(results, asset => asset.Format == "Raging Thunder 2 FUFS");
        Assert.Equal(235, results.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "DDS"));
        Assert.Equal(12, results.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));
        var models = results.Where(asset => asset.Format == "Raging Thunder 2 PXC").ToArray();
        Assert.Equal(13, models.Length);
        var screenshotAssets = results.Where(asset => asset.Name.StartsWith("a90bc78", StringComparison.OrdinalIgnoreCase)).ToArray();
        var compressedPayloads = results.Where(asset => asset.Format == "Raging Thunder 2 PLZP").ToArray();
        _output.WriteLine($"Extracted textures: {results.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "DDS")} DDS, {results.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG")} PNG.");
        _output.WriteLine($"PXC assets: {models.Length}");
        _output.WriteLine($"Screenshot-named assets: {string.Join(", ", screenshotAssets.Select(asset => $"{asset.Name} ({asset.Format})"))}");
        _output.WriteLine($"Standalone PLZP payloads: {compressedPayloads.Length}");
        foreach (var model in models)
        {
            var sceneModels = RagingThunderPxcMeshReader.ReadModels(model.Path);
            Assert.NotEmpty(sceneModels);
            _output.WriteLine($"{model.Name}: {sceneModels.Count} selectable scene mesh(es): {string.Join(", ", sceneModels.Select(sceneModel => sceneModel.Name))}");
            var mesh = MeshFormatReader.Read(model.Path);
            Assert.NotEmpty(mesh.Vertices);
            Assert.NotEmpty(mesh.Triangles);
            Assert.All(mesh.Triangles, index => Assert.InRange(index, 0, mesh.Vertices.Count - 1));
        }
    }

    [SampleFact("MESHHUNTER_FASTLANE_ICR", "MESHHUNTER_FASTLANE_GSR")]
    public void RecognizesFastlaneContainersWithoutClaimingExtraction()
    {
        foreach (var variable in new[] { "MESHHUNTER_FASTLANE_ICR", "MESHHUNTER_FASTLANE_GSR" })
        {
            var results = Analyze(Environment.GetEnvironmentVariable(variable)!);
            Assert.Contains(results, asset => asset.Kind == AssetKind.Other && asset.Format == "Fastlane KAPG");
            Assert.DoesNotContain(results, asset => asset.Kind is AssetKind.Mesh or AssetKind.Texture);
        }
    }

    [SampleFact("MESHHUNTER_RIDGE_RACER_DAT")]
    public void DoesNotClaimUnsupportedRidgeRacerDatPayload()
    {
        var results = Analyze(Environment.GetEnvironmentVariable("MESHHUNTER_RIDGE_RACER_DAT")!);

        Assert.DoesNotContain(results, asset => asset.Kind is AssetKind.Mesh or AssetKind.Texture or AssetKind.Archive);
    }

    [SampleFact("MESHHUNTER_ASPHALT_7_BDAE")]
    public void IdentifiesTheSuppliedAsphalt7BdaeVersionAsUnsupported()
    {
        using var workspace = new TemporaryDirectory();
        var results = new AssetAnalyzer().Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_ASPHALT_7_BDAE")!],
            workspace.Path);

        Assert.Contains(results, asset => asset.Kind == AssetKind.Archive && asset.Format == "Asphalt 7 BDAE package");
        var scene = Assert.Single(results, asset => asset.Kind == AssetKind.Other && asset.Format == "Asphalt 7 BDAE scene (BRES)");
        Assert.Contains("v851", scene.Description);
        Assert.DoesNotContain(results, asset => asset.Kind == AssetKind.Mesh);
    }

    [SampleFact("MESHHUNTER_NFS_NL_M3G", "MESHHUNTER_NFS_NL_WHEEL_M3G", "MESHHUNTER_NFS_NL_BIN", "MESHHUNTER_NFS_NL_SBA")]
    public void IdentifiesNfsNoLimitsModelCompanionAndTextureSamples()
    {
        using var workspace = new TemporaryDirectory();
        var analyzer = new AssetAnalyzer();
        var m3gPath = Environment.GetEnvironmentVariable("MESHHUNTER_NFS_NL_M3G")!;
        var wheelPath = Environment.GetEnvironmentVariable("MESHHUNTER_NFS_NL_WHEEL_M3G")!;
        _ = NfsNoLimitsM3gReader.Read(m3gPath);
        _ = NfsNoLimitsM3gReader.Read(wheelPath);
        var m3g = analyzer.Analyze([m3gPath], workspace.Path);
        var wheel = analyzer.Analyze([wheelPath], workspace.Path);
        var bin = analyzer.Analyze([Environment.GetEnvironmentVariable("MESHHUNTER_NFS_NL_BIN")!], workspace.Path);
        var sba = analyzer.Analyze([Environment.GetEnvironmentVariable("MESHHUNTER_NFS_NL_SBA")!], workspace.Path);

        var carModel = Assert.Single(m3g, asset => asset.Kind == AssetKind.Mesh && asset.Format == "NFS No Limits M3G");
        var wheelModel = Assert.Single(wheel, asset => asset.Kind == AssetKind.Mesh && asset.Format == "NFS No Limits M3G");
        foreach (var model in new[] { carModel, wheelModel })
        {
            var mesh = MeshFormatReader.Read(model.Path);
            Assert.NotEmpty(mesh.Vertices);
            Assert.NotEmpty(mesh.Triangles);
            Assert.Equal(mesh.Vertices.Count, mesh.TextureCoordinates.Count);
            Assert.Equal(ReferenceEquals(model, carModel) ? 242 : 13, mesh.Groups.Count);
            Assert.Equal(ReferenceEquals(model, carModel) ? 17 : 3, mesh.Materials.Count);
            Assert.True(mesh.Vertices.Count > 3);
            Assert.True(mesh.Triangles.Count > 3);
            Assert.All(mesh.TextureCoordinates, coordinate =>
            {
                Assert.NotNull(coordinate);
                Assert.True(double.IsFinite(coordinate.Value.U));
                Assert.True(double.IsFinite(coordinate.Value.V));
            });
            Assert.All(mesh.Triangles, index => Assert.InRange(index, 0, mesh.Vertices.Count - 1));
            Assert.All(mesh.Groups, group =>
            {
                Assert.False(string.IsNullOrWhiteSpace(group.ObjectName));
                Assert.False(string.IsNullOrWhiteSpace(group.Name));
                Assert.Contains(mesh.Materials, material => material.Name == group.MaterialName);
            });
            Assert.Contains(mesh.Materials, material => material.Name != MeshMaterial.DefaultName);
            Assert.Contains(mesh.Materials, material => !string.IsNullOrWhiteSpace(material.BaseColorTexture));
            _output.WriteLine($"{model.Name}: {mesh.Vertices.Count} vertices, {mesh.Triangles.Count / 3} triangles, {mesh.Groups.Count} groups, {mesh.Materials.Count} materials, UV {mesh.TextureCoordinates.Count}.");
        }
        var badgingMaterial = Assert.Single(
            MeshFormatReader.Read(carModel.Path).Materials,
            material => material.Name == "badging_opaque");
        Assert.Equal(
            "../../../textures/cars/cop_ford_explorer/texture_cop_ford_explorer_badging_alpha.m3g",
            badgingMaterial.BaseColorTexture);
        Assert.Contains(bin, asset => asset.Kind == AssetKind.Other && asset.Format == "NFS No Limits BIN (FORM/MSTR)");
        var texture = Assert.Single(sba, asset => asset.Kind == AssetKind.Texture && asset.Format == "NFS No Limits SBA");
        Assert.Contains("9 structurally validated", texture.Description);
        Assert.NotNull(texture.PreviewPath);
        Assert.True(File.Exists(texture.PreviewPath));
    }

    private static IReadOnlyList<AssetEntry> Analyze(string inputPath)
    {
        var workspace = Directory.CreateTempSubdirectory();
        try
        {
            return new AssetAnalyzer().Analyze([inputPath], workspace.FullName).ToArray();
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory() => Path = Directory.CreateTempSubdirectory().FullName;

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}

[AttributeUsage(AttributeTargets.Method)]
public sealed class SampleFactAttribute : FactAttribute
{
    public SampleFactAttribute(string environmentVariable) : this([environmentVariable]) { }

    public SampleFactAttribute(string firstEnvironmentVariable, string secondEnvironmentVariable)
        : this([firstEnvironmentVariable, secondEnvironmentVariable])
    {
    }

    public SampleFactAttribute(string firstEnvironmentVariable, string secondEnvironmentVariable, string thirdEnvironmentVariable)
        : this([firstEnvironmentVariable, secondEnvironmentVariable, thirdEnvironmentVariable])
    {
    }

    public SampleFactAttribute(string firstEnvironmentVariable, string secondEnvironmentVariable, string thirdEnvironmentVariable, string fourthEnvironmentVariable)
        : this([firstEnvironmentVariable, secondEnvironmentVariable, thirdEnvironmentVariable, fourthEnvironmentVariable])
    {
    }

    private SampleFactAttribute(string[] environmentVariables)
    {
        if (environmentVariables.Any(variable => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable))))
            Skip = "Set the required MESHHUNTER sample environment variables to run attachment integration tests.";
    }
}
