// This file is part of the Prowl Game Engine
// Based on the Animation Compression Library (https://github.com/nfrechette/acl), used under its MIT license.
// Copyright (c) 2017 Nicholas Frechette & Animation Compression Library contributors. See THIRD-PARTY-NOTICES.md in the project root.

using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion;

// The immutable track data of a CompressedAnimationClip: which parts are default, constant or animated,
// the constants, and the segmented bit stream of the animated tracks. Decoding keeps no state, so one
// instance serves any number of threads.
//
// The data lives in two blocks, stored the same way in memory and in a stream so a clip loads with two
// bulk reads:
// - a float block: the clip ranges of every track, then the constant rotations (X, Y, Z, W), the constant
//   translations and scales (X, Y, Z) and the constant floats;
// - a byte block: the bone kinds, the channel kinds, the packed level of every segment and track, the
//   segment ranges and the bit stream, followed in memory by 8 bytes of padding.
internal sealed class CompressedTracks
{
    // A frame's place in the bit stream, found once per sampled frame and shared by every track.
    internal readonly struct Cursor
    {
        internal Cursor(int segment, int frameBit)
        {
            Segment = segment;
            FrameBit = frameBit;
        }

        internal int Segment { get; }

        // The bit where the frame's samples start.
        internal int FrameBit { get; }
    }

    // Padding after the bit stream, so every read can fetch 8 bytes wherever it starts.
    private const int Padding = 8;

    // [type << 8 | packed level]: the bits one sample of a track of that type takes, or 0 when the packed
    // level is not valid for the type.
    private static readonly byte[] s_sampleBits = BuildSampleBits();

    private readonly int _boneCount;
    private readonly int _channelCount;
    private readonly int _segmentCount;
    private readonly int _trackCount;

    // The float block, see the class comment.
    private readonly float[] _floats;
    private readonly int _clipRangeLength;
    private readonly int _rotationCount;
    private readonly int _vectorCount;
    private readonly int _floatCount;

    // The byte block, see the class comment. The bone kinds are at 0, [bone * 3 + part]: part 0 is the
    // rotation, 1 the translation, 2 the scale. The channel kinds follow them.
    private readonly byte[] _bytes;

    // Where the segment levels start in _bytes, [segment * trackCount + track]: the level and dropped
    // rotation component, see TrackCodec.PackLevel.
    private readonly int _levelsStart;

    // Where the segment ranges start in _bytes, [segment * stride + _trackRangeStart[track] + slot * 2]:
    // the minimum then the extent, in 255ths.
    private readonly int _rangesStart;
    private readonly int _segmentRangeStride;

    // Where the bit stream starts in _bytes, and its length without the padding.
    private readonly int _dataStart;
    private readonly int _dataLength;

    // Matches the bone kinds: the index of the constant or of the animated track, unused for a default part.
    private readonly int[] _boneSlots;
    private readonly int[] _channelSlots;

    private readonly TrackType[] _trackTypes;
    private readonly int[] _trackSlots;

    // Per track, where its ranges start: SlotCount minimums then SlotCount extents in the clip ranges, and
    // the same offset within a segment's ranges.
    private readonly int[] _trackRangeStart;

    // [segment * 2]: the bit where the segment starts, then the bits each of its frames takes.
    private readonly int[] _segmentBits;

    // [segment * trackCount + track]: where the track's values start within a frame. Built on first use, as
    // only sampling bone by bone needs it.
    private int[]? _trackBitOffset;

    // Per bone, the default and constant parts; the animated parts are overwritten when sampling.
    private readonly Transform3D[] _basePose;

    // Per channel, the default or constant value; animated channels are overwritten when sampling.
    private readonly float[] _baseFloats;

    // Per track, what it writes: the bone of a rotation, bone * 2 + (0 for translation, 1 for scale) of a
    // vector, or the channel of a float.
    private readonly int[] _trackTargets;

    /// <summary>Takes the track data a compressor produced, checks it against the skeleton and works out where every sample lies.</summary>
    internal CompressedTracks(
        Skeleton skeleton,
        int frameCount,
        bool isAdditive,
        byte[] boneKinds,
        Quaternion[] constantRotations,
        Float3[] constantVectors,
        byte[] channelKinds,
        float[] constantFloats,
        float[] clipRanges,
        byte[] segmentLevels,
        byte[] segmentRanges,
        byte[] data,
        float maxError)
        : this(skeleton, frameCount, isAdditive, maxError,
            PackFloats(clipRanges, constantRotations, constantVectors, constantFloats),
            clipRanges.Length, constantRotations.Length, constantVectors.Length, constantFloats.Length,
            PackBytes(boneKinds, channelKinds, segmentLevels, segmentRanges, data),
            boneKinds.Length, channelKinds.Length, segmentLevels.Length, segmentRanges.Length, data.Length)
    {
    }

    /// <summary>Takes the two data blocks, checks them against the skeleton and works out where every sample lies.</summary>
    private CompressedTracks(
        Skeleton skeleton,
        int frameCount,
        bool isAdditive,
        float maxError,
        float[] floats,
        int clipRangeLength,
        int rotationCount,
        int vectorCount,
        int floatCount,
        byte[] bytes,
        int boneKindLength,
        int channelKindLength,
        int levelsLength,
        int rangesLength,
        int dataLength)
    {
        _boneCount = skeleton.BoneCount;
        _channelCount = skeleton.FloatChannelCount;
        _segmentCount = TrackCodec.SegmentCount(frameCount);
        _floats = floats;
        _clipRangeLength = clipRangeLength;
        _rotationCount = rotationCount;
        _vectorCount = vectorCount;
        _floatCount = floatCount;
        _bytes = bytes;
        _levelsStart = boneKindLength + channelKindLength;
        _rangesStart = _levelsStart + levelsLength;
        _dataStart = _rangesStart + rangesLength;
        _dataLength = dataLength;
        MaxError = maxError;

        if (boneKindLength != _boneCount * 3 || channelKindLength != _channelCount)
            throw new InvalidDataException("The compressed tracks do not match the skeleton.");

        ReadOnlySpan<byte> boneKinds = bytes.AsSpan(0, boneKindLength);
        ReadOnlySpan<byte> channelKinds = bytes.AsSpan(boneKindLength, channelKindLength);

        // Count the tracks first, so their tables are allocated once at their final size.
        int trackCount = 0;
        foreach (byte kind in boneKinds)
            trackCount += kind == (byte)TrackKind.Animated ? 1 : 0;
        foreach (byte kind in channelKinds)
            trackCount += kind == (byte)TrackKind.Animated ? 1 : 0;

        _trackCount = trackCount;
        _trackTypes = new TrackType[trackCount];
        _trackTargets = new int[trackCount];
        _trackSlots = new int[trackCount];
        _trackRangeStart = new int[trackCount];

        _boneSlots = new int[boneKindLength];
        int rotations = 0, vectors = 0, track = 0;
        for (int i = 0; i < boneKinds.Length; i++)
        {
            bool isRotation = i % 3 == 0;
            switch ((TrackKind)boneKinds[i])
            {
                case TrackKind.Default:
                    _boneSlots[i] = -1;
                    break;
                case TrackKind.Constant:
                    _boneSlots[i] = isRotation ? rotations++ : vectors++;
                    break;
                case TrackKind.Animated:
                    _boneSlots[i] = track;
                    _trackTypes[track] = isRotation ? TrackType.Rotation : TrackType.Vector;
                    _trackTargets[track] = isRotation ? i / 3 : (i / 3) * 2 + (i % 3 - 1);
                    track++;
                    break;
                default:
                    throw new InvalidDataException("Unknown compressed track kind.");
            }
        }

        _channelSlots = new int[channelKindLength];
        int constantFloats = 0;
        for (int c = 0; c < channelKinds.Length; c++)
        {
            switch ((TrackKind)channelKinds[c])
            {
                case TrackKind.Default:
                    _channelSlots[c] = -1;
                    break;
                case TrackKind.Constant:
                    _channelSlots[c] = constantFloats++;
                    break;
                case TrackKind.Animated:
                    _channelSlots[c] = track;
                    _trackTypes[track] = TrackType.Float;
                    _trackTargets[track] = c;
                    track++;
                    break;
                default:
                    throw new InvalidDataException("Unknown compressed track kind.");
            }
        }

        if (rotations != rotationCount || vectors != vectorCount || constantFloats != floatCount)
            throw new InvalidDataException("The compressed constants do not match the track kinds.");

        int rangeLength = 0;
        for (int t = 0; t < trackCount; t++)
        {
            int slots = TrackCodec.SlotCount(_trackTypes[t]);
            _trackSlots[t] = slots;
            _trackRangeStart[t] = rangeLength;
            rangeLength += slots * 2;
        }
        _segmentRangeStride = rangeLength;

        if (clipRangeLength != rangeLength
            || levelsLength != (long)_segmentCount * trackCount
            || rangesLength != (long)_segmentCount * _segmentRangeStride)
            throw new InvalidDataException("The compressed segment data does not match the tracks.");

        _segmentBits = LocateSegments(frameCount, out long totalBits);
        if (dataLength < (totalBits + 7) >> 3)
            throw new InvalidDataException("The compressed bit stream is shorter than its tracks need.");

        // The constants follow the clip ranges in the float block.
        ReadOnlySpan<float> constants = floats.AsSpan(clipRangeLength);
        ReadOnlySpan<float> constantVectors = constants.Slice(rotationCount * 4);
        ReadOnlySpan<float> constantFloatValues = constantVectors.Slice(vectorCount * 3);
        Transform3D[] reference = skeleton._parentSpaceReferencePose;
        _basePose = new Transform3D[_boneCount];
        for (int bone = 0; bone < _boneCount; bone++)
        {
            Transform3D pose = reference[bone];
            if (isAdditive)
                pose = new Transform3D(Float3.Zero, Quaternion.Identity, Float3.Zero);

            int k = bone * 3;
            if ((TrackKind)boneKinds[k] == TrackKind.Constant)
            {
                ReadOnlySpan<float> q = constants.Slice(_boneSlots[k] * 4, 4);
                pose.Rotation = new Quaternion(q[0], q[1], q[2], q[3]);
            }
            if ((TrackKind)boneKinds[k + 1] == TrackKind.Constant)
            {
                ReadOnlySpan<float> v = constantVectors.Slice(_boneSlots[k + 1] * 3, 3);
                pose.Position = new Float3(v[0], v[1], v[2]);
            }
            if ((TrackKind)boneKinds[k + 2] == TrackKind.Constant)
            {
                ReadOnlySpan<float> v = constantVectors.Slice(_boneSlots[k + 2] * 3, 3);
                pose.Scale = new Float3(v[0], v[1], v[2]);
            }
            _basePose[bone] = pose;
        }

        _baseFloats = new float[_channelCount];
        for (int c = 0; c < _channelCount; c++)
            _baseFloats[c] = (TrackKind)channelKinds[c] == TrackKind.Constant ? constantFloatValues[_channelSlots[c]] : 0f;
    }

    // The largest error measured at a key frame when the clip was compressed, in model space units.
    internal float MaxError { get; }

    // The bytes the track data takes: kinds, constants, ranges, bit rates and the bit stream.
    internal long SizeBytes => _bytes.Length - Padding + _floats.Length * 4L;

    /// <summary>
    /// Works out where each segment starts in the bit stream and how many bits each of its frames takes,
    /// checking every packed level on the way.
    /// </summary>
    private int[] LocateSegments(int frameCount, out long totalBits)
    {
        var segmentBits = new int[_segmentCount * 2];
        ref byte row = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), _levelsStart);

        // A row of levels is read in whole vectors, so a row near the end of the byte block takes the scalar
        // path not to read past it. Each 16 bit lane of the vector sum gains at most 256 per vector, so rows
        // of 256 vectors or more take it too.
        int chunks = (_trackCount + 15) >> 4;
        byte[]? masks = Vector128.IsHardwareAccelerated && _trackCount >= 16 && chunks < 256 ? BuildLaneMasks(chunks) : null;
        int vectorRowLimit = _bytes.Length - chunks * 16;

        long bit = 0;
        for (int s = 0; s < _segmentCount; s++)
        {
            bool invalid;
            int frameBits = masks is not null && _levelsStart + s * _trackCount <= vectorRowLimit
                ? VectorFrameBits(ref row, masks, chunks, out invalid)
                : ScalarFrameBits(ref row, out invalid);
            if (invalid)
                throw new InvalidDataException("A compressed segment has an invalid bit rate.");

            segmentBits[s * 2] = (int)bit;
            segmentBits[s * 2 + 1] = frameBits;
            bit += (long)frameBits * TrackCodec.SegmentFrames(s, _segmentCount, frameCount);
            if (bit > int.MaxValue)
                throw new InvalidDataException("The compressed clip is too large.");
            row = ref Unsafe.Add(ref row, _trackCount);
        }
        totalBits = bit;
        return segmentBits;
    }

    /// <summary>Sums the bits a frame takes from a row of packed levels, one track at a time.</summary>
    private int ScalarFrameBits(ref byte row, out bool invalid)
    {
        ref byte sampleBits = ref MemoryMarshal.GetArrayDataReference(s_sampleBits);
        ref TrackType types = ref MemoryMarshal.GetArrayDataReference(_trackTypes);
        int frameBits = 0;
        int zero = 0;
        for (int t = 0; t < _trackCount; t++)
        {
            // The index is at most 2 << 8 | 255, within the table.
            int bits = Unsafe.Add(ref sampleBits, (int)Unsafe.Add(ref types, t) << 8 | Unsafe.Add(ref row, t));
            frameBits += bits;
            zero |= bits - 1;
        }
        invalid = zero < 0;
        return frameBits;
    }

    /// <summary>
    /// Builds three lane masks of <paramref name="chunks"/> vectors each, for <see cref="VectorFrameBits"/>:
    /// the lanes of a track, the lanes of a rotation track, and the lanes of a track with 3 or 4 values.
    /// </summary>
    private byte[] BuildLaneMasks(int chunks)
    {
        int width = chunks * 16;
        var masks = new byte[width * 3];
        for (int t = 0; t < _trackCount; t++)
        {
            TrackType type = _trackTypes[t];
            masks[t] = 0xFF;
            masks[width + t] = type == TrackType.Rotation ? (byte)0xFF : (byte)0;
            masks[width * 2 + t] = type != TrackType.Float ? (byte)0xFF : (byte)0;
        }
        return masks;
    }

    /// <summary>
    /// Sums the bits a frame takes from a row of packed levels, 16 tracks at a time, giving the same result
    /// as <see cref="ScalarFrameBits"/>. The row must be followed by enough bytes to fill its last vector.
    /// </summary>
    private static int VectorFrameBits(ref byte row, byte[] masks, int chunks, out bool invalid)
    {
        int width = chunks * 16;
        ref byte track = ref MemoryMarshal.GetArrayDataReference(masks);
        ref byte rotation = ref Unsafe.Add(ref track, width);
        ref byte threeOrMore = ref Unsafe.Add(ref track, width * 2);

        Vector128<byte> rawLevel = Vector128.Create((byte)TrackCodec.RawLevel);
        Vector128<byte> noDropped = Vector128.Create((byte)TrackCodec.NoDroppedComponent);
        Vector128<ushort> sum = Vector128<ushort>.Zero;
        Vector128<byte> bad = Vector128<byte>.Zero;
        for (int c = 0; c < width; c += 16)
        {
            Vector128<byte> packed = Vector128.LoadUnsafe(ref row, (nuint)c);
            Vector128<byte> isTrack = Vector128.LoadUnsafe(ref track, (nuint)c);
            Vector128<byte> isRotation = Vector128.LoadUnsafe(ref rotation, (nuint)c);
            Vector128<byte> hasThree = Vector128.LoadUnsafe(ref threeOrMore, (nuint)c);

            Vector128<byte> level = packed & Vector128.Create((byte)31);
            Vector128<byte> dropped = Vector128.ShiftRightLogical(packed, 5);

            // A level past the raw level, or a dropped component a rotation cannot have or another type
            // should not have.
            Vector128<byte> wrongDropped = Vector128.ConditionalSelect(isRotation,
                Vector128.GreaterThan(dropped, noDropped),
                ~Vector128.Equals(dropped, Vector128<byte>.Zero));
            bad |= isTrack & (Vector128.GreaterThan(level, rawLevel) | wrongDropped);

            // TrackCodec.BitsOf, times TrackCodec.SampleSlots: 1 value, 3, or 4 for a rotation that keeps all.
            Vector128<byte> bits = level + Vector128<byte>.One + (Vector128.Equals(level, rawLevel) & Vector128.Create((byte)8));
            Vector128<byte> keepsAll = isRotation & Vector128.Equals(dropped, noDropped);
            Vector128<byte> sample = (bits + ((bits + bits) & hasThree) + (bits & keepsAll)) & isTrack;

            (Vector128<ushort> lower, Vector128<ushort> upper) = Vector128.Widen(sample);
            sum += lower + upper;
        }

        invalid = bad != Vector128<byte>.Zero;
        (Vector128<uint> sumLower, Vector128<uint> sumUpper) = Vector128.Widen(sum);
        return (int)Vector128.Sum(sumLower + sumUpper);
    }

    /// <summary>Where each track's values start within a frame of each segment, built on first use.</summary>
    private int[] TrackBitOffsets
    {
        get
        {
            int[]? offsets = Volatile.Read(ref _trackBitOffset);
            if (offsets is not null)
                return offsets;

            offsets = new int[_segmentCount * _trackCount];
            for (int s = 0; s < _segmentCount; s++)
            {
                int frameBits = 0;
                for (int t = 0; t < _trackCount; t++)
                {
                    int key = s * _trackCount + t;
                    offsets[key] = frameBits;
                    frameBits += s_sampleBits[(int)_trackTypes[t] << 8 | _bytes[_levelsStart + key]];
                }
            }
            return Interlocked.CompareExchange(ref _trackBitOffset, offsets, null) ?? offsets;
        }
    }

    /// <summary>Finds where a frame's samples start in the bit stream.</summary>
    internal Cursor Locate(int frame)
    {
        int segment = TrackCodec.SegmentOf(frame, _segmentCount);
        int inSegment = frame - segment * TrackCodec.SegmentLength;
        return new Cursor(segment, _segmentBits[segment * 2] + inSegment * _segmentBits[segment * 2 + 1]);
    }

    /// <summary>
    /// Samples every bone and float channel between two located frames, blending them by <paramref name="t"/>
    /// like <see cref="SampleBone"/>, or at the first frame alone when <paramref name="single"/> is set.
    /// Walks the animated tracks in stream order, so it is much faster than sampling bone by bone.
    /// </summary>
    internal void SamplePose(Span<Transform3D> local, Span<float> floats, in Cursor first, in Cursor second, float t, bool single)
    {
        // The parts that are default or constant never change, so start from them and overwrite the rest.
        _basePose.AsSpan().CopyTo(local);
        if (floats.Length <= _channelCount)
        {
            _baseFloats.AsSpan(0, floats.Length).CopyTo(floats);
        }
        else
        {
            _baseFloats.AsSpan().CopyTo(floats);
            floats.Slice(_channelCount).Clear();
        }

        bool sameSegment = single || second.Segment == first.Segment;
        int levelA = first.Segment * _trackCount;
        int levelB = second.Segment * _trackCount;
        int rangeA = first.Segment * _segmentRangeStride;
        int rangeB = second.Segment * _segmentRangeStride;
        int bitA = first.FrameBit;
        int bitB = second.FrameBit;
        int clip = 0;

        ref byte levels = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), _levelsStart);
        ref int slotCounts = ref MemoryMarshal.GetArrayDataReference(_trackSlots);
        ref TrackType types = ref MemoryMarshal.GetArrayDataReference(_trackTypes);
        ref int targets = ref MemoryMarshal.GetArrayDataReference(_trackTargets);

        for (int track = 0; track < _trackCount; track++)
        {
            TrackType type = Unsafe.Add(ref types, track);
            int slots = Unsafe.Add(ref slotCounts, track);
            byte packedA = Unsafe.Add(ref levels, levelA + track);
            byte packedB = packedA;
            Sample a, b = default;
            if (single)
            {
                ReadOne(packedA, type, slots, clip, rangeA, ref bitA, out a);
            }
            else if (sameSegment)
            {
                ReadTwo(packedA, type, slots, clip, rangeA, ref bitA, ref bitB, out a, out b);
            }
            else
            {
                packedB = Unsafe.Add(ref levels, levelB + track);
                ReadOne(packedA, type, slots, clip, rangeA, ref bitA, out a);
                ReadOne(packedB, type, slots, clip, rangeB, ref bitB, out b);
            }

            clip += slots * 2;
            rangeA += slots * 2;
            rangeB += slots * 2;

            int target = Unsafe.Add(ref targets, track);
            switch (type)
            {
                case TrackType.Rotation:
                {
                    Quaternion qa = TrackCodec.RebuildRotation(a.A, a.B, a.C, a.D, TrackCodec.DroppedOf(packedA));
                    local[target].Rotation = single
                        ? qa
                        : Quaternion.Nlerp(qa, TrackCodec.RebuildRotation(b.A, b.B, b.C, b.D, TrackCodec.DroppedOf(packedB)), t);
                    break;
                }
                case TrackType.Vector:
                {
                    var va = new Float3(a.A, a.B, a.C);
                    Float3 v = single ? va : Maths.Lerp(va, new Float3(b.A, b.B, b.C), t);
                    ref Transform3D transform = ref local[target >> 1];
                    if ((target & 1) == 0)
                        transform.Position = v;
                    else
                        transform.Scale = v;
                    break;
                }
                default:
                    if (target < floats.Length)
                        floats[target] = single ? a.A : a.A + (b.A - a.A) * t;
                    break;
            }
        }
    }

    /// <summary>
    /// Samples a bone's parent space transform between two located frames, blending them by
    /// <paramref name="t"/> like <see cref="Transform3D.Lerp"/>, or at the first frame alone when
    /// <paramref name="single"/> is set.
    /// </summary>
    internal Transform3D SampleBone(int bone, in Cursor first, in Cursor second, float t, bool single)
    {
        int k = bone * 3;
        Transform3D result = _basePose[bone];

        if ((TrackKind)_bytes[k] == TrackKind.Animated)
            result.Rotation = SampleRotation(_boneSlots[k], first, second, t, single);
        if ((TrackKind)_bytes[k + 1] == TrackKind.Animated)
            result.Position = SampleVector(_boneSlots[k + 1], first, second, t, single);
        if ((TrackKind)_bytes[k + 2] == TrackKind.Animated)
            result.Scale = SampleVector(_boneSlots[k + 2], first, second, t, single);

        return result;
    }

    /// <summary>Samples a float channel between two located frames, or at the first alone when <paramref name="single"/> is set.</summary>
    internal float SampleFloat(int channel, in Cursor first, in Cursor second, float t, bool single)
    {
        if ((TrackKind)_bytes[_boneCount * 3 + channel] != TrackKind.Animated)
            return _baseFloats[channel];

        ReadTrack(_channelSlots[channel], first, second, single, out Sample a, out Sample b, out _, out _);
        return single ? a.A : a.A + (b.A - a.A) * t;
    }

    /// <summary>Samples a rotation track between two located frames, or at the first alone.</summary>
    private Quaternion SampleRotation(int track, in Cursor first, in Cursor second, float t, bool single)
    {
        ReadTrack(track, first, second, single, out Sample a, out Sample b, out byte packedA, out byte packedB);
        Quaternion qa = TrackCodec.RebuildRotation(a.A, a.B, a.C, a.D, TrackCodec.DroppedOf(packedA));
        if (single)
            return qa;
        return Quaternion.Nlerp(qa, TrackCodec.RebuildRotation(b.A, b.B, b.C, b.D, TrackCodec.DroppedOf(packedB)), t);
    }

    /// <summary>Samples a translation or scale track between two located frames, or at the first alone.</summary>
    private Float3 SampleVector(int track, in Cursor first, in Cursor second, float t, bool single)
    {
        ReadTrack(track, first, second, single, out Sample a, out Sample b, out _, out _);
        var va = new Float3(a.A, a.B, a.C);
        if (single)
            return va;
        return Maths.Lerp(va, new Float3(b.A, b.B, b.C), t);
    }

    /// <summary>Reads one track's samples at two located frames (only the first when <paramref name="single"/> is set).</summary>
    private void ReadTrack(int track, in Cursor first, in Cursor second, bool single, out Sample a, out Sample b, out byte packedA, out byte packedB)
    {
        TrackType type = _trackTypes[track];
        int slots = _trackSlots[track];
        int clip = _trackRangeStart[track];
        int[] bitOffsets = TrackBitOffsets;

        int keyA = first.Segment * _trackCount + track;
        packedA = _bytes[_levelsStart + keyA];
        int rangeA = first.Segment * _segmentRangeStride + clip;
        int bitA = first.FrameBit + bitOffsets[keyA];
        if (single)
        {
            packedB = packedA;
            b = default;
            ReadOne(packedA, type, slots, clip, rangeA, ref bitA, out a);
            return;
        }

        if (second.Segment == first.Segment)
        {
            packedB = packedA;
            int bitB = second.FrameBit + bitOffsets[keyA];
            ReadTwo(packedA, type, slots, clip, rangeA, ref bitA, ref bitB, out a, out b);
            return;
        }

        int keyB = second.Segment * _trackCount + track;
        packedB = _bytes[_levelsStart + keyB];
        int rangeB = second.Segment * _segmentRangeStride + clip;
        int bitB2 = second.FrameBit + bitOffsets[keyB];
        ReadOne(packedA, type, slots, clip, rangeA, ref bitA, out a);
        ReadOne(packedB, type, slots, clip, rangeB, ref bitB2, out b);
    }

    // The values of one sample; the ones a track does not use are zero.
    private struct Sample
    {
        public float A;
        public float B;
        public float C;
        public float D;
    }

    /// <summary>
    /// Reads and dequantizes one sample of a track stored with the packed level byte <paramref name="packed"/>,
    /// with the track's clip ranges at <paramref name="clip"/> and its segment ranges at <paramref name="range"/>,
    /// and moves <paramref name="bit"/> past it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadOne(byte packed, TrackType type, int slots, int clip, int range, ref int bit, out Sample sample)
    {
        int level = TrackCodec.LevelOf(packed);
        int count = TrackCodec.SampleSlots(type, TrackCodec.DroppedOf(packed));
        ref byte data = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), _dataStart);
        sample = default;

        if (level == TrackCodec.RawLevel)
        {
            ReadRaw(ref data, bit, count, ref sample);
            bit += count * 32;
            return;
        }

        int bits = TrackCodec.BitsOf(level);
        RangeTransforms(level, clip, slots, range, count, out Sample offsets, out Sample scales);
        ReadQuantized(ref data, bit, bits, count, in offsets, in scales, ref sample);
        bit += count * bits;
    }

    /// <summary>
    /// Like <see cref="ReadOne"/>, but reads two samples of the same segment, which share their range transforms.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ReadTwo(byte packed, TrackType type, int slots, int clip, int range, ref int bitA, ref int bitB, out Sample a, out Sample b)
    {
        int level = TrackCodec.LevelOf(packed);
        int count = TrackCodec.SampleSlots(type, TrackCodec.DroppedOf(packed));
        ref byte data = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), _dataStart);
        a = default;
        b = default;

        if (level == TrackCodec.RawLevel)
        {
            ReadRaw(ref data, bitA, count, ref a);
            ReadRaw(ref data, bitB, count, ref b);
            bitA += count * 32;
            bitB += count * 32;
            return;
        }

        int bits = TrackCodec.BitsOf(level);
        RangeTransforms(level, clip, slots, range, count, out Sample offsets, out Sample scales);
        ReadQuantized(ref data, bitA, bits, count, in offsets, in scales, ref a);
        ReadQuantized(ref data, bitB, bits, count, in offsets, in scales, ref b);
        bitA += count * bits;
        bitB += count * bits;
    }

    /// <summary>Computes the range transforms of the first <paramref name="count"/> values of a track in a segment.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RangeTransforms(int level, int clip, int slots, int range, int count, out Sample offsets, out Sample scales)
    {
        // Every index was checked against the array lengths when the tracks were loaded.
        ref float clipMin = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_floats), clip);
        ref float clipExtent = ref Unsafe.Add(ref clipMin, slots);
        ref byte segment = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_bytes), _rangesStart + range);

        offsets = default;
        scales = default;
        TrackCodec.RangeTransform(level, clipMin, clipExtent,
            TrackCodec.RangeFraction(segment), TrackCodec.RangeFraction(Unsafe.Add(ref segment, 1)),
            out offsets.A, out scales.A);
        if (count > 1)
        {
            TrackCodec.RangeTransform(level, Unsafe.Add(ref clipMin, 1), Unsafe.Add(ref clipExtent, 1),
                TrackCodec.RangeFraction(Unsafe.Add(ref segment, 2)), TrackCodec.RangeFraction(Unsafe.Add(ref segment, 3)),
                out offsets.B, out scales.B);
            TrackCodec.RangeTransform(level, Unsafe.Add(ref clipMin, 2), Unsafe.Add(ref clipExtent, 2),
                TrackCodec.RangeFraction(Unsafe.Add(ref segment, 4)), TrackCodec.RangeFraction(Unsafe.Add(ref segment, 5)),
                out offsets.C, out scales.C);
        }
        if (count > 3)
        {
            TrackCodec.RangeTransform(level, Unsafe.Add(ref clipMin, 3), Unsafe.Add(ref clipExtent, 3),
                TrackCodec.RangeFraction(Unsafe.Add(ref segment, 6)), TrackCodec.RangeFraction(Unsafe.Add(ref segment, 7)),
                out offsets.D, out scales.D);
        }
    }

    /// <summary>Reads and dequantizes the <paramref name="count"/> values of a range reduced sample starting at <paramref name="bit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadQuantized(ref byte data, int bit, int bits, int count, in Sample offsets, in Sample scales, ref Sample sample)
    {
        sample.A = TrackCodec.Dequantize(TrackCodec.ReadBits(ref data, bit, bits), offsets.A, scales.A);
        if (count > 1)
        {
            sample.B = TrackCodec.Dequantize(TrackCodec.ReadBits(ref data, bit + bits, bits), offsets.B, scales.B);
            sample.C = TrackCodec.Dequantize(TrackCodec.ReadBits(ref data, bit + bits * 2, bits), offsets.C, scales.C);
        }
        if (count > 3)
            sample.D = TrackCodec.Dequantize(TrackCodec.ReadBits(ref data, bit + bits * 3, bits), offsets.D, scales.D);
    }

    /// <summary>Reads the <paramref name="count"/> raw float values of a sample starting at <paramref name="bit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ReadRaw(ref byte data, int bit, int count, ref Sample sample)
    {
        sample.A = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(ref data, bit, 32));
        if (count > 1)
        {
            sample.B = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(ref data, bit + 32, 32));
            sample.C = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(ref data, bit + 64, 32));
        }
        if (count > 3)
            sample.D = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(ref data, bit + 96, 32));
    }


    /// <summary>Writes the track data in the layout <see cref="Read"/> expects.</summary>
    internal void Write(BinaryWriter writer)
    {
        writer.Write(MaxError);
        writer.Write(_boneCount);
        writer.Write(_channelCount);
        writer.Write(_clipRangeLength);
        writer.Write(_rotationCount);
        writer.Write(_vectorCount);
        writer.Write(_floatCount);
        writer.Write(_rangesStart - _levelsStart);
        writer.Write(_dataStart - _rangesStart);
        writer.Write(_dataLength);

        if (BitConverter.IsLittleEndian)
        {
            writer.Write(MemoryMarshal.AsBytes(_floats.AsSpan()));
        }
        else
        {
            foreach (float f in _floats)
                writer.Write(f);
        }
        writer.Write(_bytes, 0, _bytes.Length - Padding);
    }

    /// <summary>Reads track data written by <see cref="Write"/> for a clip of the given skeleton.</summary>
    /// <exception cref="InvalidDataException">The data is malformed or was written for another skeleton.</exception>
    internal static CompressedTracks Read(BinaryReader reader, Skeleton skeleton, int frameCount, bool isAdditive)
    {
        float maxError = reader.ReadSingle();
        int boneCount = reader.ReadInt32();
        int channelCount = reader.ReadInt32();
        if (boneCount != skeleton.BoneCount || channelCount != skeleton.FloatChannelCount)
            throw new InvalidDataException("The compressed clip was written for another skeleton.");

        int clipRangeLength = ReadCount(reader);
        int rotationCount = ReadCount(reader);
        int vectorCount = ReadCount(reader);
        int floatCount = ReadCount(reader);
        int levelsLength = ReadCount(reader);
        int rangesLength = ReadCount(reader);
        int dataLength = ReadCount(reader);

        long floatLength = clipRangeLength + rotationCount * 4L + vectorCount * 3L + floatCount;
        long byteLength = boneCount * 3L + channelCount + levelsLength + rangesLength + dataLength + Padding;
        if (floatLength > Array.MaxLength / sizeof(float) || byteLength > Array.MaxLength)
            throw new InvalidDataException("The compressed clip is too large.");

        // Both blocks go straight from the stream into the arrays the clip keeps. Every byte is overwritten,
        // so they need not be cleared first.
        float[] floats = GC.AllocateUninitializedArray<float>((int)floatLength);
        Stream stream = reader.BaseStream;
        stream.ReadExactly(MemoryMarshal.AsBytes(floats.AsSpan()));
        if (!BitConverter.IsLittleEndian)
        {
            Span<int> words = MemoryMarshal.Cast<float, int>(floats.AsSpan());
            BinaryPrimitives.ReverseEndianness(words, words);
        }

        byte[] bytes = GC.AllocateUninitializedArray<byte>((int)byteLength);
        stream.ReadExactly(bytes.AsSpan(0, bytes.Length - Padding));
        bytes.AsSpan(bytes.Length - Padding).Clear();

        return new CompressedTracks(skeleton, frameCount, isAdditive, maxError,
            floats, clipRangeLength, rotationCount, vectorCount, floatCount,
            bytes, boneCount * 3, channelCount, levelsLength, rangesLength, dataLength);
    }

    /// <summary>Lays out the clip ranges and constants as the float block.</summary>
    private static float[] PackFloats(float[] clipRanges, Quaternion[] rotations, Float3[] vectors, float[] constantFloats)
    {
        var floats = new float[clipRanges.Length + rotations.Length * 4 + vectors.Length * 3 + constantFloats.Length];
        clipRanges.CopyTo(floats, 0);
        int i = clipRanges.Length;
        foreach (Quaternion q in rotations)
        {
            floats[i++] = q.X;
            floats[i++] = q.Y;
            floats[i++] = q.Z;
            floats[i++] = q.W;
        }
        foreach (Float3 v in vectors)
        {
            floats[i++] = v.X;
            floats[i++] = v.Y;
            floats[i++] = v.Z;
        }
        constantFloats.CopyTo(floats, i);
        return floats;
    }

    /// <summary>Lays out the kinds, segment data and bit stream as the padded byte block.</summary>
    private static byte[] PackBytes(byte[] boneKinds, byte[] channelKinds, byte[] segmentLevels, byte[] segmentRanges, byte[] data)
    {
        var bytes = new byte[boneKinds.Length + channelKinds.Length + segmentLevels.Length + segmentRanges.Length + data.Length + Padding];
        int i = 0;
        foreach (byte[] part in new[] { boneKinds, channelKinds, segmentLevels, segmentRanges, data })
        {
            part.CopyTo(bytes, i);
            i += part.Length;
        }
        return bytes;
    }

    /// <summary>Builds the table of the bits one sample takes for each track type and packed level.</summary>
    private static byte[] BuildSampleBits()
    {
        var table = new byte[3 << 8];
        for (int type = 0; type < 3; type++)
        {
            for (int packed = 0; packed < 256; packed++)
            {
                int level = TrackCodec.LevelOf((byte)packed);
                int dropped = TrackCodec.DroppedOf((byte)packed);
                bool validDropped = (TrackType)type == TrackType.Rotation ? dropped <= TrackCodec.NoDroppedComponent : dropped == 0;
                if (level < TrackCodec.LevelCount && validDropped)
                    table[type << 8 | packed] = (byte)(TrackCodec.SampleSlots((TrackType)type, dropped) * TrackCodec.BitsOf(level));
            }
        }
        return table;
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("A compressed clip has a negative length.");
        return count;
    }
}
