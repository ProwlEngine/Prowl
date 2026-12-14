using System.IO;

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
                    break;
                default:
                    throw new InvalidDataException("Unknown compressed track kind.");
            }
        }

        if (rotations != constantRotations.Length || vectors != constantVectors.Length || floats != constantFloats.Length)
            throw new InvalidDataException("The compressed constants do not match the track kinds.");

        _trackTypes = types.ToArray();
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
    /// Samples a bone's parent space transform between two located frames, blending them by
    /// <paramref name="t"/> like <see cref="Transform3D.Lerp"/>, or at the first frame alone when
    /// <paramref name="single"/> is set.
    /// </summary>
    internal Transform3D SampleBone(int bone, in Cursor first, in Cursor second, float t, bool single)
    {
        int k = bone * 3;

        Quaternion rotation = (TrackKind)_boneKinds[k] switch
        {
            TrackKind.Default => _isAdditive ? Quaternion.Identity : _reference[bone].Rotation,
            TrackKind.Constant => _constantRotations[_boneSlots[k]],
            _ => SampleRotation(_boneSlots[k], first, second, t, single),
        };

        Float3 translation = (TrackKind)_boneKinds[k + 1] switch
        {
            TrackKind.Default => _isAdditive ? Float3.Zero : _reference[bone].Position,
            TrackKind.Constant => _constantVectors[_boneSlots[k + 1]],
            _ => SampleVector(_boneSlots[k + 1], first, second, t, single),
        };

        Float3 scale = (TrackKind)_boneKinds[k + 2] switch
        {
            TrackKind.Default => _isAdditive ? Float3.Zero : _reference[bone].Scale,
            TrackKind.Constant => _constantVectors[_boneSlots[k + 2]],
            _ => SampleVector(_boneSlots[k + 2], first, second, t, single),
        };

        return new Transform3D(translation, rotation, scale);
    }

    /// <summary>Samples a float channel between two located frames, or at the first alone when <paramref name="single"/> is set.</summary>
    internal float SampleFloat(int channel, in Cursor first, in Cursor second, float t, bool single)
    {
        switch ((TrackKind)_channelKinds[channel])
        {
            case TrackKind.Default:
                return 0f;
            case TrackKind.Constant:
                return _constantFloats[_channelSlots[channel]];
        }

        SampleLayout layout = Layout(_channelSlots[channel], first.Segment);
        ReadSample(layout, first.FrameBit, out Sample a);
        if (single)
            return a.A;
        if (second.Segment != first.Segment)
            layout = Layout(_channelSlots[channel], second.Segment);
        ReadSample(layout, second.FrameBit, out Sample b);
        return a.A + (b.A - a.A) * t;
    }

    /// <summary>Samples a rotation track between two located frames, or at the first alone.</summary>
    private Quaternion SampleRotation(int track, in Cursor first, in Cursor second, float t, bool single)
    {
        SampleLayout layout = Layout(track, first.Segment);
        ReadSample(layout, first.FrameBit, out Sample a);
        Quaternion qa = TrackCodec.RebuildRotation(a.A, a.B, a.C, a.D, layout.Dropped);
        if (single)
            return qa;
        if (second.Segment != first.Segment)
            layout = Layout(track, second.Segment);
        ReadSample(layout, second.FrameBit, out Sample b);
        return Quaternion.Nlerp(qa, TrackCodec.RebuildRotation(b.A, b.B, b.C, b.D, layout.Dropped), t);
    }

    /// <summary>Samples a translation or scale track between two located frames, or at the first alone.</summary>
    private Float3 SampleVector(int track, in Cursor first, in Cursor second, float t, bool single)
    {
        SampleLayout layout = Layout(track, first.Segment);
        ReadSample(layout, first.FrameBit, out Sample a);
        var va = new Float3(a.A, a.B, a.C);
        if (single)
            return va;
        if (second.Segment != first.Segment)
            layout = Layout(track, second.Segment);
        ReadSample(layout, second.FrameBit, out Sample b);
        return Maths.Lerp(va, new Float3(b.A, b.B, b.C), t);
    }

    // The values of one sample; the ones a track does not use are zero.
    private struct Sample
    {
        public float A;
        public float B;
        public float C;
        public float D;
    }

    // Where and how a track's samples are stored in one segment, shared by every frame of the segment.
    private struct SampleLayout
    {
        public int Level;
        public int Dropped;

        // The number of values each sample holds, and the bits each takes.
        public int Count;
        public int Bits;

        // The bit offset of the track's sample within a frame.
        public int Offset;

        // Per value, what turns the stored integer back into the value: offset + quantized * scale.
        public Sample Offsets;
        public Sample Scales;
    }

    /// <summary>Gathers how a track's samples are stored in a segment.</summary>
    private SampleLayout Layout(int track, int segment)
    {
        int key = segment * _trackCount + track;
        byte packed = _segmentLevels[key];
        var layout = new SampleLayout
        {
            Level = TrackCodec.LevelOf(packed),
            Dropped = TrackCodec.DroppedOf(packed),
            Offset = _trackBitOffset[key],
        };
        layout.Count = TrackCodec.SampleSlots(_trackTypes[track], layout.Dropped);
        layout.Bits = TrackCodec.BitsOf(layout.Level);
        if (layout.Level == TrackCodec.RawLevel)
            return layout;

        int clip = _clipRangeStart[track];
        int slots = _trackSlots[track];
        int range = segment * _segmentRangeStride + _segmentRangeStart[track];
        RangeTransform(layout.Level, clip, slots, range, 0, out layout.Offsets.A, out layout.Scales.A);
        if (layout.Count > 1)
        {
            RangeTransform(layout.Level, clip, slots, range, 1, out layout.Offsets.B, out layout.Scales.B);
            RangeTransform(layout.Level, clip, slots, range, 2, out layout.Offsets.C, out layout.Scales.C);
        }
        if (layout.Count > 3)
            RangeTransform(layout.Level, clip, slots, range, 3, out layout.Offsets.D, out layout.Scales.D);
        return layout;
    }

    /// <summary>Computes the range transform of one value of a track in a segment.</summary>
    private void RangeTransform(int level, int clip, int slots, int range, int slot, out float offset, out float scale)
    {
        int r = range + slot * 2;
        TrackCodec.RangeTransform(
            level,
            _clipRanges[clip + slot],
            _clipRanges[clip + slots + slot],
            TrackCodec.RangeFraction(_segmentRanges[r]),
            TrackCodec.RangeFraction(_segmentRanges[r + 1]),
            out offset,
            out scale);
    }

    /// <summary>Reads and dequantizes the values of one sample of a track at a frame's first bit.</summary>
    private void ReadSample(in SampleLayout layout, int frameBit, out Sample sample)
    {
        int bit = frameBit + layout.Offset;
        int bits = layout.Bits;
        int count = layout.Count;
        sample = default;

        if (layout.Level == TrackCodec.RawLevel)
        {
            sample.A = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(_data, bit, 32));
            if (count > 1)
            {
                sample.B = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(_data, bit + 32, 32));
                sample.C = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(_data, bit + 64, 32));
            }
            if (count > 3)
                sample.D = BitConverter.UInt32BitsToSingle(TrackCodec.ReadBits(_data, bit + 96, 32));
            return;
        }

        sample.A = TrackCodec.Dequantize(TrackCodec.ReadBits(_data, bit, bits), layout.Offsets.A, layout.Scales.A);
        if (count > 1)
        {
            sample.B = TrackCodec.Dequantize(TrackCodec.ReadBits(_data, bit + bits, bits), layout.Offsets.B, layout.Scales.B);
            sample.C = TrackCodec.Dequantize(TrackCodec.ReadBits(_data, bit + bits * 2, bits), layout.Offsets.C, layout.Scales.C);
        }
        if (count > 3)
            sample.D = TrackCodec.Dequantize(TrackCodec.ReadBits(_data, bit + bits * 3, bits), layout.Offsets.D, layout.Scales.D);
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
