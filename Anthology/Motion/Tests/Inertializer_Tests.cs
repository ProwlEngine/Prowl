using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion.Tests;

/// <summary>The inertializer: carrying a jump in pose off smoothly over time.</summary>
public class Inertializer_Tests
{
    private const float Step = 1f / 60f;

    private static Skeleton Rig() => TestSkeletons.MakeChain();

    private static Pose Turned(Skeleton skeleton, float degrees)
    {
        var pose = new Pose(skeleton);
        pose.SetToReferencePose();
        pose.SetTransform(1, new Transform3D(
            pose.GetTransform(1).Position,
            Quaternion.AxisAngle(new Float3(0f, 0f, 1f), degrees * MathF.PI / 180f),
            Float3.One));
        return pose;
    }

    private static float AngleDeg(Quaternion a, Quaternion b)
        => 2f * MathF.Acos(Math.Clamp(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(a), Quaternion.Normalize(b))), 0f, 1f)) * 180f / MathF.PI;

    // Feeds a still pose, jumps to another, and returns the output angle over time.
    private static (Inertializer Blender, Pose Result) Settled(Skeleton skeleton, Pose start, int frames = 4)
    {
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);
        for (int i = 0; i < frames; i++)
            blender.Apply(start, result, Step);
        return (blender, result);
    }

    [Fact]
    public void WithoutAJump_ThePoseComesThroughUntouched()
    {
        Skeleton skeleton = Rig();
        Pose source = Turned(skeleton, 30f);
        (Inertializer blender, Pose result) = Settled(skeleton, source);

        Assert.False(blender.IsBlending);
        Assert.Equal(0f, AngleDeg(source.GetTransform(1).Rotation, result.GetTransform(1).Rotation), 4);
    }

    // The first frame after the jump must still show the old pose, or the transition pops.
    [Fact]
    public void TheFirstFrameAfterAJump_StaysOnTheOldPose()
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, -20f);
        (Inertializer blender, Pose result) = Settled(skeleton, old);

        blender.Begin(0.3f);
        blender.Apply(jumped, result, 0f);

        Assert.Equal(40f, AngleDeg(Quaternion.Identity, result.GetTransform(1).Rotation), 1);
    }

    [Fact]
    public void TheGapIsGoneWhenTheBlendEnds()
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, -20f);
        (Inertializer blender, Pose result) = Settled(skeleton, old);

        blender.Begin(0.25f);
        for (int i = 0; i < 16; i++)
            blender.Apply(jumped, result, Step);

        Assert.False(blender.IsBlending);
        Assert.Equal(0f, AngleDeg(jumped.GetTransform(1).Rotation, result.GetTransform(1).Rotation), 3);
    }

    // The point over a cross fade: the 60 degree gap is never taken in one frame, the motion eases in
    // and out instead of running at a constant rate, and it never swings past the target.
    [Fact]
    public void TheOutputEasesAcrossTheJumpWithoutOvershooting()
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, -20f);
        (Inertializer blender, Pose result) = Settled(skeleton, old);

        blender.Begin(0.3f);
        var offsets = new List<float>();
        for (int i = 0; i < 20; i++)
        {
            blender.Apply(jumped, result, Step);
            offsets.Add(AngleDeg(jumped.GetTransform(1).Rotation, result.GetTransform(1).Rotation));
        }

        var steps = new List<float>();
        for (int i = 1; i < offsets.Count; i++)
        {
            Assert.True(offsets[i] <= offsets[i - 1] + 1e-3f, $"the gap grew at step {i}");
            steps.Add(offsets[i - 1] - offsets[i]);
        }

        Assert.True(steps[0] < 60f * 0.15f, $"first step took {steps[0]:N2} of the 60 degree gap");
        Assert.True(steps.Max() > steps[0] * 1.5f, "the blend never accelerates, so it is not easing in");
        for (int i = 1; i < steps.Count; i++)
            Assert.True(MathF.Abs(steps[i] - steps[i - 1]) < 3f, $"step {i} changed speed by {MathF.Abs(steps[i] - steps[i - 1]):N2} degrees per frame");
    }

    // A gap that is already closing should not be dragged backwards: velocity carries through.
    [Fact]
    public void AGapAlreadyClosing_KeepsItsDirection()
    {
        Skeleton skeleton = Rig();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);

        for (int i = 0; i < 6; i++)
            blender.Apply(Turned(skeleton, 30f - i * 5f), result, Step);

        Pose target = Turned(skeleton, 0f);
        blender.Begin(0.4f);
        float first = AngleDeg(Quaternion.Identity, result.GetTransform(1).Rotation);
        blender.Apply(target, result, Step);
        float second = AngleDeg(Quaternion.Identity, result.GetTransform(1).Rotation);

        Assert.True(second < first, $"the gap grew from {first:N2} to {second:N2}");
    }

    // The new pose moves as well: across the jump the output keeps close to the old velocity rather than adding
    // the new one to it.
    [Fact]
    public void TheNewPosesVelocityIsNotAddedToTheOldOne()
    {
        var skeleton = OneBone();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);

        // Moving at 1 m/s, then jumping to a pose that starts where the old motion arrives but moves at 3 m/s.
        float z = 0f;
        for (int i = 0; i < 6; i++, z += Step)
            blender.Apply(At(skeleton, z), result, Step);
        float before = result.GetTransform(0).Position.Z;

        blender.Begin(0.3f);
        for (int i = 0; i < 2; i++, z += 3f * Step)
        {
            blender.Apply(At(skeleton, z), result, Step);
            float now = result.GetTransform(0).Position.Z;
            Assert.InRange((now - before) / Step, 0.9f, 1.6f);
            before = now;
        }
    }

    // Velocity moving away from the new pose is kept, not dropped to zero at the jump.
    [Fact]
    public void VelocityAwayFromTheNewPose_CarriesThrough()
    {
        var skeleton = OneBone();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);

        // Moving at 2 m/s, then jumping to a still pose just behind where the old motion arrives.
        float z = 0f;
        for (int i = 0; i < 6; i++, z += 2f * Step)
            blender.Apply(At(skeleton, z), result, Step);

        Pose behind = At(skeleton, z - 0.01f);
        blender.Begin(0.3f);
        blender.Apply(behind, result, Step);
        float before = result.GetTransform(0).Position.Z;
        blender.Apply(behind, result, Step);
        float speed = (result.GetTransform(0).Position.Z - before) / Step;

        Assert.InRange(speed, 1.2f, 2.1f);
    }

    // With no gap in position, a gap in velocity still blends, rather than the motion stopping dead.
    [Fact]
    public void VelocityWithNoGapInPosition_CarriesThrough()
    {
        var skeleton = OneBone();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);

        for (int i = 0; i < 6; i++)
            blender.Apply(At(skeleton, i * Step), result, Step);
        float before = result.GetTransform(0).Position.Z;

        // The new pose stands still exactly where the old motion arrives.
        Pose still = At(skeleton, 6 * Step);
        blender.Begin(0.3f);
        blender.Apply(still, result, Step);
        blender.Apply(still, result, Step);
        float speed = (result.GetTransform(0).Position.Z - before) / (2f * Step);

        Assert.InRange(speed, 0.7f, 1.1f);
    }

    // Root motion keeps the old speed through a jump, moves to the new one without a jump, and makes up the distance
    // the old speed lost, so after the blend the root is where the new motion alone puts it.
    [Fact]
    public void RootMotionSpeedEasesAcrossTheJump()
    {
        var blender = new Inertializer(OneBone());
        Transform3D Move(float speed) => new(new Float3(0f, 0f, speed * Step), Quaternion.Identity, Float3.One);

        for (int i = 0; i < 4; i++)
            blender.ApplyRootMotion(Move(1f), Step);

        blender.Begin(0.3f);
        var speeds = new List<float>();
        for (int i = 0; i < 30; i++)
            speeds.Add(blender.ApplyRootMotion(Move(3f), Step).Position.Z / Step);

        Assert.InRange(speeds[0], 0.99f, 1.01f);
        for (int i = 1; i < speeds.Count; i++)
            Assert.True(MathF.Abs(speeds[i] - speeds[i - 1]) < 1f, $"speed jumped at step {i}");
        Assert.Equal(3f, speeds[^1], 3);

        // Once the blend is over, the root has covered exactly what the new motion did since the jump.
        float distance = 0f;
        foreach (float speed in speeds)
            distance += speed * Step;
        Assert.Equal(3f * Step * speeds.Count, distance, 3);
    }

    // A foot planted in both the old and the new motion: the root moves forward and the foot moves back by as much in
    // the pose, so it stays put in the world. Across a jump between motions of different speeds, the root's offset and
    // the pose's offset must cancel, or the foot slides by the speed gap times the blend time.
    [Theory]
    [InlineData(3f, 0f)]
    [InlineData(0f, 3f)]
    [InlineData(2f, 0.5f)]
    public void APlantedFootDoesNotSlideAcrossAJump(float oldSpeed, float newSpeed)
    {
        Skeleton skeleton = OneBone();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);
        Transform3D Move(float speed) => new(new Float3(0f, 0f, speed * Step), Quaternion.Identity, Float3.One);

        // The world foot is at z = 1 in both motions; only the root's speed differs.
        float root = 0f, oldRoot = 0f, newRoot = 0f;
        float WorldFoot() => root + result.GetTransform(0).Position.Z;
        for (int i = 0; i < 4; i++)
        {
            oldRoot += oldSpeed * Step;
            root += blender.ApplyRootMotion(Move(oldSpeed), Step).Position.Z;
            blender.Apply(At(skeleton, 1f - oldRoot), result, Step);
        }
        float planted = WorldFoot();

        blender.Begin(0.3f);
        newRoot = oldRoot;
        float furthest = 0f;
        for (int i = 0; i < 40; i++)
        {
            newRoot += newSpeed * Step;
            root += blender.ApplyRootMotion(Move(newSpeed), Step).Position.Z;
            blender.Apply(At(skeleton, 1f - newRoot), result, Step);
            furthest = MathF.Max(furthest, MathF.Abs(WorldFoot() - planted));
        }

        Assert.True(furthest < 0.01f, $"the foot slid {furthest:F3} m");
    }

    private static Skeleton OneBone() => new(
        new[] { new StringID("Root") },
        new[] { Skeleton.InvalidIndex },
        new[] { Transform3D.Identity });

    private static Pose At(Skeleton skeleton, float z)
    {
        var pose = new Pose(skeleton);
        pose.SetTransform(0, new Transform3D(new Float3(0f, 0f, z), Quaternion.Identity, Float3.One));
        return pose;
    }

    [Theory]
    [InlineData(1f / 30f)]
    [InlineData(1f / 144f)]
    public void TheBlendTakesTheSameWallClockTimeAtAnyFrameRate(float step)
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, 0f);
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);
        for (int i = 0; i < 4; i++)
            blender.Apply(old, result, step);

        blender.Begin(0.25f);
        float elapsed = 0f;
        while (blender.IsBlending && elapsed < 1f)
        {
            blender.Apply(jumped, result, step);
            elapsed += step;
        }

        // Plus the frame after the jump, over which the new pose's velocity is measured.
        Assert.InRange(elapsed, 0.25f - step * 0.5f, 0.25f + step * 2.5f);
    }

    [Fact]
    public void PositionsAndFloatChannelsBlendToo()
    {
        var skeleton = new Skeleton(
            new[] { new StringID("Root") },
            new[] { Skeleton.InvalidIndex },
            new[] { Transform3D.Identity },
            -1,
            new[] { new StringID("Smile") });

        Pose Frame(float z, float smile)
        {
            var pose = new Pose(skeleton);
            pose.SetTransform(0, new Transform3D(new Float3(0f, 0f, z), Quaternion.Identity, Float3.One));
            pose.SetFloat(0, smile);
            return pose;
        }

        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);
        Pose old = Frame(2f, 80f);
        for (int i = 0; i < 4; i++)
            blender.Apply(old, result, Step);

        Pose jumped = Frame(0f, 0f);
        blender.Begin(0.25f);
        blender.Apply(jumped, result, Step);

        Assert.InRange(result.GetTransform(0).Position.Z, 1.5f, 2f);
        Assert.InRange(result.GetFloat(0), 60f, 80f);

        for (int i = 0; i < 20; i++)
            blender.Apply(jumped, result, Step);

        Assert.Equal(0f, result.GetTransform(0).Position.Z, 3);
        Assert.Equal(0f, result.GetFloat(0), 3);
    }

    [Fact]
    public void BeginningWithoutHistory_ShowsTheTargetStraightAway()
    {
        Skeleton skeleton = Rig();
        var blender = new Inertializer(skeleton);
        var result = new Pose(skeleton);
        Pose target = Turned(skeleton, 25f);

        blender.Begin(0.3f);
        blender.Apply(target, result, Step);

        Assert.Equal(25f, AngleDeg(Quaternion.Identity, result.GetTransform(1).Rotation), 2);
    }

    [Fact]
    public void ResetDropsARunningBlend()
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, 0f);
        (Inertializer blender, Pose result) = Settled(skeleton, old);
        blender.Begin(0.3f);

        blender.Reset();
        blender.Apply(jumped, result, Step);

        Assert.False(blender.IsBlending);
        Assert.Equal(0f, AngleDeg(Quaternion.Identity, result.GetTransform(1).Rotation), 3);
    }

    [Fact]
    public void ARunningBlendDoesNotAllocate()
    {
        Skeleton skeleton = Rig();
        Pose old = Turned(skeleton, 40f);
        Pose jumped = Turned(skeleton, 0f);
        (Inertializer blender, Pose result) = Settled(skeleton, old);
        blender.Begin(10f);
        blender.Apply(jumped, result, Step);

        // The lowest of several rounds, so the runtime warming up in the background does not count.
        long lowest = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++)
                blender.Apply(jumped, result, Step);
            lowest = Math.Min(lowest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, lowest);
    }

    [Fact]
    public void Inertializer_TakesOneJumpAsOneJump()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var inertializer = new Inertializer(skeleton);
        var output = new Pose(skeleton);

        int fired = 0;
        for (int frame = 0; frame < 20; frame++)
        {
            Pose target = TestClips.At(skeleton, frame < 5 ? 0f : 1f);
            if (inertializer.DetectJump(target, 0.1f, 0.1f))
            {
                fired++;
                inertializer.Begin(0.5f);
            }
            inertializer.Apply(target, output, 1f / 60f);
        }

        Assert.Equal(1, fired);
    }
}
