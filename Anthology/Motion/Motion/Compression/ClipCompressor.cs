// This file is part of the Prowl Game Engine
// Based on the Animation Compression Library (https://github.com/nfrechette/acl), used under its MIT license.
// Copyright (c) 2017 Nicholas Frechette & Animation Compression Library contributors. See THIRD-PARTY-NOTICES.md in the project root.

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion;

/// <summary>
/// Controls compression settings in <see cref="ClipCompressor"/>.
/// </summary>
/// <param name="ErrorThreshold">The largest distance, in model space units, that a point near a bone may move away from where the
/// source clip puts it at any key frame.</param>
/// <param name="ShellDistance">How far from each bone the error is measured, standing in for the skinned vertices the bone moves.</param>
/// <param name="FloatChannelPrecision">The largest difference allowed between a float channel's stored value and the source value at any
/// key frame.</param>
internal record class AnimationCompressionSettings(float ErrorThreshold = 0.0001f, float ShellDistance = 0.03f, float FloatChannelPrecision = 0.0001f)
{
    /// <summary>The settings a clip uses when none are given: 0.1 mm of error, measured 3 cm from each bone, in metres.</summary>
    public static AnimationCompressionSettings Default { get; } = new();
}

// Builds the CompressedTracks of a clip from its uniformly sampled key frames, after the approach of the
// Animation Compression Library (https://github.com/nfrechette/acl):
//
// 1. Parts of a bone that stay at the reference pose are dropped, and parts that barely move are stored
//    once. Both are judged with a rigid shell: a bone's error is measured as far out as its farthest
//    descendant, since that is where a parent's error shows most.
// 2. The other parts become animated tracks, cut into segments. Each track keeps a float range per value
//    over the clip, and an 8 bit range inside it per segment. Rotations drop the component that stays
//    farthest from zero over the segment and rebuild it on decode.
// 3. Each segment then picks a bit rate per track. A first pass finds the lowest rate that keeps each
//    bone's own (local) error under the threshold. A second pass walks the bones parents first, measures
//    the error in model space, where the parents' errors add up, and raises the rate of whichever track
//    in the bone's chain lowers that error most, until it is under the threshold.
internal sealed class ClipCompressor
{
    // The share of the error budget that constant and default parts may use, so that the parts they
    // approximate along a chain leave room for the animated tracks.
    private const float ConstantErrorShare = 0.5f;

    // A rotation keeps all four components in a segment where no component stays at least this far from
    // zero, since rebuilding a small component from the other three loses precision.
    private const float MinDroppedMagnitude = 0.25f;

    // How many raises in a row may fail to lower a bone's error before the search gives up on it.
    private const int MaxStalls = 3;

    // How many times the model space pass may run over a segment.
    private const int MaxObjectPasses = 4;

    private const int MaxSegmentFrames = TrackCodec.SegmentLength * 2 - 1;

    private readonly Skeleton _skeleton;
    private readonly int _boneCount;
    private readonly int _channelCount;
    private readonly int _frameCount;
    private readonly int _segmentCount;
    private readonly bool _isAdditive;
    private readonly float _threshold;
    private readonly float _shell;
    private readonly float _floatPrecision;
    private readonly Transform3D[] _reference;
    private readonly int[] _order;
    private readonly int[] _parents;

    // [frame * boneCount + bone], in the clip's own space with normalized rotations.
    private readonly Transform3D[] _raw;

    // [frame * boneCount + bone], in model space with additive clips applied to the reference pose.
    private readonly Transform3D[] _rawObject;

    // [frame * channelCount + channel].
    private readonly float[] _rawFloats;

    // Per bone, in model space units: the shell distance, widened to reach the farthest descendant's shell.
    private readonly float[] _rigidShell;

    // [frame * boneCount + bone]: the size of a bone's raw model space scale, which turns a model space
    // distance into one in the bone's own space.
    private readonly float[] _objectScale;

    // [frame * boneCount + bone]: the largest component of the raw model space scale of a bone's parent,
    // which turns an error in the parent's space into model space units.
    private readonly float[] _parentScale;

    // The raw transforms with the default and constant parts replaced by what playback will use.
    private readonly Transform3D[] _approx;

    private readonly byte[] _boneKinds;
    private readonly int[] _boneTrack;
    private readonly byte[] _channelKinds;
    private readonly List<Quaternion> _constantRotations = [];
    private readonly List<Float3> _constantVectors = [];
    private readonly List<float> _constantFloats = [];
    private readonly List<Track> _tracks = [];

    // Search state for one segment: [frame in segment * boneCount + bone].
    private readonly Transform3D[] _lossy;
    private readonly Transform3D[] _lossyObject;
    private readonly Transform3D[] _saved = new Transform3D[MaxSegmentFrames];
    private readonly int[] _chain;
    private float _maxError;

    private sealed class Track
    {
        public Track(TrackType type, int target, int part, int frameCount, int segmentCount)
        {
            Type = type;
            Target = target;
            Part = part;
            Values = new float[frameCount * TrackCodec.MaxSlots];
            Dropped = new byte[segmentCount];
            SegmentRanges = new byte[segmentCount * TrackCodec.MaxSlots * 2];
            Levels = new int[segmentCount];
        }

        public TrackType Type { get; }

        // The bone, or the float channel.
        public int Target { get; }

        // 0 for a rotation, 1 for a translation, 2 for a scale, 0 for a float channel.
        public int Part { get; }

        // [frame * MaxSlots + slot]: the values each sample stores, rotations already sign adjusted.
        public float[] Values { get; }

        // Per segment, the dropped rotation component.
        public byte[] Dropped { get; }

        public float[] ClipMin { get; } = new float[TrackCodec.MaxSlots];

        public float[] ClipExtent { get; } = new float[TrackCodec.MaxSlots];

        // [segment * MaxSlots * 2 + slot * 2]: minimum then extent, in 255ths of the clip range.
        public byte[] SegmentRanges { get; }

        public int[] Levels { get; }
    }

    private ClipCompressor(Skeleton skeleton, Transform3D[] frames, float[] floats, int frameCount, bool isAdditive, AnimationCompressionSettings settings)
    {
        _skeleton = skeleton;
        _boneCount = skeleton.BoneCount;
        _channelCount = skeleton.FloatChannelCount;
        _frameCount = frameCount;
        _segmentCount = TrackCodec.SegmentCount(frameCount);
        _isAdditive = isAdditive;
        _threshold = settings.ErrorThreshold;
        _shell = settings.ShellDistance;
        _floatPrecision = settings.FloatChannelPrecision;
        _reference = skeleton._parentSpaceReferencePose;
        _order = skeleton.EvaluationOrder;
        _parents = skeleton.SanitizedParentIndices;
        _rawFloats = floats;

        _raw = new Transform3D[frames.Length];
        for (int i = 0; i < frames.Length; i++)
            _raw[i] = new Transform3D(frames[i].Position, Quaternion.Normalize(frames[i].Rotation), frames[i].Scale);

        _rawObject = new Transform3D[frames.Length];
        for (int f = 0; f < frameCount; f++)
            ComputeObject(_raw, f * _boneCount, _rawObject, f * _boneCount);

        _objectScale = new float[frames.Length];
        _parentScale = new float[frames.Length];
        for (int f = 0; f < frameCount; f++)
        {
            for (int b = 0; b < _boneCount; b++)
            {
                int i = f * _boneCount + b;
                Float3 scale = _rawObject[i].Scale;
                float size = (MathF.Abs(scale.X) + MathF.Abs(scale.Y) + MathF.Abs(scale.Z)) / 3f;
                _objectScale[i] = size > 1e-6f ? size : 1f;
                int p = _parents[b];
                _parentScale[i] = p < 0 ? 1f : MaxComponent(_rawObject[f * _boneCount + p].Scale);
            }
        }

        _rigidShell = new float[_boneCount];
        _approx = new Transform3D[frames.Length];
        _boneKinds = new byte[_boneCount * 3];
        _boneTrack = new int[_boneCount * 3];
        _channelKinds = new byte[_channelCount];
        _lossy = new Transform3D[MaxSegmentFrames * _boneCount];
        _lossyObject = new Transform3D[MaxSegmentFrames * _boneCount];
        _chain = new int[_boneCount];
    }

    /// <summary>Compresses key frames given as flat arrays: transforms by frame then bone, floats by frame then channel.</summary>
    internal static CompressedTracks Compress(Skeleton skeleton, Transform3D[] frames, float[] floats, int frameCount, bool isAdditive, AnimationCompressionSettings settings)
    {
        var compressor = new ClipCompressor(skeleton, frames, floats, frameCount, isAdditive, settings);
        return compressor.Run();
    }

    /// <summary>Runs every stage and packs the result.</summary>
    private CompressedTracks Run()
    {
        ComputeRigidShells();
        ClassifyBones();
        ClassifyChannels();
        foreach (Track track in _tracks)
        {
            PrepareValues(track);
            ComputeRanges(track);
        }

        for (int s = 0; s < _segmentCount; s++)
            SearchSegment(s);

        return Build();
    }

    /// <summary>Finds how far out each bone's error must be measured to cover its descendants.</summary>
    private void ComputeRigidShells()
    {
        // How far each bone gets from its parent in model space, over the clip.
        var maxLength = new float[_boneCount];
        for (int f = 0; f < _frameCount; f++)
        {
            for (int b = 0; b < _boneCount; b++)
            {
                int p = _parents[b];
                if (p >= 0)
                    maxLength[b] = MathF.Max(maxLength[b], Float3.Distance(_rawObject[f * _boneCount + b].Position, _rawObject[f * _boneCount + p].Position));
            }
        }

        Array.Fill(_rigidShell, _shell);
        for (int i = _order.Length - 1; i >= 0; i--)
        {
            int bone = _order[i];
            int parent = _parents[bone];
            if (parent >= 0)
                _rigidShell[parent] = MathF.Max(_rigidShell[parent], maxLength[bone] + _rigidShell[bone]);
        }
    }

    /// <summary>Decides for each part of each bone whether it is default, constant or animated.</summary>
    private void ClassifyBones()
    {
        float budget = _threshold * ConstantErrorShare;
        Span<TrackKind> kinds = stackalloc TrackKind[3];
        Span<float> errors = stackalloc float[3];

        for (int b = 0; b < _boneCount; b++)
        {
            Transform3D first = _raw[b];
            Quaternion defaultRotation = _isAdditive ? Quaternion.Identity : _reference[b].Rotation;
            Float3 defaultPosition = _isAdditive ? Float3.Zero : _reference[b].Position;
            Float3 defaultScale = _isAdditive ? Float3.Zero : _reference[b].Scale;
            Quaternion constantRotation = first.Rotation;
            Float3 constantPosition = MidPoint(b, 1);
            Float3 constantScale = MidPoint(b, 2);

            for (int part = 0; part < 3; part++)
            {
                Transform3D defaults = new(defaultPosition, defaultRotation, defaultScale);
                Transform3D constants = new(constantPosition, constantRotation, constantScale);
                float defaultError = PartError(b, part, defaults, budget);
                if (defaultError <= budget)
                {
                    kinds[part] = TrackKind.Default;
                    errors[part] = defaultError;
                    continue;
                }

                float constantError = PartError(b, part, constants, budget);
                kinds[part] = constantError <= budget ? TrackKind.Constant : TrackKind.Animated;
                errors[part] = constantError;
            }

            // Each part passed on its own; together they must pass too, or the worst one is animated.
            while (true)
            {
                var replacement = new Transform3D(
                    kinds[1] == TrackKind.Default ? defaultPosition : constantPosition,
                    kinds[0] == TrackKind.Default ? defaultRotation : constantRotation,
                    kinds[2] == TrackKind.Default ? defaultScale : constantScale);
                if (CombinedError(b, kinds, replacement, budget) <= budget)
                    break;

                int worst = -1;
                for (int part = 0; part < 3; part++)
                    if (kinds[part] != TrackKind.Animated && (worst < 0 || errors[part] > errors[worst]))
                        worst = part;
                kinds[worst] = TrackKind.Animated;
            }

            for (int part = 0; part < 3; part++)
            {
                int k = b * 3 + part;
                _boneKinds[k] = (byte)kinds[part];
                _boneTrack[k] = -1;
                if (kinds[part] == TrackKind.Constant)
                {
                    if (part == 0)
                        _constantRotations.Add(constantRotation);
                    else
                        _constantVectors.Add(part == 1 ? constantPosition : constantScale);
                }
                else if (kinds[part] == TrackKind.Animated)
                {
                    _boneTrack[k] = _tracks.Count;
                    _tracks.Add(new Track(part == 0 ? TrackType.Rotation : TrackType.Vector, b, part, _frameCount, _segmentCount));
                }
            }

            for (int f = 0; f < _frameCount; f++)
            {
                int i = f * _boneCount + b;
                Transform3D raw = _raw[i];
                _approx[i] = new Transform3D(
                    Pick(kinds[1], raw.Position, defaultPosition, constantPosition),
                    kinds[0] switch
                    {
                        TrackKind.Default => defaultRotation,
                        TrackKind.Constant => constantRotation,
                        _ => raw.Rotation,
                    },
                    Pick(kinds[2], raw.Scale, defaultScale, constantScale));
            }
        }
    }

    /// <summary>Decides for each float channel whether it is default (zero), constant or animated.</summary>
    private void ClassifyChannels()
    {
        for (int c = 0; c < _channelCount; c++)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            for (int f = 0; f < _frameCount; f++)
            {
                float v = _rawFloats[f * _channelCount + c];
                min = MathF.Min(min, v);
                max = MathF.Max(max, v);
            }

            if (MathF.Max(MathF.Abs(min), MathF.Abs(max)) <= _floatPrecision)
            {
                _channelKinds[c] = (byte)TrackKind.Default;
            }
            else if ((max - min) * 0.5f <= _floatPrecision)
            {
                _channelKinds[c] = (byte)TrackKind.Constant;
                _constantFloats.Add((min + max) * 0.5f);
            }
            else
            {
                _channelKinds[c] = (byte)TrackKind.Animated;
                _tracks.Add(new Track(TrackType.Float, c, 0, _frameCount, _segmentCount));
            }
        }
    }

    /// <summary>Fills a track's per frame sample values, choosing each segment's dropped rotation component.</summary>
    private void PrepareValues(Track track)
    {
        float[] values = track.Values;
        if (track.Type == TrackType.Float)
        {
            for (int f = 0; f < _frameCount; f++)
                values[f * TrackCodec.MaxSlots] = _rawFloats[f * _channelCount + track.Target];
            return;
        }

        if (track.Type == TrackType.Vector)
        {
            for (int f = 0; f < _frameCount; f++)
            {
                Transform3D t = _raw[f * _boneCount + track.Target];
                Float3 v = track.Part == 1 ? t.Position : t.Scale;
                values[f * TrackCodec.MaxSlots] = v.X;
                values[f * TrackCodec.MaxSlots + 1] = v.Y;
                values[f * TrackCodec.MaxSlots + 2] = v.Z;
            }
            return;
        }

        Span<float> minAbs = stackalloc float[4];
        for (int s = 0; s < _segmentCount; s++)
        {
            int start = s * TrackCodec.SegmentLength;
            int count = TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);

            minAbs.Fill(float.PositiveInfinity);
            for (int f = start; f < start + count; f++)
            {
                Quaternion q = _raw[f * _boneCount + track.Target].Rotation;
                for (int i = 0; i < 4; i++)
                    minAbs[i] = MathF.Min(minAbs[i], MathF.Abs(TrackCodec.Component(q, i)));
            }

            int dropped = 0;
            for (int i = 1; i < 4; i++)
                if (minAbs[i] > minAbs[dropped])
                    dropped = i;
            if (minAbs[dropped] < MinDroppedMagnitude)
                dropped = TrackCodec.NoDroppedComponent;
            track.Dropped[s] = (byte)dropped;

            Quaternion previous = Quaternion.Identity;
            for (int f = start; f < start + count; f++)
            {
                Quaternion q = _raw[f * _boneCount + track.Target].Rotation;
                int o = f * TrackCodec.MaxSlots;
                if (dropped == TrackCodec.NoDroppedComponent)
                {
                    // Keep neighbours in the same hemisphere so the ranges stay tight.
                    bool flip = f == start ? q.W < 0f : Quaternion.Dot(q, previous) < 0f;
                    if (flip)
                        q = -q;
                    previous = q;
                    values[o] = q.X;
                    values[o + 1] = q.Y;
                    values[o + 2] = q.Z;
                    values[o + 3] = q.W;
                    continue;
                }

                // The dropped component is rebuilt as positive, so flip the rotation to match.
                float sign = TrackCodec.Component(q, dropped) < 0f ? -1f : 1f;
                int slot = 0;
                for (int i = 0; i < 4; i++)
                    if (i != dropped)
                        values[o + slot++] = sign * TrackCodec.Component(q, i);
            }
        }
    }

    /// <summary>Computes a track's clip range per value, then its 8 bit range per segment inside it.</summary>
    private void ComputeRanges(Track track)
    {
        int slots = TrackCodec.SlotCount(track.Type);
        for (int slot = 0; slot < slots; slot++)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            for (int s = 0; s < _segmentCount; s++)
            {
                if (!UsesSlot(track, s, slot))
                    continue;
                int start = s * TrackCodec.SegmentLength;
                int end = start + TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
                for (int f = start; f < end; f++)
                {
                    float v = track.Values[f * TrackCodec.MaxSlots + slot];
                    min = MathF.Min(min, v);
                    max = MathF.Max(max, v);
                }
            }

            if (min > max)
            {
                min = 0f;
                max = 0f;
            }
            track.ClipMin[slot] = min;
            track.ClipExtent[slot] = max - min;
        }

        for (int s = 0; s < _segmentCount; s++)
        {
            int start = s * TrackCodec.SegmentLength;
            int end = start + TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
            for (int slot = 0; slot < slots; slot++)
            {
                if (!UsesSlot(track, s, slot))
                    continue;

                float clipMin = track.ClipMin[slot];
                float clipExtent = track.ClipExtent[slot];
                float uMin = float.PositiveInfinity, uMax = float.NegativeInfinity;
                for (int f = start; f < end; f++)
                {
                    float v = track.Values[f * TrackCodec.MaxSlots + slot];
                    float u = clipExtent > 0f ? (v - clipMin) / clipExtent : 0f;
                    uMin = MathF.Min(uMin, u);
                    uMax = MathF.Max(uMax, u);
                }

                int low = Math.Clamp((int)MathF.Floor(uMin * 255f), 0, 255);
                int high = Math.Clamp((int)MathF.Ceiling(uMax * 255f), 0, 255);
                if (high == low)
                {
                    if (high < 255)
                        high++;
                    else
                        low--;
                }

                int r = (s * TrackCodec.MaxSlots + slot) * 2;
                track.SegmentRanges[r] = (byte)low;
                track.SegmentRanges[r + 1] = (byte)(high - low);
            }
        }
    }

    private static bool UsesSlot(Track track, int segment, int slot)
        => slot < TrackCodec.SampleSlots(track.Type, track.Type == TrackType.Rotation ? track.Dropped[segment] : 0);

    /// <summary>Finds the bit rate of every track in one segment.</summary>
    private void SearchSegment(int s)
    {
        int start = s * TrackCodec.SegmentLength;
        int count = TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
        Array.Copy(_approx, start * _boneCount, _lossy, 0, count * _boneCount);

        foreach (Track track in _tracks)
        {
            track.Levels[s] = 0;
            if (track.Type != TrackType.Float)
                Apply(track, s, 0);
        }

        // Local pass: each bone on its own, with exact parents.
        for (int b = 0; b < _boneCount; b++)
        {
            for (int part = 0; part < 3; part++)
            {
                int t = _boneTrack[b * 3 + part];
                if (t < 0)
                    continue;
                Track track = _tracks[t];
                while (track.Levels[s] < TrackCodec.RawLevel && LocalError(b, s, 1 << part, _threshold) > _threshold)
                    Apply(track, s, ++track.Levels[s]);
            }

            RaiseUntilUnder(b, s, count, local: true);
        }

        // Model space pass: parents first, so each bone sees its ancestors' rates. Raising a parent for a
        // child can move a bone checked earlier, so the pass repeats until nothing changes.
        ComputeLossyObject(count);
        for (int pass = 0; pass < MaxObjectPasses; pass++)
        {
            bool raised = false;
            foreach (int b in _order)
                raised |= RaiseUntilUnder(b, s, count, local: false);
            if (!raised)
                break;
        }

        foreach (int b in _order)
            _maxError = MathF.Max(_maxError, ObjectError(b, s, count, float.PositiveInfinity));

        foreach (Track track in _tracks)
        {
            if (track.Type != TrackType.Float)
                continue;
            while (track.Levels[s] < TrackCodec.RawLevel && FloatError(track, s, track.Levels[s]) > _floatPrecision)
                track.Levels[s]++;
        }
    }

    /// <summary>
    /// Raises bit rates one level at a time until a bone's error is under the threshold, each time picking
    /// the track that lowers the error most: one of the bone's own tracks for its local error, or any track
    /// along its chain of ancestors for its model space error. Returns true if any rate was raised.
    /// </summary>
    private bool RaiseUntilUnder(int bone, int s, int count, bool local)
    {
        float error = local ? LocalError(bone, s, 7, float.PositiveInfinity) : ObjectError(bone, s, count, float.PositiveInfinity);
        bool raised = false;
        int stalls = 0;
        while (error > _threshold)
        {
            float best = float.PositiveInfinity;
            int bestTrack = -1;
            for (int a = bone; a >= 0; a = local ? -1 : _parents[a])
            {
                int chainLength = local ? 0 : BuildChain(a, bone);
                for (int part = 0; part < 3; part++)
                {
                    int t = _boneTrack[a * 3 + part];
                    if (t < 0 || _tracks[t].Levels[s] == TrackCodec.RawLevel)
                        continue;
                    Save(a, count);
                    Apply(_tracks[t], s, _tracks[t].Levels[s] + 1);
                    float candidate = local ? LocalError(bone, s, 7, best) : ChainError(bone, chainLength, s, count, best);
                    Restore(a, count);
                    if (candidate < best)
                    {
                        best = candidate;
                        bestTrack = t;
                    }
                }
            }

            if (bestTrack < 0)
                break;
            Apply(_tracks[bestTrack], s, ++_tracks[bestTrack].Levels[s]);
            if (!local)
                ComputeLossyObject(count);
            raised = true;

            // Rounding can leave the largest error where it was for a step, but an error that more bits
            // keep failing to lower comes from somewhere bits cannot fix.
            stalls = best < error ? 0 : stalls + 1;
            error = best;
            if (stalls >= MaxStalls)
                break;
        }
        return raised;
    }

    /// <summary>Decodes a bone track over a segment at a level into the lossy transforms.</summary>
    private void Apply(Track track, int s, int level)
    {
        int start = s * TrackCodec.SegmentLength;
        int count = TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
        int dropped = track.Type == TrackType.Rotation ? track.Dropped[s] : 0;
        for (int f = 0; f < count; f++)
        {
            int i = f * _boneCount + track.Target;
            Transform3D t = _lossy[i];
            int frame = start + f;
            if (track.Type == TrackType.Rotation)
            {
                Quaternion q = TrackCodec.RebuildRotation(
                    Decoded(track, s, frame, 0, level),
                    Decoded(track, s, frame, 1, level),
                    Decoded(track, s, frame, 2, level),
                    dropped == TrackCodec.NoDroppedComponent ? Decoded(track, s, frame, 3, level) : 0f,
                    dropped);
                _lossy[i] = new Transform3D(t.Position, q, t.Scale);
            }
            else
            {
                var v = new Float3(Decoded(track, s, frame, 0, level), Decoded(track, s, frame, 1, level), Decoded(track, s, frame, 2, level));
                _lossy[i] = track.Part == 1 ? new Transform3D(v, t.Rotation, t.Scale) : new Transform3D(t.Position, t.Rotation, v);
            }
        }
    }

    /// <summary>Quantizes one sample value at a level and decodes it again, exactly as playback will.</summary>
    private static float Decoded(Track track, int s, int frame, int slot, int level)
    {
        int r = (s * TrackCodec.MaxSlots + slot) * 2;
        float segmentMin = TrackCodec.RangeFraction(track.SegmentRanges[r]);
        float segmentExtent = TrackCodec.RangeFraction(track.SegmentRanges[r + 1]);
        uint q = TrackCodec.Quantize(track.Values[frame * TrackCodec.MaxSlots + slot], level, track.ClipMin[slot], track.ClipExtent[slot], segmentMin, segmentExtent);
        return TrackCodec.Dequantize(q, level, track.ClipMin[slot], track.ClipExtent[slot], segmentMin, segmentExtent);
    }

    /// <summary>The largest error of a float track over a segment at a level.</summary>
    private float FloatError(Track track, int s, int level)
    {
        int start = s * TrackCodec.SegmentLength;
        int end = start + TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
        float error = 0f;
        for (int f = start; f < end; f++)
            error = MathF.Max(error, MathF.Abs(Decoded(track, s, f, 0, level) - track.Values[f * TrackCodec.MaxSlots]));
        return error;
    }

    /// <summary>
    /// The largest local error of a bone over a segment, with the parts in <paramref name="mask"/> (1 rotation,
    /// 2 translation, 4 scale) taken from the lossy transforms and the rest exact. Stops early above <paramref name="stopAbove"/>.
    /// </summary>
    private float LocalError(int bone, int s, int mask, float stopAbove)
    {
        int start = s * TrackCodec.SegmentLength;
        int count = TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
        float error = 0f;
        for (int f = 0; f < count; f++)
        {
            Transform3D raw = _raw[(start + f) * _boneCount + bone];
            Transform3D lossy = _lossy[f * _boneCount + bone];
            var mixed = new Transform3D(
                (mask & 2) != 0 ? lossy.Position : raw.Position,
                (mask & 1) != 0 ? lossy.Rotation : raw.Rotation,
                (mask & 4) != 0 ? lossy.Scale : raw.Scale);
            error = MathF.Max(error, LocalVertexError(bone, start + f, raw, mixed));
            if (error > stopAbove)
                break;
        }
        return error;
    }

    /// <summary>The largest model space error of a bone over a segment, from the current lossy model transforms.</summary>
    private float ObjectError(int bone, int s, int count, float stopAbove)
    {
        int start = s * TrackCodec.SegmentLength;
        float error = 0f;
        for (int f = 0; f < count; f++)
        {
            int i = (start + f) * _boneCount + bone;
            error = MathF.Max(error, VertexError(_rawObject[i], _lossyObject[f * _boneCount + bone], _shell / _objectScale[i]));
            if (error > stopAbove)
                break;
        }
        return error;
    }

    /// <summary>Fills the chain buffer with the bones from <paramref name="ancestor"/> down to <paramref name="bone"/> and returns its length.</summary>
    private int BuildChain(int ancestor, int bone)
    {
        int length = 0;
        for (int c = bone; c != ancestor; c = _parents[c])
            _chain[length++] = c;
        _chain[length++] = ancestor;
        Array.Reverse(_chain, 0, length);
        return length;
    }

    /// <summary>
    /// The largest model space error of a bone over a segment, recomputing its transform down the chain
    /// buffer from the lossy local transforms. Stops early above <paramref name="stopAbove"/>.
    /// </summary>
    private float ChainError(int bone, int chainLength, int s, int count, float stopAbove)
    {
        int start = s * TrackCodec.SegmentLength;
        int top = _chain[0];
        int parent = _parents[top];
        float error = 0f;
        for (int f = 0; f < count; f++)
        {
            int row = f * _boneCount;
            Transform3D local = ToErrorSpace(top, _lossy[row + top]);
            Transform3D model = parent < 0 ? local : TransformOps.Combine(_lossyObject[row + parent], local);
            for (int i = 1; i < chainLength; i++)
            {
                int c = _chain[i];
                model = TransformOps.Combine(model, ToErrorSpace(c, _lossy[row + c]));
            }

            int index = (start + f) * _boneCount + bone;
            error = MathF.Max(error, VertexError(_rawObject[index], model, _shell / _objectScale[index]));
            if (error > stopAbove)
                break;
        }
        return error;
    }

    /// <summary>Recomputes the lossy model space transforms of every bone in the segment.</summary>
    private void ComputeLossyObject(int count)
    {
        for (int f = 0; f < count; f++)
            ComputeObject(_lossy, f * _boneCount, _lossyObject, f * _boneCount);
    }

    /// <summary>Computes the model space transforms of one frame from its local transforms.</summary>
    private void ComputeObject(Transform3D[] local, int localRow, Transform3D[] model, int modelRow)
    {
        foreach (int b in _order)
        {
            Transform3D t = ToErrorSpace(b, local[localRow + b]);
            int p = _parents[b];
            model[modelRow + b] = p < 0 ? t : TransformOps.Combine(model[modelRow + p], t);
        }
    }

    private void Save(int bone, int count)
    {
        for (int f = 0; f < count; f++)
            _saved[f] = _lossy[f * _boneCount + bone];
    }

    private void Restore(int bone, int count)
    {
        for (int f = 0; f < count; f++)
            _lossy[f * _boneCount + bone] = _saved[f];
    }

    /// <summary>The largest error of a bone's local transform over the clip with one part replaced.</summary>
    private float PartError(int bone, int part, in Transform3D replacement, float stopAbove)
    {
        float error = 0f;
        for (int f = 0; f < _frameCount; f++)
        {
            Transform3D raw = _raw[f * _boneCount + bone];
            Transform3D replaced = part switch
            {
                0 => new Transform3D(raw.Position, replacement.Rotation, raw.Scale),
                1 => new Transform3D(replacement.Position, raw.Rotation, raw.Scale),
                _ => new Transform3D(raw.Position, raw.Rotation, replacement.Scale),
            };
            error = MathF.Max(error, LocalVertexError(bone, f, raw, replaced));
            if (error > stopAbove)
                break;
        }
        return error;
    }

    /// <summary>The largest error of a bone's local transform over the clip with every non animated part replaced.</summary>
    private float CombinedError(int bone, ReadOnlySpan<TrackKind> kinds, in Transform3D replacement, float stopAbove)
    {
        float error = 0f;
        for (int f = 0; f < _frameCount; f++)
        {
            Transform3D raw = _raw[f * _boneCount + bone];
            var replaced = new Transform3D(
                kinds[1] == TrackKind.Animated ? raw.Position : replacement.Position,
                kinds[0] == TrackKind.Animated ? raw.Rotation : replacement.Rotation,
                kinds[2] == TrackKind.Animated ? raw.Scale : replacement.Scale);
            error = MathF.Max(error, LocalVertexError(bone, f, raw, replaced));
            if (error > stopAbove)
                break;
        }
        return error;
    }

    /// <summary>The centre of the bounds of a bone's translation (part 1) or scale (part 2) over the clip.</summary>
    private Float3 MidPoint(int bone, int part)
    {
        Float3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        for (int f = 0; f < _frameCount; f++)
        {
            Transform3D t = _raw[f * _boneCount + bone];
            Float3 v = part == 1 ? t.Position : t.Scale;
            min = new Float3(MathF.Min(min.X, v.X), MathF.Min(min.Y, v.Y), MathF.Min(min.Z, v.Z));
            max = new Float3(MathF.Max(max.X, v.X), MathF.Max(max.Y, v.Y), MathF.Max(max.Z, v.Z));
        }
        return (min + max) * 0.5f;
    }

    private static Float3 Pick(TrackKind kind, Float3 raw, Float3 defaultValue, Float3 constant) => kind switch
    {
        TrackKind.Default => defaultValue,
        TrackKind.Constant => constant,
        _ => raw,
    };

    /// <summary>
    /// The transform the error is measured on: the clip's own transform, or for an additive clip its delta
    /// applied to the reference pose the way <see cref="Blender"/> applies it.
    /// </summary>
    private Transform3D ToErrorSpace(int bone, in Transform3D t)
    {
        if (!_isAdditive)
            return t;
        Transform3D reference = _reference[bone];
        return new Transform3D(reference.Position + t.Position, reference.Rotation * t.Rotation, reference.Scale + t.Scale);
    }

    /// <summary>
    /// The error, in model space units, of a bone's local transform at a frame: measured at the bone's rigid
    /// shell in its own space, then scaled up by its parent's model space scale.
    /// </summary>
    private float LocalVertexError(int bone, int frame, in Transform3D raw, in Transform3D lossy)
    {
        int i = frame * _boneCount + bone;
        return VertexError(ToErrorSpace(bone, raw), ToErrorSpace(bone, lossy), _rigidShell[bone] / _objectScale[i]) * _parentScale[i];
    }

    private static float MaxComponent(Float3 v) => MathF.Max(MathF.Abs(v.X), MathF.Max(MathF.Abs(v.Y), MathF.Abs(v.Z)));

    /// <summary>
    /// The largest distance between where two transforms put three points <paramref name="distance"/> out
    /// along each axis of the space they transform from.
    /// </summary>
    private static float VertexError(in Transform3D a, in Transform3D b, float distance)
    {
        float error = 0f;
        for (int axis = 0; axis < 3; axis++)
        {
            var v = new Float3(axis == 0 ? distance : 0f, axis == 1 ? distance : 0f, axis == 2 ? distance : 0f);
            Float3 pa = a.Position + a.Rotation * (a.Scale * v);
            Float3 pb = b.Position + b.Rotation * (b.Scale * v);
            error = MathF.Max(error, Float3.Distance(pa, pb));
        }
        return error;
    }

    /// <summary>Packs the chosen kinds, constants, ranges, bit rates and samples into the clip's track data.</summary>
    private CompressedTracks Build()
    {
        int trackCount = _tracks.Count;
        var clipRanges = new List<float>();
        foreach (Track track in _tracks)
        {
            int slots = TrackCodec.SlotCount(track.Type);
            for (int slot = 0; slot < slots; slot++)
                clipRanges.Add(track.ClipMin[slot]);
            for (int slot = 0; slot < slots; slot++)
                clipRanges.Add(track.ClipExtent[slot]);
        }

        var levels = new byte[_segmentCount * trackCount];
        var ranges = new List<byte>();
        var writer = new BitWriter();
        for (int s = 0; s < _segmentCount; s++)
        {
            for (int t = 0; t < trackCount; t++)
            {
                Track track = _tracks[t];
                int dropped = track.Type == TrackType.Rotation ? track.Dropped[s] : 0;
                levels[s * trackCount + t] = TrackCodec.PackLevel(track.Levels[s], dropped);
                int slots = TrackCodec.SlotCount(track.Type);
                for (int i = 0; i < slots * 2; i++)
                    ranges.Add(track.SegmentRanges[s * TrackCodec.MaxSlots * 2 + i]);
            }

            int start = s * TrackCodec.SegmentLength;
            int end = start + TrackCodec.SegmentFrames(s, _segmentCount, _frameCount);
            for (int f = start; f < end; f++)
            {
                foreach (Track track in _tracks)
                {
                    int level = track.Levels[s];
                    int bits = TrackCodec.BitsOf(level);
                    int sampleSlots = TrackCodec.SampleSlots(track.Type, track.Type == TrackType.Rotation ? track.Dropped[s] : 0);
                    for (int slot = 0; slot < sampleSlots; slot++)
                    {
                        int r = (s * TrackCodec.MaxSlots + slot) * 2;
                        uint q = TrackCodec.Quantize(
                            track.Values[f * TrackCodec.MaxSlots + slot],
                            level,
                            track.ClipMin[slot],
                            track.ClipExtent[slot],
                            TrackCodec.RangeFraction(track.SegmentRanges[r]),
                            TrackCodec.RangeFraction(track.SegmentRanges[r + 1]));
                        writer.Write(q, bits);
                    }
                }
            }
        }

        if (writer.BitPosition > int.MaxValue)
            throw new NotSupportedException("The clip is too large to compress.");

        return new CompressedTracks(
            _skeleton,
            _frameCount,
            _isAdditive,
            _boneKinds,
            _constantRotations.ToArray(),
            _constantVectors.ToArray(),
            _channelKinds,
            _constantFloats.ToArray(),
            clipRanges.ToArray(),
            levels,
            ranges.ToArray(),
            writer.ToArray(),
            _maxError);
    }
}
