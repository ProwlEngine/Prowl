using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion.Tests;

/// <summary>Variable bit rate compression: the model space error bound, dropped and constant tracks, sizes.</summary>
public class ClipCompression_Tests
{
    private const float Threshold = 0.0001f;
    private const float Shell = 0.03f;

    // A body shaped rig: a spine with a head, two arms ending in a finger, and two legs.
    private static Skeleton MakeBody(params string[] channels)
    {
        var ids = new List<StringID>();
        var parents = new List<int>();
        var pose = new List<Transform3D>();

        int Add(string name, int parent, Float3 offset)
        {
            ids.Add(new StringID(name));
            parents.Add(parent);
            pose.Add(new Transform3D(offset, Quaternion.Identity, Float3.One));
            return ids.Count - 1;
        }

        int hips = Add("Hips", Skeleton.InvalidIndex, new Float3(0f, 1f, 0f));
        int spine = hips;
        for (int i = 0; i < 4; i++)
            spine = Add("Spine" + i, spine, new Float3(0f, 0.15f, 0f));
        Add("Head", spine, new Float3(0f, 0.2f, 0f));
        foreach (float side in new[] { -1f, 1f })
        {
            int arm = Add("Shoulder" + side, spine, new Float3(0.15f * side, 0f, 0f));
            arm = Add("UpperArm" + side, arm, new Float3(0.3f * side, 0f, 0f));
            arm = Add("LowerArm" + side, arm, new Float3(0.3f * side, 0f, 0f));
            arm = Add("Hand" + side, arm, new Float3(0.08f * side, 0f, 0f));
            Add("Finger" + side, arm, new Float3(0.04f * side, 0f, 0f));

            int leg = Add("UpperLeg" + side, hips, new Float3(0.1f * side, -0.05f, 0f));
            leg = Add("LowerLeg" + side, leg, new Float3(0f, -0.45f, 0f));
            Add("Foot" + side, leg, new Float3(0f, -0.45f, 0f));
        }

        return new Skeleton(ids, parents, pose, -1, channels.Select(c => new StringID(c)).ToArray());
    }

    // Every bone swings on its own rhythm, the hips walk forward, and one hand pulses in scale.
    private static AnimationClip MakeWalk(Skeleton skeleton, int frames = 75, float spinTurnsPerFrame = 0f)
    {
        var poses = new Pose[frames];
        for (int f = 0; f < frames; f++)
        {
            float t = f / 30f;
            var pose = new Pose(skeleton);
            pose.SetToReferencePose();
            for (int b = 0; b < skeleton.BoneCount; b++)
            {
                Transform3D reference = skeleton.GetBoneParentSpaceTransform(b);
                Float3 axis = Float3.Normalize(new Float3(MathF.Sin(b * 1.3f), MathF.Cos(b * 0.7f), 0.5f));
                float angle = 0.6f * MathF.Sin(t * (2f + b * 0.37f) + b);
                Quaternion rotation = Quaternion.AxisAngle(axis, angle);
                Float3 position = reference.Position;
                Float3 scale = reference.Scale;
                if (b == 0)
                {
                    position = new Float3(0f, 1f + 0.03f * MathF.Sin(t * 12f), 1.4f * t);
                    if (spinTurnsPerFrame > 0f)
                        rotation = Quaternion.AxisAngle(Float3.Normalize(new Float3(0.2f, 1f, 0.1f)), f * spinTurnsPerFrame * 2f * MathF.PI);
                }
                if (skeleton.GetBoneID(b).DebugName == "Hand1")
                    scale = Float3.One * (1f + 0.1f * MathF.Sin(t * 5f));
                pose.SetTransform(b, new Transform3D(position, rotation, scale));
            }
            for (int c = 0; c < skeleton.FloatChannelCount; c++)
                pose.SetFloat(c, 0.5f + 0.5f * MathF.Sin(t * (3f + c)));
            poses[f] = pose;
        }
        return new AnimationClip(skeleton, poses, Math.Max(frames - 1, 1) / 30f);
    }

    // The largest distance, over every key frame and bone, between where the two clips put points a
    // shell distance (in model space) out from the bone along each axis. Additive clips are applied to
    // the reference pose.
    private static float MeasureError(AnimationClipBase expected, AnimationClipBase actual)
    {
        Skeleton skeleton = expected.Skeleton;
        var a = new Pose(skeleton);
        var b = new Pose(skeleton);
        var reference = new Pose(skeleton);
        reference.SetToReferencePose();
        var applied = new Pose(skeleton);
        float worst = 0f;
        for (int f = 0; f < expected.FrameCount; f++)
        {
            expected.GetPose(new FrameTime(f, 0f), a);
            actual.GetPose(new FrameTime(f, 0f), b);
            if (expected.IsAdditive)
            {
                Blender.AdditiveBlend(applied, reference, a, 1f);
                a.CopyFrom(applied);
                Blender.AdditiveBlend(applied, reference, b, 1f);
                b.CopyFrom(applied);
            }

            for (int bone = 0; bone < skeleton.BoneCount; bone++)
            {
                Transform3D ta = a.GetModelSpaceTransform(bone);
                Transform3D tb = b.GetModelSpaceTransform(bone);
                float size = (MathF.Abs(ta.Scale.X) + MathF.Abs(ta.Scale.Y) + MathF.Abs(ta.Scale.Z)) / 3f;
                float offset = Shell / size;
                for (int axis = 0; axis < 3; axis++)
                {
                    var v = new Float3(axis == 0 ? offset : 0f, axis == 1 ? offset : 0f, axis == 2 ? offset : 0f);
                    Float3 pa = ta.Position + ta.Rotation * (ta.Scale * v);
                    Float3 pb = tb.Position + tb.Rotation * (tb.Scale * v);
                    worst = MathF.Max(worst, Float3.Distance(pa, pb));
                }
            }
        }
        return worst;
    }

    private static long RawSize(AnimationClipBase clip) => (long)clip.FrameCount * clip.Skeleton.BoneCount * 10 * sizeof(float);

    [Fact]
    public void TheModelSpaceErrorStaysUnderTheThreshold()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton);

        var compressed = new CompressedAnimationClip(source);

        float measured = MeasureError(source, compressed);
        Assert.True(compressed.MaxError <= Threshold, $"reported {compressed.MaxError}");
        Assert.True(measured <= Threshold * 1.01f, $"measured {measured}");
        Assert.Equal(compressed.MaxError, measured, 6);
    }

    [Fact]
    public void AnimatedClipsTakeAFractionOfTheirRawSize()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton);

        var compressed = new CompressedAnimationClip(source);

        Assert.True(compressed.CompressedSizeBytes * 5 < RawSize(source), $"{compressed.CompressedSizeBytes} of {RawSize(source)} bytes");
    }

    [Fact]
    public void ALooserThresholdStoresFewerBytes()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton);

        var tight = new CompressedAnimationClip(source);
        var loose = new CompressedAnimationClip(source, new AnimationCompressionSettings { ErrorThreshold = 0.001f });

        Assert.True(loose.CompressedSizeBytes < tight.CompressedSizeBytes);
        Assert.True(MeasureError(source, loose) <= 0.001f * 1.01f);
    }

    [Fact]
    public void AClipAtTheReferencePoseStoresOnlyTrackKinds()
    {
        Skeleton skeleton = MakeBody("Blink");
        var poses = new Pose[40];
        for (int f = 0; f < poses.Length; f++)
        {
            poses[f] = new Pose(skeleton);
            poses[f].SetToReferencePose();
        }

        var compressed = new CompressedAnimationClip(skeleton, poses, 1f);

        Assert.Equal(skeleton.BoneCount * 3 + 1, compressed.CompressedSizeBytes);
        Assert.Equal(0f, compressed.MaxError);
        var pose = new Pose(skeleton);
        compressed.GetPose(0.5f, pose);
        for (int b = 0; b < skeleton.BoneCount; b++)
            Assert.Equal(skeleton.GetBoneParentSpaceTransform(b).Position, pose.GetTransform(b).Position);
    }

    [Fact]
    public void ABoneHeldAwayFromTheReferencePoseIsStoredOnce()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var held = new Transform3D(new Float3(0.2f, 1f, 0f), Quaternion.AxisAngle(new Float3(0f, 0f, 1f), 0.4f), Float3.One);
        var poses = new Pose[20];
        for (int f = 0; f < poses.Length; f++)
        {
            poses[f] = new Pose(skeleton);
            poses[f].SetToReferencePose();
            poses[f].SetTransform(1, held);
        }

        var compressed = new CompressedAnimationClip(skeleton, poses, 1f);

        // Nine kind bytes, one constant rotation and one constant translation.
        Assert.Equal(9 + 16 + 12, compressed.CompressedSizeBytes);
        var pose = new Pose(skeleton);
        compressed.GetPose(0.3f, pose);
        Assert.Equal(held.Position, pose.GetTransform(1).Position);
        Assert.True(Quaternion.Dot(held.Rotation, pose.GetTransform(1).Rotation) > 0.999999f);
    }

    [Fact]
    public void AFastSpinStaysUnderTheThreshold()
    {
        // A tenth of a turn per frame leaves no component away from zero for a whole segment, so the
        // segments keep all four components of the root rotation.
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton, frames: 50, spinTurnsPerFrame: 0.1f);

        var compressed = new CompressedAnimationClip(source);

        Assert.True(MeasureError(source, compressed) <= Threshold * 1.01f);
    }

    [Fact]
    public void AnAdditiveClipStaysUnderTheThresholdOnTheReferencePose()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip walk = MakeWalk(skeleton, frames: 40);
        var deltas = new Pose[walk.FrameCount];
        var pose = new Pose(skeleton);
        for (int f = 0; f < deltas.Length; f++)
        {
            walk.GetPose(new FrameTime(f, 0f), pose);
            deltas[f] = new Pose(skeleton);
            Blender.MakeAdditive(deltas[f], pose);
        }
        var source = new AnimationClip(skeleton, deltas, walk.Duration, isAdditive: true);

        var compressed = new CompressedAnimationClip(source);

        Assert.True(compressed.IsAdditive);
        Assert.True(MeasureError(source, compressed) <= Threshold * 1.01f);
    }

    [Fact]
    public void FloatChannelsStayWithinTheirPrecision()
    {
        Skeleton skeleton = MakeBody("Smile", "Blink");
        AnimationClip source = MakeWalk(skeleton);

        var compressed = new CompressedAnimationClip(source, new AnimationCompressionSettings { FloatChannelPrecision = 0.001f });

        var a = new Pose(skeleton);
        var b = new Pose(skeleton);
        for (int f = 0; f < source.FrameCount; f++)
        {
            source.GetPose(new FrameTime(f, 0f), a);
            compressed.GetPose(new FrameTime(f, 0f), b);
            for (int c = 0; c < skeleton.FloatChannelCount; c++)
                Assert.True(MathF.Abs(a.GetFloat(c) - b.GetFloat(c)) <= 0.001f, $"frame {f} channel {c}");
        }
    }

    [Fact]
    public void SamplingBetweenKeyFramesInterpolatesAcrossSegments()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton);
        var compressed = new CompressedAnimationClip(source);

        // Frame 15 is the last of the first segment and frame 16 the first of the second.
        var a = new Pose(skeleton);
        var b = new Pose(skeleton);
        source.GetPose(new FrameTime(15, 0.5f), a);
        compressed.GetPose(new FrameTime(15, 0.5f), b);

        for (int bone = 0; bone < skeleton.BoneCount; bone++)
        {
            Assert.True(Float3.Distance(a.GetModelSpaceTransform(bone).Position, b.GetModelSpaceTransform(bone).Position) < Threshold * 2f);
            Assert.True(MathF.Abs(Quaternion.Dot(a.GetTransform(bone).Rotation, b.GetTransform(bone).Rotation)) > 0.99999f);
        }
    }

    [Fact]
    public void ASingleFrameClipPlays()
    {
        Skeleton skeleton = MakeBody();
        AnimationClip source = MakeWalk(skeleton, frames: 1);

        var compressed = new CompressedAnimationClip(source);

        Assert.True(MeasureError(source, compressed) <= Threshold);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void SettingsRejectValuesThatAreNotPositive(float value)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationCompressionSettings { ErrorThreshold = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationCompressionSettings { ShellDistance = value });
        Assert.Throws<ArgumentOutOfRangeException>(() => new AnimationCompressionSettings { FloatChannelPrecision = value });
    }

    [Fact]
    public void ACompressedWalkSurvivesTheBinaryFormat()
    {
        Skeleton skeleton = MakeBody("Smile");
        var compressed = new CompressedAnimationClip(MakeWalk(skeleton));

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            MotionBinary.Write(writer, compressed);
        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        var loaded = Assert.IsType<CompressedAnimationClip>(MotionBinary.ReadClip(reader, skeleton));

        Assert.Equal(compressed.CompressedSizeBytes, loaded.CompressedSizeBytes);
        Assert.Equal(compressed.MaxError, loaded.MaxError);
        Assert.Equal(0f, MeasureError(compressed, loaded));
        var a = new Pose(skeleton);
        var b = new Pose(skeleton);
        compressed.GetPose(0.37f, a);
        loaded.GetPose(0.37f, b);
        Assert.Equal(a.GetFloat(0), b.GetFloat(0));
    }
}
