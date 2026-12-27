using System.Numerics;
using MeshHunter.Models;

namespace MeshHunter.Services;

public static class MeshAnimationSampler
{
    public static ObjMesh BakeRestPose(ObjMesh mesh)
    {
        var localTransforms = SampleLocalTransforms(mesh, null, 0);
        var worldTransforms = new Matrix4x4[mesh.Nodes.Count];
        var states = new byte[mesh.Nodes.Count];
        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            if (states[index] == 2)
                continue;
            var chain = new Stack<int>();
            var current = index;
            while (current >= 0 && states[current] == 0)
            {
                states[current] = 1;
                chain.Push(current);
                var parent = mesh.Nodes[current].ParentIndex;
                if (parent is { } parentIndex &&
                    (parentIndex < 0 || parentIndex >= mesh.Nodes.Count))
                {
                    throw new InvalidDataException("Mesh hierarchy contains an invalid parent node.");
                }
                current = parent ?? -1;
            }
            if (current >= 0 && states[current] == 1)
                throw new InvalidDataException("Mesh hierarchy contains a cycle.");

            while (chain.TryPop(out var nodeIndex))
            {
                var parent = mesh.Nodes[nodeIndex].ParentIndex;
                worldTransforms[nodeIndex] = parent is { } parentIndex
                    ? localTransforms[nodeIndex] * worldTransforms[parentIndex]
                    : localTransforms[nodeIndex];
                states[nodeIndex] = 2;
            }
        }

        var baked = new ObjMesh();
        baked.Materials.AddRange(mesh.Materials);
        foreach (var group in mesh.GetEffectiveGroups())
        {
            if (group.FirstIndex < 0 || group.IndexCount <= 0 ||
                group.IndexCount % 3 != 0 ||
                (long)group.FirstIndex + group.IndexCount > mesh.Triangles.Count)
            {
                throw new InvalidDataException("Mesh group index range is outside its triangle array.");
            }
            if (mesh.TextureCoordinates.Count != 0 &&
                mesh.TextureCoordinates.Count != mesh.Vertices.Count)
            {
                throw new InvalidDataException("Mesh texture coordinates must be empty or match the vertex count.");
            }

            var transform = group.NodeIndex is { } nodeIndex
                ? nodeIndex >= 0 && nodeIndex < worldTransforms.Length
                    ? worldTransforms[nodeIndex]
                    : throw new InvalidDataException("Mesh group references a node outside its hierarchy.")
                : Matrix4x4.Identity;
            var vertexMap = new Dictionary<int, int>();
            var firstIndex = baked.Triangles.Count;
            for (var index = group.FirstIndex; index < group.FirstIndex + group.IndexCount; index++)
            {
                var sourceVertex = mesh.Triangles[index];
                if (sourceVertex < 0 || sourceVertex >= mesh.Vertices.Count)
                    throw new InvalidDataException("Mesh contains an invalid triangle index.");
                if (!vertexMap.TryGetValue(sourceVertex, out var targetVertex))
                {
                    var source = mesh.Vertices[sourceVertex];
                    var point = Vector3.Transform(
                        new Vector3(ToFiniteFloat(source.X), ToFiniteFloat(source.Y), ToFiniteFloat(source.Z)),
                        transform);
                    if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
                        throw new InvalidDataException("Transformed mesh contains a non-finite vertex.");
                    targetVertex = baked.Vertices.Count;
                    vertexMap.Add(sourceVertex, targetVertex);
                    baked.Vertices.Add((point.X, point.Y, point.Z));
                    if (mesh.TextureCoordinates.Count > 0)
                        baked.TextureCoordinates.Add(mesh.TextureCoordinates[sourceVertex]);
                }
                baked.Triangles.Add(targetVertex);
            }
            baked.Groups.Add(group with
            {
                FirstIndex = firstIndex,
                IndexCount = baked.Triangles.Count - firstIndex,
                NodeIndex = null
            });
        }

        baked.EnsureDefaultGroupAndMaterial();
        return baked;
    }

    public static Matrix4x4[] SampleLocalTransforms(
        ObjMesh mesh,
        MeshAnimationClip? clip,
        float time)
    {
        if (!float.IsFinite(time) || time < 0)
            throw new ArgumentOutOfRangeException(nameof(time));

        var translations = mesh.Nodes.Select(node => node.Translation).ToArray();
        var rotations = mesh.Nodes.Select(node => node.Rotation).ToArray();
        var scales = mesh.Nodes.Select(node => node.Scale).ToArray();
        if (clip is not null)
        {
            if (!float.IsFinite(clip.Duration) || clip.Duration < 0)
                throw new InvalidDataException("Animation duration is invalid.");
            if (mesh.Nodes.Count == 0)
                throw new InvalidDataException("Animation clip has no node hierarchy.");
            time = Math.Clamp(time, 0, clip.Duration);
            foreach (var channel in clip.Channels)
            {
                if (channel.NodeIndex < 0 || channel.NodeIndex >= mesh.Nodes.Count)
                    throw new InvalidDataException("Animation channel references a node outside the hierarchy.");
                var value = SampleChannel(channel, time);
                switch (channel.Path)
                {
                    case AnimationTargetPath.Translation:
                        translations[channel.NodeIndex] = new Vector3(value.X, value.Y, value.Z);
                        break;
                    case AnimationTargetPath.Rotation:
                        rotations[channel.NodeIndex] = NormalizeRotation(value);
                        break;
                    case AnimationTargetPath.Scale:
                        scales[channel.NodeIndex] = new Vector3(value.X, value.Y, value.Z);
                        break;
                    default:
                        throw new InvalidDataException("Animation channel targets an unsupported property.");
                }
            }
        }

        var matrices = new Matrix4x4[mesh.Nodes.Count];
        for (var index = 0; index < mesh.Nodes.Count; index++)
        {
            var node = mesh.Nodes[index];
            var matrixNodeIsAnimated = clip?.Channels.Any(channel => channel.NodeIndex == index) == true;
            matrices[index] = node.Matrix is { } matrix && !matrixNodeIsAnimated
                ? matrix
                : CreateTransform(scales[index], rotations[index], translations[index]);
        }
        return matrices;
    }

    private static Matrix4x4 CreateTransform(Vector3 scale, Quaternion rotation, Vector3 translation)
    {
        if (!IsFinite(scale) || !IsFinite(translation))
            throw new InvalidDataException("Animation contains a non-finite node transform.");
        var normalizedRotation = NormalizeRotation(rotation.ToVector4());
        return Matrix4x4.CreateScale(scale) *
               Matrix4x4.CreateFromQuaternion(normalizedRotation) *
               Matrix4x4.CreateTranslation(translation);
    }

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static float ToFiniteFloat(double value)
    {
        var result = (float)value;
        if (!double.IsFinite(value) || !float.IsFinite(result))
            throw new InvalidDataException("Mesh contains a non-finite or out-of-range vertex.");
        return result;
    }

    private static Vector4 SampleChannel(MeshAnimationChannel channel, float time)
    {
        var keyframes = channel.Keyframes;
        if (keyframes.Count == 0)
            throw new InvalidDataException("Animation channel has no keyframes.");
        if (time <= keyframes[0].Time)
            return keyframes[0].Value;
        if (time >= keyframes[^1].Time)
            return keyframes[^1].Value;

        var low = 0;
        var high = keyframes.Count - 1;
        while (low + 1 < high)
        {
            var middle = low + (high - low) / 2;
            if (keyframes[middle].Time <= time)
                low = middle;
            else
                high = middle;
        }

        var first = keyframes[low];
        var second = keyframes[high];
        var duration = second.Time - first.Time;
        var amount = (time - first.Time) / duration;
        return channel.Interpolation switch
        {
            AnimationInterpolation.Step => first.Value,
            AnimationInterpolation.Linear when channel.Path == AnimationTargetPath.Rotation =>
                Quaternion.Slerp(
                    NormalizeRotation(first.Value),
                    NormalizeRotation(second.Value),
                    amount).ToVector4(),
            AnimationInterpolation.Linear => Vector4.Lerp(first.Value, second.Value, amount),
            AnimationInterpolation.CubicSpline => SampleCubic(first, second, amount, duration),
            _ => throw new InvalidDataException("Animation channel uses an unsupported interpolation mode.")
        };
    }

    private static Vector4 SampleCubic(
        MeshAnimationKeyframe first,
        MeshAnimationKeyframe second,
        float amount,
        float duration)
    {
        var amountSquared = amount * amount;
        var amountCubed = amountSquared * amount;
        var h00 = 2 * amountCubed - 3 * amountSquared + 1;
        var h10 = amountCubed - 2 * amountSquared + amount;
        var h01 = -2 * amountCubed + 3 * amountSquared;
        var h11 = amountCubed - amountSquared;
        return h00 * first.Value +
               (h10 * duration) * first.OutTangent +
               h01 * second.Value +
               (h11 * duration) * second.InTangent;
    }

    private static Quaternion NormalizeRotation(Vector4 value)
    {
        var rotation = new Quaternion(value.X, value.Y, value.Z, value.W);
        if (!float.IsFinite(rotation.X) || !float.IsFinite(rotation.Y) ||
            !float.IsFinite(rotation.Z) || !float.IsFinite(rotation.W) ||
            rotation.LengthSquared() < 1e-12f)
        {
            throw new InvalidDataException("Animation contains an invalid quaternion.");
        }
        return Quaternion.Normalize(rotation);
    }
}

internal static class QuaternionExtensions
{
    public static Vector4 ToVector4(this Quaternion value) => new(value.X, value.Y, value.Z, value.W);
}
