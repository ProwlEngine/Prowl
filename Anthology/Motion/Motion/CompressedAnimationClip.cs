using System.Collections.Generic;
using System.IO;

using Prowl.Vector.Spatial;

namespace Prowl.Motion;

/// <summary>
/// A clip stored in a fraction of the memory of an <see cref="AnimationClip"/>, within an error bound.
/// Parts of a bone that match the reference pose are dropped, parts that do not move are stored once, and
/// the rest are cut into segments of 16 frames whose samples use as few bits as the error bound allows.
/// The bound is checked in model space, so errors that build up along a chain of bones count.
/// </summary>
public sealed class CompressedAnimationClip : AnimationClipBase
{
    private readonly CompressedTracks _tracks;
    private readonly int _boneCount;

    /// <summary>Compresses a clip from at least one key frame pose, sampled at a uniform rate.</summary>
    /// <param name="skeleton">The skeleton the key frames are posed on.</param>
    /// <param name="keyFrames">One pose per frame. Each must have the skeleton's bone count.</param>
    /// <param name="durationSeconds">The clip length in seconds.</param>
    /// <param name="isAdditive">True if the poses store additive deltas rather than full poses.</param>
    /// <param name="rootMotion">The root motion track, or <c>null</c> for none.</param>
    /// <param name="syncTrack">The sync track, or <c>null</c> for a single event default.</param>
    /// <param name="events">The clip's events, or <c>null</c> for none.</param>
    /// <param name="secondaryClips">Clips driving other skeletons alongside this one, or <c>null</c> for none.</param>
    /// <exception cref="ArgumentException">A key frame does not match the skeleton bone count.</exception>
    public CompressedAnimationClip(
        Skeleton skeleton,
        IReadOnlyList<Pose> keyFrames,
        float durationSeconds,
        bool isAdditive = false,
        RootMotion? rootMotion = null,
        SyncTrack? syncTrack = null,
        IReadOnlyList<AnimationEvent>? events = null,
        IReadOnlyList<AnimationClipBase>? secondaryClips = null)
        : base(skeleton, AnimationClip.CountFrames(keyFrames), durationSeconds, isAdditive, rootMotion, syncTrack, events, secondaryClips)
    {
        _boneCount = skeleton.BoneCount;
        int channels = skeleton.FloatChannelCount;
        var frames = new Transform3D[FrameCount * _boneCount];
        var floats = new float[FrameCount * channels];
        for (int f = 0; f < FrameCount; f++)
        {
            Pose pose = keyFrames[f];
            if (pose.BoneCount != _boneCount)
                throw new ArgumentException("Every key frame must match the skeleton bone count.", nameof(keyFrames));
            for (int b = 0; b < _boneCount; b++)
                frames[f * _boneCount + b] = pose.GetTransform(b);
            for (int c = 0; c < channels && c < pose.FloatChannelCount; c++)
                floats[f * channels + c] = pose.GetFloat(c);
        }

        _tracks = ClipCompressor.Compress(skeleton, frames, floats, FrameCount, isAdditive, AnimationCompressionSettings.Default);
    }

    /// <summary>Compresses an uncompressed clip, keeping its root motion, sync track, events and secondary clips.</summary>
    /// <param name="source">The clip to compress.</param>
    public CompressedAnimationClip(AnimationClip source)
        : this(source, null)
    {
    }

    /// <summary>Compresses an uncompressed clip, keeping its root motion, sync track, events and secondary clips.</summary>
    /// <param name="source">The clip to compress.</param>
    /// <param name="settings">Compression settings.</param>
    internal CompressedAnimationClip(AnimationClip source, AnimationCompressionSettings? settings)
        : base(source.Skeleton, source.FrameCount, source.Duration, source.IsAdditive, source.RootMotion, source.SyncTrack, source.Events, source.SecondaryClips)
    {
        _boneCount = source.Skeleton.BoneCount;
        int channels = source.Skeleton.FloatChannelCount;
        var frames = new Transform3D[FrameCount * _boneCount];
        var floats = new float[FrameCount * channels];
        for (int f = 0; f < FrameCount; f++)
        {
            for (int b = 0; b < _boneCount; b++)
                frames[f * _boneCount + b] = source.GetKeyFrameTransform(f, b);
            for (int c = 0; c < channels; c++)
                floats[f * channels + c] = source.GetKeyFrameFloat(f, c);
        }

        _tracks = ClipCompressor.Compress(source.Skeleton, frames, floats, FrameCount, IsAdditive, settings ?? AnimationCompressionSettings.Default);
    }

    // Reads back a clip written by MotionBinary, keeping the compressed data as it was.
    internal CompressedAnimationClip(
        BinaryReader reader,
        Skeleton skeleton,
        int frameCount,
        float durationSeconds,
        bool isAdditive,
        RootMotion? rootMotion,
        SyncTrack? syncTrack,
        IReadOnlyList<AnimationEvent>? events,
        IReadOnlyList<AnimationClipBase>? secondaryClips)
        : base(skeleton, frameCount, durationSeconds, isAdditive, rootMotion, syncTrack, events, secondaryClips)
    {
        _boneCount = skeleton.BoneCount;
        _tracks = CompressedTracks.Read(reader, skeleton, frameCount, isAdditive);
    }

    /// <summary>
    /// The bytes the compressed track data takes: the bit stream, the ranges and bit rates of its segments,
    /// and the constants. Object overhead is not counted.
    /// </summary>
    internal long CompressedSizeBytes => _tracks.SizeBytes;

    /// <summary>
    /// The largest error measured at a key frame when the clip was compressed: how far, in model space
    /// units, a point <see cref="AnimationCompressionSettings.ShellDistance"/> from a bone moved away from
    /// where the source clip put it.
    /// </summary>
    internal float MaxError => _tracks.MaxError;

    /// <summary>Writes the compressed track data in the layout the reading constructor expects.</summary>
    internal void WriteTracks(BinaryWriter writer) => _tracks.Write(writer);

    /// <inheritdoc/>
    public override void GetPose(FrameTime frameTime, Pose result, SkeletonMapping? mapping)
    {
        ValidateTarget(result, mapping);

        int i0 = Math.Clamp(frameTime.FrameIndex, 0, FrameCount - 1);
        float frac = frameTime.Percentage;
        bool single = i0 >= FrameCount - 1 || !(frac > 0f);
        CompressedTracks.Cursor first = _tracks.Locate(i0);
        CompressedTracks.Cursor second = single ? first : _tracks.Locate(i0 + 1);

        if (mapping is null)
        {
            _tracks.SamplePose(result._local, result._floats, first, second, frac, single);
        }
        else
        {
            IReadOnlyList<Transform3D> reference = result.Skeleton.ParentSpaceReferencePose;
            for (int b = 0; b < result.BoneCount; b++)
            {
                int source = mapping.GetSourceBone(b);
                result.WriteLocal(b, source == Skeleton.InvalidIndex ? reference[b] : _tracks.SampleBone(source, first, second, frac, single));
            }

            for (int channel = 0; channel < result.FloatChannelCount; channel++)
            {
                int source = mapping.GetSourceFloatChannel(channel);
                result.WriteFloat(channel, source == Skeleton.InvalidIndex ? 0f : _tracks.SampleFloat(source, first, second, frac, single));
            }
        }

        result.FinishWrite(IsAdditive ? PoseState.AdditivePose : PoseState.Pose);
    }
}
