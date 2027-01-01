// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Clay;
using Prowl.Motion;
using Prowl.Vector;
using Prowl.Vector.Spatial;

using ClayAnim = Prowl.Clay.AnimationClip;
using MotionClip = Prowl.Motion.AnimationClip;
using MotionSkeleton = Prowl.Motion.Skeleton;

namespace Prowl.Runtime.AssetImporting;

/// <summary>
/// Turns a Clay model's node hierarchy and animation curves into the skeleton and sampled clips
/// Prowl.Motion plays.
/// </summary>
/// <remarks>
/// Clips are stored sampled and compressed rather than as curves. Curves are cheap to author and
/// expensive to sample; frames are the other way round, and a shipped game only ever samples.
/// </remarks>
internal static class ModelRigBuilder
{
    /// <summary>The bones and channels of one model, with the lookups the clip builder needs.</summary>
    internal sealed class Rig
    {
        public MotionSkeleton Skeleton = null!;
        /// <summary>Bone index per Clay node index. Bones are one per node, in node order.</summary>
        public string[] BonePaths = Array.Empty<string>();
        /// <summary>Channel index per (mesh index, blend shape index).</summary>
        public Dictionary<(int Mesh, int Shape), int> Channels = [];
    }

    /// <summary>
    /// Builds a skeleton covering every node of the model, so a clip can drive any of them, not only
    /// the ones a skin happens to reference. Bones are named after their node, or after their path when
    /// two nodes share a name, since a name that resolves to two bones resolves to neither.
    /// </summary>
    public static Rig BuildRig(Model model, GameObject[] nodeGOs, GameObject rootGO)
    {
        int count = model.Nodes.Count;
        var nameCounts = new Dictionary<string, int>(count);
        for (int i = 0; i < count; i++)
        {
            string name = nodeGOs[i].Name;
            nameCounts[name] = nameCounts.TryGetValue(name, out int n) ? n + 1 : 1;
        }

        var ids = new StringID[count];
        int[] parents = new int[count];
        var reference = new Transform3D[count];
        string[] paths = new string[count];

        for (int i = 0; i < count; i++)
        {
            ModelNode node = model.Nodes[i];
            string name = nodeGOs[i].Name;
            paths[i] = Transform.GetRelativePath(nodeGOs[i].Transform, rootGO.Transform);

            ids[i] = new StringID(nameCounts[name] == 1 ? name : paths[i]);
            parents[i] = node.Parent?.Index ?? MotionSkeleton.InvalidIndex;
            reference[i] = new Transform3D(node.LocalPosition, node.LocalRotation, node.LocalScale);
        }

        var rig = new Rig { BonePaths = paths };
        List<StringID> channelIds = CollectChannels(model, rig.Channels);
        rig.Skeleton = new MotionSkeleton(ids, parents, reference, -1, channelIds);
        return rig;
    }

    /// <summary>
    /// One channel per distinct blend shape name across the model. Sharing a name is deliberate: a
    /// "Smile" authored on both the head and the teeth is one thing an animation drives, not two.
    /// </summary>
    private static List<StringID> CollectChannels(Model model, Dictionary<(int, int), int> channels)
    {
        var ids = new List<StringID>();
        var byName = new Dictionary<string, int>();

        for (int m = 0; m < model.Meshes.Count; m++)
        {
            Prowl.Clay.Mesh mesh = model.Meshes[m];
            if (mesh.BlendShapes is not { Length: > 0 }) continue;

            for (int s = 0; s < mesh.BlendShapes.Length; s++)
            {
                string name = mesh.BlendShapes[s].Name ?? $"BlendShape{s}";
                if (!byName.TryGetValue(name, out int channel))
                {
                    channel = ids.Count;
                    byName[name] = channel;
                    ids.Add(new StringID(name));
                }
                channels[(m, s)] = channel;
            }
        }
        return ids;
    }

    /// <summary>
    /// Which parts of a bone's movement a clip moves the character by, rather than keeping in the pose.
    /// The bone is the one carrying the body, the hips on a humanoid. Height follows the lower of the
    /// feet when the rig names them, and the body bone when it does not.
    /// </summary>
    public readonly record struct RootExtraction(int Bone, bool Travel, bool Turn, bool Height, int[]? Feet = null)
    {
        public static readonly RootExtraction None = new(-1, false, false, false);

        public bool Any => Bone >= 0 && (Travel || Turn || Height);
    }

    /// <summary>
    /// Samples a Clay clip onto the rig at a fixed rate and compresses the result. Bones the clip says
    /// nothing about hold their reference pose, so a clip animating one finger stays a clip about one
    /// finger.
    /// </summary>
    /// <param name="source">The clip as the file describes it.</param>
    /// <param name="model">The model the clip came from, which blend shape channels are looked up in.</param>
    /// <param name="rig">The rig the clip is sampled onto.</param>
    /// <param name="sampleRate">Frames per second to sample at. Zero or less means 30.</param>
    /// <param name="trimStart">Where the kept slice starts, in seconds of the take.</param>
    /// <param name="trimEnd">Where the kept slice ends, in seconds of the take. Zero or less keeps the rest of the take.</param>
    /// <returns>The sampled clip, compressed.</returns>
    public static AnimationClipBase BuildClip(ClayAnim source, Model model, Rig rig, float sampleRate, float trimStart = 0f, float trimEnd = 0f)
        => BuildClip(source, model, rig, sampleRate, trimStart, trimEnd, RootExtraction.None);

    /// <summary>
    /// Samples a Clay clip onto the rig at a fixed rate, moving the parts of the body bone's movement
    /// <paramref name="root"/> names into root motion. Bones the clip says nothing about hold their
    /// reference pose.
    /// </summary>
    /// <param name="source">The clip as the file describes it.</param>
    /// <param name="model">The model the clip came from, which blend shape channels are looked up in.</param>
    /// <param name="rig">The rig the clip is sampled onto.</param>
    /// <param name="sampleRate">Frames per second to sample at. Zero or less means 30.</param>
    /// <param name="trimStart">Where the kept slice starts, in seconds of the take.</param>
    /// <param name="trimEnd">Where the kept slice ends, in seconds of the take. Zero or less keeps the rest of the take.</param>
    /// <param name="root">Which parts of the body bone's movement become root motion.</param>
    /// <param name="compress">Whether to compress the frames into a <see cref="CompressedAnimationClip"/>.</param>
    /// <returns>The sampled clip: compressed when <paramref name="compress"/> is set, otherwise uncompressed.</returns>
    public static AnimationClipBase BuildClip(ClayAnim source, Model model, Rig rig, float sampleRate, float trimStart, float trimEnd, RootExtraction root, bool compress = true)
    {
        MotionSkeleton skeleton = rig.Skeleton;
        float rate = sampleRate > 0f ? sampleRate : 30f;
        (float start, float end) = Trim(source, rate, trimStart, trimEnd);
        float duration = end - start;
        int frameCount = Math.Max(2, (int)MathF.Round(duration * rate) + 1);
        float step = frameCount > 1 ? duration / (frameCount - 1) : 0f;

        var poses = new Pose[frameCount];
        var previousRotation = new Quaternion[skeleton.BoneCount];
        bool hasPrevious = false;

        for (int f = 0; f < frameCount; f++)
        {
            float time = source.StartTime + start + f * step;
            var pose = new Pose(skeleton);
            pose.SetToReferencePose(false);

            foreach (AnimationBinding binding in source.Bindings)
            {
                if (binding.NodeIndex < 0 || binding.NodeIndex >= skeleton.BoneCount) continue;

                if (binding.Property == AnimatedProperty.BlendShapeWeight)
                {
                    SampleChannel(binding, model, rig, pose, time);
                    continue;
                }
                SampleBone(binding, pose, time);
            }

            // Sampling a curve whose keys flip sign gives frames a half turn apart, which the clip then
            // interpolates the long way round. Keeping each frame on the same side of the previous one
            // is the same rule the curve applies to its own keys.
            if (hasPrevious) KeepRotationsContinuous(pose, previousRotation, skeleton.BoneCount);
            for (int b = 0; b < skeleton.BoneCount; b++)
                previousRotation[b] = pose.GetTransform(b).Rotation;
            hasPrevious = true;

            poses[f] = pose;
        }

        RootMotion? rootMotion = root.Any ? ExtractRootMotion(poses, skeleton, duration, root) : null;
        var clip = new MotionClip(skeleton, poses, duration, rootMotion: rootMotion);
        return compress ? new CompressedAnimationClip(clip) : clip;
    }

    /// <summary>
    /// Converts a Clay <see cref="ClayAnim"/> directly into <see cref="AnimationCurveTrack"/> property tracks on a
    /// <see cref="Prowl.Runtime.AnimationClip"/> without building a skeleton rig. Used when <see cref="ModelRigType.None"/>
    /// is selected so non-skeletal node and blend-shape animations import as editable property curve tracks.
    /// </summary>
    public static Prowl.Runtime.AnimationClip BuildPropertyClip(
        ClayAnim source,
        Model model,
        GameObject[] nodeGOs,
        GameObject rootGO,
        float sampleRate,
        float trimStart = 0f,
        float trimEnd = 0f,
        string? name = null,
        IEnumerable<ClipEvent>? events = null)
    {
        float rate = sampleRate > 0f ? sampleRate : 30f;
        (float start, float end) = Trim(source, rate, trimStart, trimEnd);
        float duration = end - start;
        int frameCount = Math.Max(2, (int)MathF.Round(duration * rate) + 1);
        float step = frameCount > 1 ? duration / (frameCount - 1) : 0f;

        var clip = new Prowl.Runtime.AnimationClip
        {
            Name = name ?? (string.IsNullOrEmpty(source.Name) ? "Animation" : source.Name),
            FrameRate = Math.Clamp(rate, 1f, 240f),
        };
        if (events != null)
            foreach (ClipEvent ev in events)
                clip.Events.Add(ev);

        foreach (AnimationBinding binding in source.Bindings)
        {
            if (binding.NodeIndex < 0 || binding.NodeIndex >= nodeGOs.Length || binding.Curve is not { Count: > 0 } curve)
                continue;

            GameObject nodeGo = nodeGOs[binding.NodeIndex];
            string relPath = Transform.GetRelativePath(nodeGo.Transform, rootGO.Transform);

            switch (binding.Property)
            {
                case AnimatedProperty.Position:
                {
                    AnimationCurveTrack tx = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalPosition.X");
                    AnimationCurveTrack ty = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalPosition.Y");
                    AnimationCurveTrack tz = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalPosition.Z");
                    tx.Curve.Clear(); ty.Curve.Clear(); tz.Curve.Clear();
                    for (int f = 0; f < frameCount; f++)
                    {
                        float localT = f * step;
                        float srcT = source.StartTime + start + localT;
                        Float3 v = curve.EvaluateFloat3(srcT);
                        tx.Curve.AddKey(new Keyframe(localT, v.X));
                        ty.Curve.AddKey(new Keyframe(localT, v.Y));
                        tz.Curve.AddKey(new Keyframe(localT, v.Z));
                    }
                    tx.Curve.SmoothTangents(CurveTangentMode.Auto);
                    ty.Curve.SmoothTangents(CurveTangentMode.Auto);
                    tz.Curve.SmoothTangents(CurveTangentMode.Auto);
                    break;
                }

                case AnimatedProperty.Rotation:
                {
                    AnimationCurveTrack rx = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalRotation.X");
                    AnimationCurveTrack ry = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalRotation.Y");
                    AnimationCurveTrack rz = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalRotation.Z");
                    AnimationCurveTrack rw = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalRotation.W");
                    rx.Curve.Clear(); ry.Curve.Clear(); rz.Curve.Clear(); rw.Curve.Clear();
                    Quaternion prevQ = Quaternion.Identity;
                    for (int f = 0; f < frameCount; f++)
                    {
                        float localT = f * step;
                        float srcT = source.StartTime + start + localT;
                        Quaternion q = curve.EvaluateQuaternion(srcT);
                        if (f > 0 && Quaternion.Dot(prevQ, q) < 0f)
                            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
                        prevQ = q;
                        rx.Curve.AddKey(new Keyframe(localT, q.X));
                        ry.Curve.AddKey(new Keyframe(localT, q.Y));
                        rz.Curve.AddKey(new Keyframe(localT, q.Z));
                        rw.Curve.AddKey(new Keyframe(localT, q.W));
                    }
                    rx.Curve.SmoothTangents(CurveTangentMode.Auto);
                    ry.Curve.SmoothTangents(CurveTangentMode.Auto);
                    rz.Curve.SmoothTangents(CurveTangentMode.Auto);
                    rw.Curve.SmoothTangents(CurveTangentMode.Auto);
                    break;
                }

                case AnimatedProperty.Scale:
                {
                    AnimationCurveTrack sx = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalScale.X");
                    AnimationCurveTrack sy = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalScale.Y");
                    AnimationCurveTrack sz = clip.GetOrCreateCurveTrack(relPath, "Transform", "LocalScale.Z");
                    sx.Curve.Clear(); sy.Curve.Clear(); sz.Curve.Clear();
                    for (int f = 0; f < frameCount; f++)
                    {
                        float localT = f * step;
                        float srcT = source.StartTime + start + localT;
                        Float3 v = curve.EvaluateFloat3(srcT);
                        sx.Curve.AddKey(new Keyframe(localT, v.X));
                        sy.Curve.AddKey(new Keyframe(localT, v.Y));
                        sz.Curve.AddKey(new Keyframe(localT, v.Z));
                    }
                    sx.Curve.SmoothTangents(CurveTangentMode.Auto);
                    sy.Curve.SmoothTangents(CurveTangentMode.Auto);
                    sz.Curve.SmoothTangents(CurveTangentMode.Auto);
                    break;
                }
            }
        }

        clip.Invalidate();
        return clip;
    }

    /// <summary>
    /// The slice of the take a clip keeps, in seconds of the take. A slice that is empty or inside out
    /// is ignored rather than obeyed: the clip the file describes is a better answer than no clip at all.
    /// </summary>
    public static (float Start, float End) Trim(ClayAnim source, float sampleRate, float trimStart, float trimEnd)
    {
        // A file can hold a clip with no length: a single pose, or keys that all sit at the same time.
        // A clip has to last something, so it becomes one frame's worth and plays as a held pose.
        float rate = sampleRate > 0f ? sampleRate : 30f;
        float full = float.IsFinite(source.Duration) && source.Duration > 0f ? source.Duration : 1f / rate;

        float start = Math.Clamp(float.IsFinite(trimStart) ? trimStart : 0f, 0f, full);
        float end = float.IsFinite(trimEnd) && trimEnd > 0f ? Math.Clamp(trimEnd, 0f, full) : full;
        if (!(end - start > 1e-4f)) { start = 0f; end = full; }
        return (start, end);
    }

    /// <summary>
    /// Moves markers timed on the take onto a clip cut from it: shifted by where the slice starts, cut to
    /// the slice, and dropped when they fall wholly outside it.
    /// </summary>
    public static List<ClipEvent> PlaceEvents(IReadOnlyList<ClipEvent> onTake, float start, float end)
    {
        var placed = new List<ClipEvent>(onTake.Count);
        foreach (ClipEvent e in onTake)
        {
            float from = Math.Max(e.Time, start);
            float to = Math.Min(e.Time + Math.Max(0f, e.Length), end);
            if (from > end || to < start) continue;

            ClipEvent copy = e.Clone();
            copy.Time = from - start;
            copy.Length = Math.Max(0f, to - from);
            placed.Add(copy);
        }
        return placed;
    }

    /// <summary>
    /// Moves component method events (<see cref="AnimationClipEvent"/>) timed on the take onto a trimmed clip slice:
    /// shifted by <paramref name="start"/>, clamped to <paramref name="end"/> for ranged windows, and dropped when outside the slice.
    /// </summary>
    public static List<AnimationClipEvent> PlacePropertyEvents(IReadOnlyList<AnimationClipEvent> onTake, float start, float end)
    {
        var placed = new List<AnimationClipEvent>(onTake.Count);
        foreach (AnimationClipEvent e in onTake)
        {
            if (e.IsRange)
            {
                float from = Math.Max(e.Time, start);
                float to = Math.Min(e.EndTime, end);
                if (from > end || to < start || to <= from + 1e-5f) continue;

                AnimationClipEvent copy = e.Clone();
                copy.Time = MathF.Max(0f, from - start);
                copy.EndTime = MathF.Max(copy.Time + 1e-4f, to - start);
                placed.Add(copy);
            }
            else
            {
                if (e.Time < start - 1e-5f || e.Time > end + 1e-5f) continue;

                AnimationClipEvent copy = e.Clone();
                copy.Time = Math.Clamp(e.Time - start, 0f, MathF.Max(0f, end - start));
                copy.EndTime = copy.Time;
                placed.Add(copy);
            }
        }
        return placed;
    }

    /// <summary>
    /// The bone a clip moves the character by when nothing says otherwise: the highest one in the
    /// hierarchy whose position the clip moves, which is the hips on most rigs. A file that keys every
    /// bone keys the ones that stand still too, so a track that never moves counts only when none do.
    /// </summary>
    public static int AnimatedRootBone(ClayAnim source, MotionSkeleton skeleton)
    {
        int moving = -1, movingDepth = int.MaxValue, keyed = -1, keyedDepth = int.MaxValue;
        foreach (AnimationBinding binding in source.Bindings)
        {
            if (binding.Property != AnimatedProperty.Position || binding.NodeIndex < 0 || binding.NodeIndex >= skeleton.BoneCount) continue;

            int depth = 0;
            for (int b = skeleton.GetParentBoneIndex(binding.NodeIndex); b >= 0; b = skeleton.GetParentBoneIndex(b)) depth++;
            if (depth < keyedDepth) { keyed = binding.NodeIndex; keyedDepth = depth; }
            if (depth < movingDepth && Moves(binding.Curve)) { moving = binding.NodeIndex; movingDepth = depth; }
        }
        return moving >= 0 ? moving : keyed;
    }

    private static bool Moves(Prowl.Vector.AnimationCurve curve)
    {
        for (int i = 1; i < curve.Count; i++)
            if (Float3.LengthSquared(curve[i].Value3 - curve[0].Value3) > 1e-10f) return true;
        return false;
    }

    /// <summary>
    /// Moves the body bone's travel and turn out of the pose and into root motion, relative to where the
    /// clip starts, so a walk plays on the spot and moves the character instead of sliding away from it
    /// and snapping back each loop. The turn is the body's heading on each frame relative to its heading
    /// on the first, taken about the vertical only, so the pose keeps no turn at all and any pitch or
    /// roll of the body stays in it.
    /// </summary>
    private static RootMotion ExtractRootMotion(Pose[] poses, MotionSkeleton skeleton, float duration, RootExtraction root)
    {
        int count = poses.Length;
        var parent = new Transform3D[count];
        var body = new Transform3D[count];
        for (int f = 0; f < count; f++)
        {
            parent[f] = ParentModelSpace(poses[f], skeleton, root.Bone);
            body[f] = Combine(parent[f], poses[f].GetTransform(root.Bone));
        }

        Float3 axis = Flatness(body[0].Rotation * Float3.UnitZ) >= Flatness(body[0].Rotation * Float3.UnitX)
            ? Float3.UnitZ
            : Float3.UnitX;
        float startHeading = Heading(body[0].Rotation * axis);
        Float3 start = body[0].Position;
        float[]? ground = root.Height ? Ground(poses, skeleton, root.Feet) : null;

        var frames = new Transform3D[count];
        for (int f = 0; f < count; f++)
        {
            Float3 moved = body[f].Position - start;
            float height = ground != null ? ground[f] - ground[0] : moved.Y;
            var position = new Float3(root.Travel ? moved.X : 0f, root.Height ? height : 0f, root.Travel ? moved.Z : 0f);
            float yaw = root.Turn ? Heading(body[f].Rotation * axis) - startHeading : 0f;
            frames[f] = new Transform3D(position, Quaternion.AxisAngle(Float3.UnitY, yaw), Float3.One);

            // The body keeps whatever the root does not take, in the root's frame.
            Transform3D kept = Delta(frames[f], body[f]);
            poses[f].SetTransform(root.Bone, Delta(parent[f], kept));
        }
        return new RootMotion(frames, duration);
    }

    /// <summary>The height of the lower foot each frame, or null when the rig names no feet.</summary>
    private static float[]? Ground(Pose[] poses, MotionSkeleton skeleton, int[]? feet)
    {
        if (feet == null) return null;
        int[] valid = Array.FindAll(feet, b => b >= 0 && b < skeleton.BoneCount);
        if (valid.Length == 0) return null;

        float[] ground = new float[poses.Length];
        for (int f = 0; f < poses.Length; f++)
        {
            float lowest = float.MaxValue;
            foreach (int foot in valid)
                lowest = MathF.Min(lowest, Combine(ParentModelSpace(poses[f], skeleton, foot), poses[f].GetTransform(foot)).Position.Y);
            ground[f] = lowest;
        }
        return ground;
    }

    private static float Flatness(Float3 direction) => direction.X * direction.X + direction.Z * direction.Z;

    private static float Heading(Float3 direction) => MathF.Atan2(direction.X, direction.Z);

    private static Transform3D ParentModelSpace(Pose pose, MotionSkeleton skeleton, int bone)
    {
        Transform3D result = Transform3D.Identity;
        var chain = new List<int>();
        for (int b = skeleton.GetParentBoneIndex(bone); b >= 0; b = skeleton.GetParentBoneIndex(b)) chain.Add(b);
        for (int i = chain.Count - 1; i >= 0; i--) result = Combine(result, pose.GetTransform(chain[i]));
        return result;
    }

    private static Transform3D Combine(in Transform3D parent, in Transform3D child)
        => new(parent.Position + parent.Rotation * (parent.Scale * child.Position), parent.Rotation * child.Rotation, parent.Scale * child.Scale);

    /// <summary>The transform that takes <paramref name="from"/> to <paramref name="to"/>, so Combine(from, it) is to.</summary>
    private static Transform3D Delta(in Transform3D from, in Transform3D to)
    {
        Quaternion inverse = Quaternion.Inverse(from.Rotation);
        var invScale = new Float3(1f / from.Scale.X, 1f / from.Scale.Y, 1f / from.Scale.Z);
        return new Transform3D(invScale * (inverse * (to.Position - from.Position)), inverse * to.Rotation, invScale * to.Scale);
    }

    private static void SampleBone(AnimationBinding binding, Pose pose, float time)
    {
        if (binding.Curve is not { Count: > 0 } curve) return;

        Transform3D current = pose.GetTransform(binding.NodeIndex);
        Transform3D sampled = binding.Property switch
        {
            AnimatedProperty.Position => new Transform3D(curve.EvaluateFloat3(time), current.Rotation, current.Scale),
            AnimatedProperty.Rotation => new Transform3D(current.Position, curve.EvaluateQuaternion(time), current.Scale),
            AnimatedProperty.Scale => new Transform3D(current.Position, current.Rotation, curve.EvaluateFloat3(time)),
            _ => current,
        };
        pose.SetTransform(binding.NodeIndex, sampled);
    }

    private static void SampleChannel(AnimationBinding binding, Model model, Rig rig, Pose pose, float time)
    {
        if (binding.Curve is not { Count: > 0 } curve) return;

        int mesh = model.Nodes[binding.NodeIndex].MeshIndex;
        if (mesh < 0 || !rig.Channels.TryGetValue((mesh, binding.SubIndex), out int channel)) return;

        pose.SetFloat(channel, curve.Evaluate(time));
    }

    private static void KeepRotationsContinuous(Pose pose, Quaternion[] previous, int boneCount)
    {
        for (int b = 0; b < boneCount; b++)
        {
            Transform3D current = pose.GetTransform(b);
            if (Quaternion.Dot(previous[b], current.Rotation) >= 0f) continue;

            Quaternion flipped = new(-current.Rotation.X, -current.Rotation.Y, -current.Rotation.Z, -current.Rotation.W);
            pose.SetTransform(b, new Transform3D(current.Position, flipped, current.Scale));
        }
    }
}
