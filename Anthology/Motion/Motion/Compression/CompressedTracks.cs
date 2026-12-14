using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Motion;

// The immutable track data of a CompressedAnimationClip: which parts are default, constant or animated,
// the constants, and the segmented bit stream of the animated tracks. Decoding keeps no state, so one
// instance serves any number of threads.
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

    private readonly int _boneCount;
    private readonly int _channelCount;
    private readonly int _segmentCount;
    private readonly int _trackCount;
    private readonly bool _isAdditive;
    private readonly Transform3D[] _reference;

    // [bone * 3 + part]: part 0 is the rotation, 1 the translation, 2 the scale.
    private readonly byte[] _boneKinds;

    // Matches _boneKinds: the index of the constant or of the animated track, unused for a default part.
    private readonly int[] _boneSlots;

    private readonly Quaternion[] _constantRotations;
    private readonly Float3[] _constantVectors;
    private readonly byte[] _channelKinds;
    private readonly int[] _channelSlots;
    private readonly float[] _constantFloats;

    private readonly TrackType[] _trackTypes;
    private readonly int[] _trackSlots;

    // Per track: SlotCount minimums then SlotCount extents, starting at _clipRangeStart[track].
    private readonly float[] _clipRanges;
    private readonly int[] _clipRangeStart;

    // [segment * trackCount + track]: the level and dropped rotation component, see TrackCodec.PackLevel.
    private readonly byte[] _segmentLevels;

    // [segment * stride + _segmentRangeStart[track] + slot * 2]: the minimum then the extent, in 255ths.
    private readonly byte[] _segmentRanges;
    private readonly int[] _segmentRangeStart;
    private readonly int _segmentRangeStride;

    private readonly byte[] _data;
    private readonly int _dataLength;
    private readonly int[] _segmentBitStart;
    private readonly int[] _segmentFrameBits;

    // [segment * trackCount + track]: where the track's values start within a frame.
    private readonly int[] _trackBitOffset;

    // Per bone, the default and constant parts; the animated parts are overwritten when sampling.
    private readonly Transform3D[] _basePose;

    // Per channel, the default or constant value; animated channels are overwritten when sampling.
    private readonly float[] _baseFloats;

    // Per track, what it writes: the bone of a rotation, bone * 2 + (0 for translation, 1 for scale) of a
    // vector, or the channel of a float.
    private readonly int[] _trackTargets;

    /// <summary>Takes the stored track data, checks it against the skeleton and works out where every sample lies.</summary>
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
    {
        _boneCount = skeleton.BoneCount;
        _channelCount = skeleton.FloatChannelCount;
        _segmentCount = TrackCodec.SegmentCount(frameCount);
        _isAdditive = isAdditive;
        _reference = skeleton._parentSpaceReferencePose;
        _boneKinds = boneKinds;
        _constantRotations = constantRotations;
        _constantVectors = constantVectors;
        _channelKinds = channelKinds;
        _constantFloats = constantFloats;
        _clipRanges = clipRanges;
        _segmentLevels = segmentLevels;
        _segmentRanges = segmentRanges;
        _dataLength = data.Length;
        MaxError = maxError;

        if (boneKinds.Length != _boneCount * 3 || channelKinds.Length != _channelCount)
            throw new InvalidDataException("The compressed tracks do not match the skeleton.");

        var types = new List<TrackType>();
        var targets = new List<int>();
        _boneSlots = new int[boneKinds.Length];
        int rotations = 0, vectors = 0;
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
                    _boneSlots[i] = types.Count;
                    types.Add(isRotation ? TrackType.Rotation : TrackType.Vector);
                    targets.Add(isRotation ? i / 3 : (i / 3) * 2 + (i % 3 - 1));
                    break;
                default:
                    throw new InvalidDataException("Unknown compressed track kind.");
            }
        }

        _channelSlots = new int[channelKinds.Length];
        int floats = 0;
        for (int c = 0; c < channelKinds.Length; c++)
        {
            switch ((TrackKind)channelKinds[c])
            {
                case TrackKind.Default:
                    _channelSlots[c] = -1;
                    break;
                case TrackKind.Constant:
                    _channelSlots[c] = floats++;
                    break;
                case TrackKind.Animated:
                    _channelSlots[c] = types.Count;
                    types.Add(TrackType.Float);
                    targets.Add(c);
                    break;
                default:
                    throw new InvalidDataException("Unknown compressed track kind.");
            }
        }

        if (rotations != constantRotations.Length || vectors != constantVectors.Length || floats != constantFloats.Length)
            throw new InvalidDataException("The compressed constants do not match the track kinds.");

        _trackTypes = types.ToArray();
        _trackTargets = targets.ToArray();
        _trackCount = _trackTypes.Length;
        _trackSlots = new int[_trackCount];
        _clipRangeStart = new int[_trackCount];
        _segmentRangeStart = new int[_trackCount];
        int clipRangeLength = 0;
        for (int t = 0; t < _trackCount; t++)
        {
            int slots = TrackCodec.SlotCount(_trackTypes[t]);
            _trackSlots[t] = slots;
            _clipRangeStart[t] = clipRangeLength;
            _segmentRangeStart[t] = _segmentRangeStride;
            clipRangeLength += slots * 2;
            _segmentRangeStride += slots * 2;
        }

        if (clipRanges.Length != clipRangeLength
            || segmentLevels.Length != _segmentCount * _trackCount
            || segmentRanges.Length != _segmentCount * _segmentRangeStride)
            throw new InvalidDataException("The compressed segment data does not match the tracks.");

        _segmentBitStart = new int[_segmentCount];
        _segmentFrameBits = new int[_segmentCount];
        _trackBitOffset = new int[_segmentCount * _trackCount];
        long bit = 0;
        for (int s = 0; s < _segmentCount; s++)
        {
            int frameBits = 0;
            for (int t = 0; t < _trackCount; t++)
            {
                byte packed = segmentLevels[s * _trackCount + t];
                int level = TrackCodec.LevelOf(packed);
                int dropped = TrackCodec.DroppedOf(packed);
                bool validDropped = _trackTypes[t] == TrackType.Rotation ? dropped <= TrackCodec.NoDroppedComponent : dropped == 0;
                if (level >= TrackCodec.LevelCount || !validDropped)
                    throw new InvalidDataException("A compressed segment has an invalid bit rate.");

                _trackBitOffset[s * _trackCount + t] = frameBits;
                frameBits += TrackCodec.SampleSlots(_trackTypes[t], dropped) * TrackCodec.BitsOf(level);
            }

            _segmentBitStart[s] = (int)bit;
            _segmentFrameBits[s] = frameBits;
            bit += (long)frameBits * TrackCodec.SegmentFrames(s, _segmentCount, frameCount);
            if (bit > int.MaxValue)
                throw new InvalidDataException("The compressed clip is too large.");
        }

        if (data.Length < (bit + 7) >> 3)
            throw new InvalidDataException("The compressed bit stream is shorter than its tracks need.");

        _basePose = new Transform3D[_boneCount];
        for (int bone = 0; bone < _boneCount; bone++)
        {
            Transform3D reference = _reference[bone];
            int k = bone * 3;
            _basePose[bone] = new Transform3D(
                (TrackKind)boneKinds[k + 1] == TrackKind.Constant ? constantVectors[_boneSlots[k + 1]] : isAdditive ? Float3.Zero : reference.Position,
                (TrackKind)boneKinds[k] == TrackKind.Constant ? constantRotations[_boneSlots[k]] : isAdditive ? Quaternion.Identity : reference.Rotation,
                (TrackKind)boneKinds[k + 2] == TrackKind.Constant ? constantVectors[_boneSlots[k + 2]] : isAdditive ? Float3.Zero : reference.Scale);
        }

        _baseFloats = new float[_channelCount];
        for (int c = 0; c < _channelCount; c++)
            _baseFloats[c] = (TrackKind)channelKinds[c] == TrackKind.Constant ? constantFloats[_channelSlots[c]] : 0f;

        // Padding lets every read fetch 8 bytes, wherever it starts.
        _data = new byte[data.Length + 8];
        Array.Copy(data, _data, data.Length);
    }

    // The largest error measured at a key frame when the clip was compressed, in model space units.
    internal float MaxError { get; }

    // The bytes the track data takes: kinds, constants, ranges, bit rates and the bit stream.
    internal long SizeBytes =>
        _boneKinds.Length + _channelKinds.Length
        + _constantRotations.Length * 16L + _constantVectors.Length * 12L + _constantFloats.Length * 4L
        + _clipRanges.Length * 4L + _segmentLevels.Length + _segmentRanges.Length + _dataLength;

    /// <summary>Finds where a frame's samples start in the bit stream.</summary>
    internal Cursor Locate(int frame)
    {
        int segment = TrackCodec.SegmentOf(frame, _segmentCount);
        int inSegment = frame - segment * TrackCodec.SegmentLength;
        return new Cursor(segment, _segmentBitStart[segment] + inSegment * _segmentFrameBits[segment]);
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

        ref byte levels = ref MemoryMarshal.GetArrayDataReference(_segmentLevels);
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

        if ((TrackKind)_boneKinds[k] == TrackKind.Animated)
            result.Rotation = SampleRotation(_boneSlots[k], first, second, t, single);
        if ((TrackKind)_boneKinds[k + 1] == TrackKind.Animated)
            result.Position = SampleVector(_boneSlots[k + 1], first, second, t, single);
        if ((TrackKind)_boneKinds[k + 2] == TrackKind.Animated)
            result.Scale = SampleVector(_boneSlots[k + 2], first, second, t, single);

        return result;
    }

    /// <summary>Samples a float channel between two located frames, or at the first alone when <paramref name="single"/> is set.</summary>
    internal float SampleFloat(int channel, in Cursor first, in Cursor second, float t, bool single)
    {
        if ((TrackKind)_channelKinds[channel] != TrackKind.Animated)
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
        int clip = _clipRangeStart[track];

        int keyA = first.Segment * _trackCount + track;
        packedA = _segmentLevels[keyA];
        int rangeA = first.Segment * _segmentRangeStride + _segmentRangeStart[track];
        int bitA = first.FrameBit + _trackBitOffset[keyA];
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
            int bitB = second.FrameBit + _trackBitOffset[keyA];
            ReadTwo(packedA, type, slots, clip, rangeA, ref bitA, ref bitB, out a, out b);
            return;
        }

        int keyB = second.Segment * _trackCount + track;
        packedB = _segmentLevels[keyB];
        int rangeB = second.Segment * _segmentRangeStride + _segmentRangeStart[track];
        int bitB2 = second.FrameBit + _trackBitOffset[keyB];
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
        ref byte data = ref MemoryMarshal.GetArrayDataReference(_data);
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
        ref byte data = ref MemoryMarshal.GetArrayDataReference(_data);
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
        ref float clipMin = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_clipRanges), clip);
        ref float clipExtent = ref Unsafe.Add(ref clipMin, slots);
        ref byte segment = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(_segmentRanges), range);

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
        writer.Write(_boneKinds);
        writer.Write(_channelKinds);

        writer.Write(_constantRotations.Length);
        foreach (Quaternion q in _constantRotations)
            MotionBinary.Write(writer, q);
        writer.Write(_constantVectors.Length);
        foreach (Float3 v in _constantVectors)
            MotionBinary.Write(writer, v);
        writer.Write(_constantFloats.Length);
        foreach (float f in _constantFloats)
            writer.Write(f);

        writer.Write(_clipRanges.Length);
        foreach (float f in _clipRanges)
            writer.Write(f);

        writer.Write(_segmentLevels.Length);
        writer.Write(_segmentLevels);
        writer.Write(_segmentRanges.Length);
        writer.Write(_segmentRanges);
        writer.Write(_dataLength);
        writer.Write(_data, 0, _dataLength);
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

        byte[] boneKinds = ReadExactly(reader, boneCount * 3);
        byte[] channelKinds = ReadExactly(reader, channelCount);

        var rotations = new Quaternion[ReadCount(reader)];
        for (int i = 0; i < rotations.Length; i++)
            rotations[i] = MotionBinary.ReadQuaternion(reader);
        var vectors = new Float3[ReadCount(reader)];
        for (int i = 0; i < vectors.Length; i++)
            vectors[i] = MotionBinary.ReadFloat3(reader);
        var floats = new float[ReadCount(reader)];
        for (int i = 0; i < floats.Length; i++)
            floats[i] = reader.ReadSingle();

        var clipRanges = new float[ReadCount(reader)];
        for (int i = 0; i < clipRanges.Length; i++)
            clipRanges[i] = reader.ReadSingle();

        byte[] segmentLevels = ReadExactly(reader, ReadCount(reader));
        byte[] segmentRanges = ReadExactly(reader, ReadCount(reader));
        byte[] data = ReadExactly(reader, ReadCount(reader));

        return new CompressedTracks(skeleton, frameCount, isAdditive, boneKinds, rotations, vectors, channelKinds, floats,
            clipRanges, segmentLevels, segmentRanges, data, maxError);
    }

    private static int ReadCount(BinaryReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("A compressed clip has a negative length.");
        return count;
    }

    private static byte[] ReadExactly(BinaryReader reader, int count)
    {
        byte[] bytes = reader.ReadBytes(count);
        if (bytes.Length != count)
            throw new EndOfStreamException();
        return bytes;
    }
}
