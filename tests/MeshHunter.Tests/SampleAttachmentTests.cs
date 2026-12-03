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

    [SampleFact("MESHHUNTER_UNITY_WEB_MODEL", "MESHHUNTER_UNITY_WEB_SCENE")]
    public void ExtractsUnityWebMeshAndTextureSamples()
    {
        using var workspace = new TemporaryDirectory();
        var analyzer = new AssetAnalyzer();
        var modelResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_WEB_MODEL")!],
            workspace.Path);
        Assert.Contains(modelResults, asset => asset.Format == "Unity UnityWeb v3");
        Assert.Contains(
            modelResults,
            asset => asset.Description.Contains("Unity serialized file v15, engine 5.2.1p3", StringComparison.Ordinal));
        var meshCount = modelResults.Count(asset => asset.Kind == AssetKind.Mesh && asset.Format == "OBJ");
        Assert.True(
            meshCount == 4,
            $"Expected four extracted meshes, found {meshCount}.{Environment.NewLine}" +
            string.Join(Environment.NewLine, modelResults.Select(asset => $"{asset.Name}: {asset.Description}")));
        Assert.Equal(2, modelResults.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));

        var sceneResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_WEB_SCENE")!],
            workspace.Path);
        Assert.Contains(sceneResults, asset => asset.Format == "Unity UnityWeb v3");
        Assert.Equal(4, sceneResults.Count(asset => asset.Kind == AssetKind.Mesh && asset.Format == "OBJ"));
        Assert.Equal(2, sceneResults.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));
    }

    [SampleFact("MESHHUNTER_UNITY_FS_MODEL", "MESHHUNTER_UNITY_FS_TEXTURE")]
    public void ExtractsUnityFileSystemBundleMeshesAndTextures()
    {
        using var workspace = new TemporaryDirectory();
        var analyzer = new AssetAnalyzer();
        var modelResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_FS_MODEL")!],
            workspace.Path);
        Assert.Contains(modelResults, asset => asset.Format == "Unity UnityFS v6");
        Assert.Contains(
            modelResults,
            asset => asset.Description.Contains("Unity serialized file v17, engine 2017.4.40f1", StringComparison.Ordinal));
        Assert.Equal(17, modelResults.Count(asset => asset.Kind == AssetKind.Mesh && asset.Format == "OBJ"));
        Assert.Equal(13, modelResults.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));

        var textureResults = analyzer.Analyze(
            [Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_FS_TEXTURE")!],
            workspace.Path);
        Assert.Contains(textureResults, asset => asset.Format == "Unity UnityFS v6");
        Assert.Single(textureResults, asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG");
    }

    [SampleFact("MESHHUNTER_UNITY_SAMPLE_DIR")]
    public void RecognizesAllProvidedUnityWebAndUnityFsVariants()
    {
        using var workspace = new TemporaryDirectory();
        var analyzer = new AssetAnalyzer();
        var sampleDirectory = Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_SAMPLE_DIR")!;

        var colorModel = analyzer.Analyze(
            [FindUnitySample(sampleDirectory, "offroad_bandit_c_01.dat")],
            workspace.Path);
        Assert.Contains(colorModel, asset => asset.Format == "Unity UnityWeb v3");
        Assert.Equal(4, colorModel.Count(asset => asset.Kind == AssetKind.Mesh && asset.Format == "OBJ"));
        Assert.Equal(2, colorModel.Count(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG"));

        foreach (var filename in new[] { "offroad_bandit.dat", "offroad_bandit_c.dat" })
        {
            var results = analyzer.Analyze([FindUnitySample(sampleDirectory, filename)], workspace.Path);
            Assert.Contains(results, asset => asset.Format == "Unity UnityWeb v3");
            Assert.DoesNotContain(results, asset => asset.Kind is AssetKind.Mesh or AssetKind.Texture);
            _output.WriteLine(
                $"{filename}: {string.Join("; ", results.Where(asset => asset.Format.StartsWith("Unity serialized assets", StringComparison.Ordinal)).Select(asset => asset.Description))}");
        }

        var lowBundles = new[]
        {
            "alfaromeosprintgt_livery_special2coloured_s2_icon.Low.4",
            "alfaromeosprintgt.Low.6",
            "alfaromeosprintgt_icon.Low.4",
            "alfaromeosprintgt_livery_bodyflowstripe_s3.Low.4",
            "alfaromeosprintgt_livery_bodyflowstripe_s3_icon.Low.4",
            "alfaromeosprintgt_livery_feature.Low.4",
            "alfaromeosprintgt_livery_feature_icon.Low.4",
            "alfaromeosprintgt_livery_special2coloured_s2.Low.4"
        };
        foreach (var filename in lowBundles)
        {
            var results = analyzer.Analyze([FindUnitySample(sampleDirectory, filename)], workspace.Path);
            Assert.Contains(results, asset => asset.Format == "Unity UnityFS v6");
            Assert.Contains(results, asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG");
            _output.WriteLine(
                $"{filename}: {string.Join("; ", results.Where(asset => asset.Format.StartsWith("Unity serialized assets", StringComparison.Ordinal)).Select(asset => asset.Description))}");
        }

        var partialSplitFiles = StageUnitySplitSamples(sampleDirectory, Path.Combine(workspace.Path, "partial-split"), 2);
        var splitResults = analyzer.Analyze(partialSplitFiles, workspace.Path);
        var splitAssets = splitResults.Where(asset => asset.Format == "Unity split asset data").ToArray();
        Assert.Equal(2, splitAssets.Length);
        Assert.All(
            splitAssets,
            asset => Assert.Contains("complete consecutive .split0 through .splitN set", asset.Description));

        var completeSplitFiles = StageUnitySplitSamples(sampleDirectory, Path.Combine(workspace.Path, "complete-split"), 3);
        var completeSplitResults = analyzer.Analyze(
            [completeSplitFiles[0]],
            workspace.Path);
        Assert.Contains(
            completeSplitResults,
            asset => asset.Format.StartsWith("Unity serialized assets (4.6.3f1)", StringComparison.Ordinal) &&
                     asset.Description.Contains("1 textures. Extracted 0 meshes and 1 textures", StringComparison.Ordinal));
        Assert.Contains(completeSplitResults, asset => asset.Name.StartsWith("Game HUD", StringComparison.Ordinal));
    }

    [SampleFact("MESHHUNTER_UNITY_GAME_DATA_FOLDER")]
    public void ListsUnityMeshesAndTexturesFromGameDataFolder()
    {
        using var workspace = new TemporaryDirectory();
        var source = Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_GAME_DATA_FOLDER")!;
        var results = new AssetAnalyzer().Analyze([source], workspace.Path);
        var meshes = results.Where(asset => asset.Kind == AssetKind.Mesh).ToArray();
        var textures = results.Where(asset => asset.Kind == AssetKind.Texture).ToArray();

        _output.WriteLine(
            $"Found {results.Count} rows: {meshes.Length} meshes, {textures.Length} textures, " +
            $"{results.Count(asset => asset.Format.StartsWith("Unity serialized assets", StringComparison.Ordinal))} serialized files.");
        foreach (var entry in results.Where(asset => asset.Name.StartsWith("sharedassets0.assets.split0", StringComparison.Ordinal)))
            _output.WriteLine($"{entry.Name}: {entry.Description}");
        Assert.NotEmpty(meshes);
        Assert.NotEmpty(textures);
        Assert.All(meshes, asset => Assert.True(File.Exists(asset.Path)));
        Assert.All(textures, asset => Assert.True(File.Exists(asset.PreviewPath ?? asset.Path)));

        var knownMesh = Assert.Single(meshes, asset => asset.Name.StartsWith("L1_sanderoRBody_geo", StringComparison.Ordinal));
        Assert.True(ObjMeshReader.TryRead(knownMesh.Path, out var parsedMesh));
        Assert.NotEmpty(parsedMesh.Vertices);
        Assert.NotEmpty(parsedMesh.Triangles);
        Assert.NotEmpty(parsedMesh.TextureCoordinates);
        Assert.NotEmpty(parsedMesh.Groups);

        var knownTexture = Assert.Single(textures, asset => asset.Name.StartsWith("TexturaLodgy1", StringComparison.Ordinal));
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, File.ReadAllBytes(knownTexture.PreviewPath ?? knownTexture.Path).Take(4).ToArray());
    }

    [SampleFact("MESHHUNTER_UNITY_SAMPLE_DIR")]
    public void ExtractsUnityMeshesFromNewExtensionlessAndLevelSamples()
    {
        using var workspace = new TemporaryDirectory();
        var sampleDirectory = Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_SAMPLE_DIR")!;
        var names = new[]
        {
            "f2a5b9286a2dc764d8154d0852cb2ceb",
            "f3dc1f09858dfb64ba3205d18306a7df",
            "f3fd145b191cf4040ac6b55cda352a53",
            "f4f0faf73e6bf89419cf29b611f29ade",
            "f5ae1774c975f43459175cca11780fac",
            "f8a8510c316fbb141971dc1ec33ac3db",
            "f898dc62d3e7908418d239ad4dbe5851",
            "f0994e99f124b794880a3a6462d273a6",
            "f9585a629f3ca7a41863121f0b99af20",
            "fd086d9ec1e5c7348a7628a3b2d4a36e",
            "fdab3678cbda75045a0843dd9c3e73f0",
            "fe1e62a8b79639046bdfd9e02caf8f15",
            "level0", "level1", "level2", "level3", "level4",
            "level5", "level6", "level7", "level8", "mainData",
            "sharedassets2.assets"
        };
        var results = new AssetAnalyzer().Analyze(
            names.Select(name => FindUnitySample(sampleDirectory, name)).ToArray(),
            workspace.Path);
        var meshes = results.Where(asset => asset.Kind == AssetKind.Mesh).ToArray();
        var textures = results.Where(asset => asset.Kind == AssetKind.Texture).ToArray();

        _output.WriteLine(
            $"Extensionless and scene samples: {results.Count} rows, {meshes.Length} meshes, {textures.Length} textures.");
        Assert.Equal(names.Length, results.Count(asset =>
            asset.Format.StartsWith("Unity serialized assets (4.6.3f1)", StringComparison.Ordinal)));
        Assert.Contains(meshes, asset => asset.Name.StartsWith("dusterBody_L0_geo", StringComparison.Ordinal));
        Assert.Contains(meshes, asset => asset.Name.StartsWith("sanderoRallyBody_geo", StringComparison.Ordinal));
        Assert.Contains(textures, asset => asset.Name.StartsWith("visibility-Off", StringComparison.Ordinal));
        Assert.All(meshes, asset => Assert.True(ObjMeshReader.TryRead(asset.Path, out _)));
    }

    [SampleFact("MESHHUNTER_UNITY_SAMPLE_DIR")]
    public void ExtractsAssetsFromCompleteUnitySplitFamily()
    {
        using var workspace = new TemporaryDirectory();
        var sampleDirectory = Environment.GetEnvironmentVariable("MESHHUNTER_UNITY_SAMPLE_DIR")!;
        var splitDirectory = Path.Combine(workspace.Path, "split-family");
        Directory.CreateDirectory(splitDirectory);
        for (var index = 0; index < 26; index++)
        {
            var source = FindUnitySample(sampleDirectory, $"sharedassets1.assets.split{index}");
            File.Copy(source, Path.Combine(splitDirectory, $"sharedassets1.assets.split{index}"));
        }
        File.Copy(
            FindUnitySample(sampleDirectory, "sharedassets1.assets.resS"),
            Path.Combine(splitDirectory, "sharedassets1.assets.resS"));

        var results = new AssetAnalyzer().Analyze(
            [Path.Combine(splitDirectory, "sharedassets1.assets.split0")],
            workspace.Path);
        var meshes = results.Where(asset => asset.Kind == AssetKind.Mesh && asset.Format == "OBJ").ToArray();
        var textures = results.Where(asset => asset.Kind == AssetKind.Texture && asset.Format == "PNG").ToArray();

        _output.WriteLine($"sharedassets1: {meshes.Length} meshes, {textures.Length} textures.");
        Assert.Equal(31, meshes.Length);
        Assert.Equal(9, textures.Length);
        Assert.Contains(meshes, asset => asset.Name.StartsWith("big_door", StringComparison.Ordinal));
        Assert.Contains(textures, asset => asset.Name.StartsWith("MegaAtlas", StringComparison.Ordinal));
    }

    private static string FindUnitySample(string directory, string suffix)
    {
        var candidates = Directory.GetFiles(directory)
            .Where(path => Path.GetFileName(path).EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();
        Assert.NotEmpty(candidates);
        return candidates[0];
    }

    private static string[] StageUnitySplitSamples(string sourceDirectory, string destination, int count)
    {
        Directory.CreateDirectory(destination);
        return Enumerable.Range(0, count)
            .Select(index =>
            {
                var target = Path.Combine(destination, $"sharedassets0.assets.split{index}");
                File.Copy(FindUnitySample(sourceDirectory, $"sharedassets0.assets.split{index}"), target);
                return target;
            })
            .ToArray();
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
