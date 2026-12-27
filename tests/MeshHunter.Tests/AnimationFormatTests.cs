using System.Numerics;
using System.Text.Json.Nodes;
using MeshHunter.Models;
using MeshHunter.Services;
using Xunit;

namespace MeshHunter.Tests;

public sealed class AnimationFormatTests
{
    [Theory]
    [InlineData(".gltf")]
    [InlineData(".glb")]
    public void ImportsSamplesAndRoundTripsAnimationHierarchy(string extension)
    {
        using var workspace = new TemporaryDirectory();
        var sourcePath = Path.Combine(workspace.Path, "animated" + extension);
        var sourceMesh = CreateAnimatedMesh();
        new GltfExporter().Export(sourceMesh, sourcePath);

        var asset = Assert.Single(new AssetAnalyzer().Analyze([sourcePath], workspace.Path));
        Assert.Contains("3 animation clip(s)", asset.Description);
        var imported = GltfMeshReader.Read(sourcePath);
        Assert.Equal(2, imported.Nodes.Count);
        Assert.Equal(0, imported.Nodes[1].ParentIndex);
        Assert.Equal(new Vector3(2, 0, 0), imported.Nodes[0].Translation);
        Assert.Equal(new Vector3(0, 1, 0), imported.Nodes[1].Translation);
        Assert.Equal(1, Assert.Single(imported.Groups).NodeIndex);
        Assert.Equal(new[] { "linear", "step", "cubic" }, imported.Animations.Select(clip => clip.Name));

        var linear = Assert.Single(imported.Animations, clip => clip.Name == "linear");
        var step = Assert.Single(imported.Animations, clip => clip.Name == "step");
        var cubic = Assert.Single(imported.Animations, clip => clip.Name == "cubic");
        Assert.Equal(5, MeshAnimationSampler.SampleLocalTransforms(imported, linear, 0.5f)[1].M41, 5);
        var linearRotation = MeshAnimationSampler.SampleLocalTransforms(imported, linear, 0.5f)[0];
        Assert.True(Math.Abs(linearRotation.M11) < 0.001f);
        Assert.Equal(1, MeshAnimationSampler.SampleLocalTransforms(imported, step, 0.5f)[1].M11, 5);
        Assert.Equal(1, MeshAnimationSampler.SampleLocalTransforms(imported, step, 0.5f)[1].M42, 5);
        Assert.Equal(AnimationInterpolation.CubicSpline, Assert.Single(cubic.Channels).Interpolation);

        var cubicRotation = MeshAnimationSampler.SampleLocalTransforms(imported, cubic, 0.5f)[0];
        Assert.True(float.IsFinite(cubicRotation.M11));
        Assert.True(Math.Abs(cubicRotation.GetDeterminant() - 1) < 0.001f);

        var roundTripPath = Path.Combine(workspace.Path, "roundtrip.glb");
        new GltfExporter().Export(imported, roundTripPath);
        var roundTrip = GltfMeshReader.Read(roundTripPath);
        Assert.Equal(imported.Nodes.Select(node => node.Name), roundTrip.Nodes.Select(node => node.Name));
        Assert.Equal(imported.Nodes.Select(node => node.Translation), roundTrip.Nodes.Select(node => node.Translation));
        Assert.Equal(imported.Animations.Select(clip => clip.Name), roundTrip.Animations.Select(clip => clip.Name));
        Assert.Equal(
            MeshAnimationSampler.SampleLocalTransforms(imported, linear, 0.5f)[1].M41,
            MeshAnimationSampler.SampleLocalTransforms(
                roundTrip,
                Assert.Single(roundTrip.Animations, clip => clip.Name == "linear"),
                0.5f)[1].M41,
            5);
    }

    [Fact]
    public void RejectsAnimationAccessorsOutsideSafetyBounds()
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "animated.gltf");
        new GltfExporter().Export(CreateAnimatedMesh(), path);

        var root = JsonNode.Parse(File.ReadAllText(path))!;
        var accessorIndex = root["animations"]![0]!["samplers"]![0]!["input"]!.GetValue<int>();
        root["accessors"]![accessorIndex]!["count"] = 4_000_001;
        File.WriteAllText(path, root.ToJsonString());

        Assert.False(GltfMeshReader.TryRead(path, out _));
    }

    [Fact]
    public void ReportsUnsupportedAnimationInterpolationAndMorphWeightTargets()
    {
        using var workspace = new TemporaryDirectory();
        var path = Path.Combine(workspace.Path, "animated.gltf");
        new GltfExporter().Export(CreateAnimatedMesh(), path);

        var root = JsonNode.Parse(File.ReadAllText(path))!;
        root["animations"]![0]!["samplers"]![0]!["interpolation"] = "BEZIER";
        File.WriteAllText(path, root.ToJsonString());
        Assert.False(GltfMeshReader.TryRead(path, out _, out var interpolationError));
        Assert.Contains("interpolation", interpolationError);

        new GltfExporter().Export(CreateAnimatedMesh(), path);
        root = JsonNode.Parse(File.ReadAllText(path))!;
        root["animations"]![0]!["channels"]![0]!["target"]!["path"] = "weights";
        File.WriteAllText(path, root.ToJsonString());
        Assert.False(GltfMeshReader.TryRead(path, out _, out var weightsError));
        Assert.Contains("morph-weight", weightsError);
    }

    [Fact]
    public void RejectsInvalidSampleTimes()
    {
        var mesh = CreateAnimatedMesh();
        var clip = Assert.Single(mesh.Animations, animation => animation.Name == "linear");

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MeshAnimationSampler.SampleLocalTransforms(mesh, clip, float.NaN));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            MeshAnimationSampler.SampleLocalTransforms(mesh, clip, -0.01f));
    }

    [Fact]
    public void BakesNodeHierarchyIntoStaticRestPoseGeometry()
    {
        var source = CreateAnimatedMesh();

        var staticPose = MeshAnimationSampler.BakeRestPose(source);

        Assert.Empty(staticPose.Nodes);
        Assert.Empty(staticPose.Animations);
        Assert.Null(Assert.Single(staticPose.Groups).NodeIndex);
        Assert.Equal((2d, 1d, 0d), staticPose.Vertices[0]);
    }

    private static ObjMesh CreateAnimatedMesh()
    {
        var mesh = new ObjMesh();
        mesh.Vertices.AddRange([(0d, 0d, 0d), (1d, 0d, 0d), (0d, 1d, 0d)]);
        mesh.Triangles.AddRange([0, 1, 2]);
        mesh.Groups.Add(new MeshGroup("Rig", "Body", "paint", 0, 3, 1));
        mesh.Materials.Add(new MeshMaterial("paint"));
        mesh.Nodes.Add(new MeshNode("Root", null, new Vector3(2, 0, 0), Quaternion.Identity, Vector3.One));
        mesh.Nodes.Add(new MeshNode("BodyNode", 0, new Vector3(0, 1, 0), Quaternion.Identity, Vector3.One));
        mesh.SceneRoots.Add(0);

        mesh.Animations.Add(new MeshAnimationClip(
            "linear",
            1,
            [
                new MeshAnimationChannel(
                    1,
                    AnimationTargetPath.Translation,
                    AnimationInterpolation.Linear,
                    [
                        Key(0, new Vector4(0, 0, 0, 0)),
                        Key(1, new Vector4(10, 0, 0, 0))
                    ]),
                new MeshAnimationChannel(
                    0,
                    AnimationTargetPath.Rotation,
                    AnimationInterpolation.Linear,
                    [
                        Key(0, new Vector4(0, 0, 0, 1)),
                        Key(1, new Vector4(0, 0, 1, 0))
                    ])
            ]));
        mesh.Animations.Add(new MeshAnimationClip(
            "step",
            1,
            [
                new MeshAnimationChannel(
                    1,
                    AnimationTargetPath.Scale,
                    AnimationInterpolation.Step,
                    [
                        Key(0, new Vector4(1, 1, 1, 0)),
                        Key(1, new Vector4(3, 3, 3, 0))
                    ])
            ]));
        mesh.Animations.Add(new MeshAnimationClip(
            "cubic",
            1,
            [
                new MeshAnimationChannel(
                    0,
                    AnimationTargetPath.Rotation,
                    AnimationInterpolation.CubicSpline,
                    [
                        new MeshAnimationKeyframe(
                            0,
                            new Vector4(0, 0, 0, 1),
                            Vector4.Zero,
                            new Vector4(0, 0, 0, 1)),
                        new MeshAnimationKeyframe(
                            1,
                            new Vector4(0, 0, 1, 0),
                            new Vector4(0, 0, 0, 1),
                            Vector4.Zero)
                    ])
            ]));
        return mesh;
    }

    private static MeshAnimationKeyframe Key(float time, Vector4 value) =>
        new(time, value, Vector4.Zero, Vector4.Zero);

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
