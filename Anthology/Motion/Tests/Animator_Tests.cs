using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion.Tests;

/// <summary>The animators: the simple clip animator and the graph animator, cross fades and what they push to the engine.</summary>
public class Animator_Tests
{
    private sealed class Player : SimpleAnimator
    {
        public Player(Skeleton skeleton) : base(skeleton) { }
        protected override void ApplyBoneTransform(int boneIndex, in Transform3D localTransform) { }
    }

    // A stand-in engine: records the local transform pushed to each bone.
    private sealed class RecordingSimpleAnimator : SimpleAnimator
    {
        public readonly Transform3D[] Bones;

        public RecordingSimpleAnimator(Skeleton skeleton, Avatar? avatar = null) : base(skeleton, avatar)
            => Bones = new Transform3D[skeleton.BoneCount];

        protected override void ApplyBoneTransform(int boneIndex, in Transform3D localTransform) => Bones[boneIndex] = localTransform;
    }

    private sealed class RecordingGraphAnimator : GraphAnimator
    {
        public readonly Transform3D[] Bones;
        public RecordingGraphAnimator(AnimationGraph graph, Skeleton skeleton) : base(graph, skeleton)
            => Bones = new Transform3D[skeleton.BoneCount];
        protected override void ApplyBoneTransform(int boneIndex, in Transform3D localTransform) => Bones[boneIndex] = localTransform;
    }

    private sealed class Recorder : SimpleAnimator
    {
        public Transform3D[]? SecondaryBones;
        public Recorder(Skeleton skeleton) : base(skeleton) { }
        protected override void ApplyBoneTransform(int boneIndex, in Transform3D localTransform) { }
        protected override void ApplySecondaryBoneTransform(int secondaryIndex, Skeleton skeleton, int boneIndex, in Transform3D localTransform)
        {
            SecondaryBones ??= new Transform3D[skeleton.BoneCount];
            SecondaryBones[boneIndex] = localTransform;
        }
    }

    private static Pose Ref(Skeleton skeleton)
    {
        var p = new Pose(skeleton); p.SetToReferencePose();
        return p;
    }

    [Fact]
    public void SimpleAnimator_InertializeEasesToTheNewClipWithoutPopping()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new RecordingSimpleAnimator(skeleton);
        animator.Play(TestClips.Const(skeleton, 0f));
        for (int i = 0; i < 3; i++)
            animator.Update(1f / 60f);

        animator.Inertialize(TestClips.Const(skeleton, 10f), normalizedStartTime: 0f, blendSeconds: 0.25f);
        float last = 0f;
        for (int i = 0; i < 20; i++)
        {
            animator.Update(1f / 60f);
            float z = animator.Bones[0].Position.Z;
            Assert.True(z - last < 2f, $"bone 0 jumped from {last:N2} to {z:N2}");
            last = z;
        }

        Assert.Equal(10f, last, 3);
    }

    [Fact]
    public void SimpleAnimator_FirstInertializeCarriesTheOldRootSpeedOn()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new Player(skeleton);
        animator.Play(TestClips.Ramp(skeleton, rootTravel: 1f));
        for (int i = 0; i < 3; i++)
            animator.Update(0.05f);

        animator.Inertialize(TestClips.Ramp(skeleton, rootTravel: 4f), normalizedStartTime: 0f, blendSeconds: 0.5f);
        animator.Update(0.05f);

        Assert.Equal(0.05, (double)animator.RootMotionDelta.Position.Z, 3);
    }

    [Fact]
    public void SimpleAnimator_PlayCutsAnInertialBlendShort()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new RecordingSimpleAnimator(skeleton);
        animator.Play(TestClips.Const(skeleton, 0f));
        for (int i = 0; i < 3; i++)
            animator.Update(1f / 60f);
        animator.Inertialize(TestClips.Const(skeleton, 10f), normalizedStartTime: 0f, blendSeconds: 1f);
        for (int i = 0; i < 3; i++)
            animator.Update(1f / 60f);

        animator.Play(TestClips.Const(skeleton, 5f));
        animator.Update(1f / 60f);

        Assert.Equal(5f, animator.Bones[0].Position.Z, 3);
    }

    [Fact]
    public void SimpleAnimator_InertializeBeforeTheFirstUpdate_ShowsTheNewClip()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new RecordingSimpleAnimator(skeleton);
        animator.Play(TestClips.Const(skeleton, 0f));
        animator.Inertialize(TestClips.Const(skeleton, 10f), normalizedStartTime: 0f, blendSeconds: 0.5f);

        animator.Update(1f / 60f);

        Assert.Equal(10f, animator.Bones[0].Position.Z, 3);
    }

    [Fact]
    public void CrossFade_DuringACrossFade_BlendsFromTheCurrentMix()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var player = new Player(skeleton);
        player.Play(TestClips.Const(skeleton, 0f));
        player.Update(0.1f);
        player.CrossFade(TestClips.Const(skeleton, 10f), fadeDuration: 1f);
        for (int i = 0; i < 9; i++)
            player.Update(0.1f);
        float before = player.Pose.GetTransform(0).Position.Z;

        player.CrossFade(TestClips.Const(skeleton, 0f), fadeDuration: 1f);
        player.Update(0.1f);
        float after = player.Pose.GetTransform(0).Position.Z;

        Assert.Equal(9.0, (double)before, 2);
        Assert.InRange(after, 8.5f, 9.5f);
    }

    [Fact]
    public void NegativeSpeed_PlaysRootMotionBackward()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var player = new Player(skeleton) { Speed = -1f };
        player.Play(TestClips.Ramp(skeleton, rootTravel: 1f));

        for (int i = 0; i < 5; i++)
        {
            player.Update(0.1f);
            Assert.Equal(-0.1, (double)player.RootMotionDelta.Position.Z, 3);
        }
    }

    [Fact]
    public void Secondaries_FollowTheDestinationClipDuringACrossFade()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        Skeleton weaponA = TestSkeletons.MakeChain();
        Skeleton weaponB = TestSkeletons.MakeChain();
        var clipA = new AnimationClip(skeleton, new[] { TestClips.At(skeleton, 0f), TestClips.At(skeleton, 0f) }, 1f, secondaryClips: new[] { TestClips.Const(weaponA, 1f) });
        var clipB = new AnimationClip(skeleton, new[] { TestClips.At(skeleton, 0f), TestClips.At(skeleton, 0f) }, 1f, secondaryClips: new[] { TestClips.Const(weaponB, 2f) });
        var player = new Player(skeleton);

        player.Play(clipA);
        player.Update(0.1f);
        player.CrossFade(clipB, fadeDuration: 1f);
        player.Update(0.1f);

        Assert.Same(clipB, player.CurrentClip);
        Assert.Same(weaponB, Assert.Single(player.SecondarySkeletons));
    }

    [Fact]
    public void SimpleAnimator_PushesPlayedClipToBones()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new RecordingSimpleAnimator(skeleton);
        animator.Play(TestClips.Const(skeleton, 7f));
        animator.Update(0.1f);

        Assert.Equal(7.0, (double)animator.Bones[0].Position.Z, 3);
    }

    [Fact]
    public void SimpleAnimator_CrossFadeBlendsToTarget()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var animator = new RecordingSimpleAnimator(skeleton);
        animator.Play(TestClips.Const(skeleton, 0f));
        animator.Update(0.016f);

        animator.CrossFade(TestClips.Const(skeleton, 10f), fadeDuration: 0.2f);
        animator.Update(0.1f); // halfway through the fade
        Assert.InRange(animator.Bones[0].Position.Z, 1f, 9f);

        for (int i = 0; i < 4; i++)
            animator.Update(0.1f); // finish the fade
        Assert.Equal(10.0, (double)animator.Bones[0].Position.Z, 2);
    }

    [Fact]
    public void GraphAnimator_DrivesGraphAndPushesPose()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var graph = new AnimationGraph();
        int clip = graph.AddClip(TestClips.Const(skeleton, 3f));
        graph.SetRoot(clip);

        var animator = new RecordingGraphAnimator(graph, skeleton);
        animator.Update(0.016f);

        Assert.Equal(3.0, (double)animator.Bones[0].Position.Z, 3);
    }

    [Fact]
    public void SimpleAnimator_SamplesAndPushesSecondaryPose()
    {
        Skeleton primary = TestSkeletons.MakeChain();
        Skeleton weapon = TestSkeletons.MakeChain(); // a distinct secondary skeleton

        AnimationClip weaponClip = TestClips.Const(weapon, 99f);
        AnimationClip mainClip = new AnimationClip(primary, new[] { Ref(primary), Ref(primary) }, 1f, secondaryClips: new[] { weaponClip });

        var animator = new Recorder(primary);
        animator.Play(mainClip);
        animator.Update(0.016f);

        Assert.Single(animator.SecondarySkeletons);
        Assert.NotNull(animator.SecondaryBones);
        Assert.Equal(99.0, (double)animator.SecondaryBones![0].Position.Z, 3);
    }

    [Fact]
    public void SimpleAnimator_NaNDeltaTime_DoesNotBreakTheCrossFade()
    {
        Skeleton skeleton = TestSkeletons.MakeChain();
        var player = new Player(skeleton);
        player.Play(TestClips.Const(skeleton, 0f));
        player.Update(0.1f);
        player.CrossFade(TestClips.Const(skeleton, 2f), fadeDuration: 0.5f);
        player.Update(0.1f);
        player.Update(float.NaN);
        for (int i = 0; i < 10; i++)
            player.Update(0.1f);

        Assert.False(player.IsCrossFading);
        Assert.Equal(2.0, (double)player.Pose.GetTransform(0).Position.Z, 3);
    }
}
