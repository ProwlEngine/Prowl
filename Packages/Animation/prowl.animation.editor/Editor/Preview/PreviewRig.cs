// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Prowl.Runtime;
using Prowl.Vector;

using MotionAvatar = Prowl.Motion.Avatar;
using MotionClip = Prowl.Motion.AnimationClipBase;
using MotionPose = Prowl.Motion.Pose;
using MotionSkeleton = Prowl.Motion.Skeleton;

namespace Prowl.Editor.GUI;

/// <summary>
/// The rig of a <see cref="PreviewRenderer"/>'s subject, when it has an animator. Sampling by hand rather than
/// ticking the animator is what lets a preview scrub outside play mode.
/// </summary>
public sealed class PreviewRig
{
    private static readonly ConditionalWeakTable<PreviewRenderer, PreviewRig> s_rigs = [];

    private readonly PreviewRenderer _preview;
    private GameObject? _boundTo;
    private AnimatorBinding? _binding;
    private MotionPose? _pose;
    private MotionAvatar? _avatar;
    private readonly List<AnimationClip> _clips = [];

    private PreviewRig(PreviewRenderer preview) => _preview = preview;

    /// <summary>The rig of the preview's current subject, bound again whenever the subject is replaced.</summary>
    public static PreviewRig For(PreviewRenderer preview)
    {
        PreviewRig rig = s_rigs.GetValue(preview, p => new PreviewRig(p));
        rig.Sync();
        return rig;
    }

    /// <summary>The clips the subject's animator can play, empty when it has none.</summary>
    public IReadOnlyList<AnimationClip> Clips => _clips;

    /// <summary>The rig the subject is bound to, or null when it has none.</summary>
    public MotionSkeleton? Skeleton => _pose?.Skeleton;

    /// <summary>True when the subject carries an animator with clips or a rig this preview can pose.</summary>
    public bool CanAnimate => (_binding != null && _pose != null) || (_boundTo.IsValid() && _clips.Count > 0);

    /// <summary>The subject this rig is bound to, to tell when the preview was set up again.</summary>
    public GameObject? Subject => _boundTo;

    /// <summary>
    /// Poses the subject at a point through a clip, from 0 at its first frame to 1 at its last. A null clip
    /// puts it in the reference pose.
    /// </summary>
    public void PoseAt(AnimationClip? clip, float normalizedTime)
    {
        float clampedNorm = Math.Clamp(normalizedTime, 0f, 1f);

        if (_binding != null && _pose != null)
        {
            MotionClip? runtime = clip.IsValid() ? clip!.GetClip(_avatar) : null;
            if (runtime == null) _pose.SetToReferencePose(false);
            else runtime.GetPose(clampedNorm, _pose);

            for (int b = 0; b < _pose.BoneCount; b++)
                _binding.ApplyBone(b, _pose.GetTransform(b));
            for (int c = 0; c < _pose.FloatChannelCount; c++)
                _binding.ApplyChannel(c, _pose.GetFloat(c));
        }

        if (_boundTo.IsValid() && clip.IsValid() && clip!.HasPropertyTracks)
        {
            var propBinding = new AnimationClipBinding(_boundTo!, clip);
            propBinding.Sample(clampedNorm * clip.Duration);
        }
    }

    /// <summary>
    /// Where a bone lands in the preview image, as a fraction across and down it. False when the rig
    /// does not have that bone, or when it sits behind the camera.
    /// </summary>
    public bool TryProjectBone(int boneIndex, out Float2 normalized)
    {
        normalized = default;
        Transform? bone = _binding?.BoneTransform(boneIndex);
        return bone != null && _preview.TryProject(bone.Position, out normalized);
    }

    private void Sync()
    {
        GameObject? subject = _preview.Subject;
        if (ReferenceEquals(subject, _boundTo)) return;

        _boundTo = subject;
        _binding = null;
        _pose = null;
        _avatar = null;
        _clips.Clear();
        if (subject.IsNotValid()) return;

        Animator? animator = FindAnimator(subject!);
        if (animator.IsNotValid()) return;

        foreach (AnimationClip clip in animator!.Clips)
            if (clip.IsValid()) _clips.Add(clip);

        Avatar? avatar = animator.Avatar;
        if (avatar.IsNotValid() || avatar!.Skeleton == null) return;

        _avatar = avatar.Runtime;
        _pose = new MotionPose(avatar.Skeleton);
        _binding = new AnimatorBinding(animator.Transform, avatar.Skeleton);
    }

    private static Animator? FindAnimator(GameObject go)
    {
        Animator? own = go.GetComponent<Animator>();
        if (own.IsValid()) return own;

        foreach (GameObject child in go.Children)
            if (FindAnimator(child) is { } found) return found;
        return null;
    }
}
