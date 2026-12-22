// This file is part of the Prowl Game Engine
// Based on the Animation Compression Library (https://github.com/nfrechette/acl), used under its MIT license.
// Copyright (c) 2017 Nicholas Frechette & Animation Compression Library contributors. See THIRD-PARTY-NOTICES.md in the project root.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;

using Prowl.Vector;

namespace Prowl.Motion;

// How a part of a bone (or a float channel) is stored in a compressed clip.
internal enum TrackKind : byte
{
    // Matches the reference pose (or the additive identity) at every frame: nothing is stored.
    Default = 0,

    // One value for the whole clip.
    Constant = 1,

    // A value per frame, quantized in segments.
    Animated = 2,
}

// What an animated track holds, which decides how many values each sample has.
internal enum TrackType : byte
{
    Rotation,
    Vector,
    Float,
}

// The segment layout, bit rates and quantization shared by the compressor and the decoder of a
// CompressedAnimationClip. Both sides call the same functions, so the error the compressor measures is
// the error playback produces.
//
// A clip is cut into segments of SegmentLength frames (the last one takes the remainder, up to 31
// frames). Each animated track keeps a float range over the whole clip per stored value, and an 8 bit
// range inside it per segment, so the samples of a segment only spend bits on the values it actually
// reaches. Each sample value is then stored on the bit count of the track's level in that segment, or as
// a raw float at RawLevel.
internal static class TrackCodec
{
    // Frames per segment, except for the last segment, which takes the remainder.
    internal const int SegmentLength = 16;

    // Number of bit rate levels: 1 to 23 bits, then a raw 32 bit float.
    internal const int LevelCount = 24;

    // The level that stores raw floats, with no range reduction.
    internal const int RawLevel = LevelCount - 1;

    // The dropped component index of a rotation that keeps all four components.
    internal const int NoDroppedComponent = 4;

    // The most values a sample holds (a rotation with no dropped component).
    internal const int MaxSlots = 4;

    private static readonly float[] s_inverseMax = BuildInverseMax();

    /// <summary>The number of bits each value takes at a level.</summary>
    internal static int BitsOf(int level) => level == RawLevel ? 32 : level + 1;

    /// <summary>The number of segments a clip of <paramref name="frameCount"/> frames is cut into.</summary>
    internal static int SegmentCount(int frameCount) => Math.Max(1, frameCount / SegmentLength);

    /// <summary>The segment holding <paramref name="frame"/>.</summary>
    internal static int SegmentOf(int frame, int segmentCount) => Math.Min(frame / SegmentLength, segmentCount - 1);

    /// <summary>The number of frames in a segment.</summary>
    internal static int SegmentFrames(int segment, int segmentCount, int frameCount)
        => segment == segmentCount - 1 ? frameCount - segment * SegmentLength : SegmentLength;

    /// <summary>The number of clip ranges a track keeps, one per value a sample can hold.</summary>
    internal static int SlotCount(TrackType type) => type switch
    {
        TrackType.Rotation => 4,
        TrackType.Vector => 3,
        _ => 1,
    };

    /// <summary>The number of values each sample of a track holds in a segment.</summary>
    internal static int SampleSlots(TrackType type, int dropped)
        => type == TrackType.Rotation ? (dropped == NoDroppedComponent ? 4 : 3) : SlotCount(type);

    /// <summary>Packs a level and a dropped rotation component into the byte a segment keeps per track.</summary>
    internal static byte PackLevel(int level, int dropped) => (byte)(level | (dropped << 5));

    /// <summary>The level of a packed level byte.</summary>
    internal static int LevelOf(byte packed) => packed & 31;

    /// <summary>The dropped rotation component of a packed level byte.</summary>
    internal static int DroppedOf(byte packed) => packed >> 5;

    /// <summary>Quantizes a value to the integer stored for it at a level, within its clip and segment ranges.</summary>
    internal static uint Quantize(float value, int level, float clipMin, float clipExtent, float segmentMin, float segmentExtent)
    {
        if (level == RawLevel)
            return BitConverter.SingleToUInt32Bits(value);

        float u = clipExtent > 0f ? (value - clipMin) / clipExtent : 0f;
        float n = segmentExtent > 0f ? (u - segmentMin) / segmentExtent : 0f;
        uint max = (1u << BitsOf(level)) - 1u;
        return (uint)MathF.Round(Math.Clamp(n, 0f, 1f) * max);
    }

    /// <summary>
    /// The offset and scale that turn a range reduced integer stored at a level back into its value:
    /// <c>offset + quantized * scale</c>. Shared by every sample of a track value in a segment.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void RangeTransform(int level, float clipMin, float clipExtent, float segmentMin, float segmentExtent, out float offset, out float scale)
    {
        offset = clipMin + clipExtent * segmentMin;
        scale = clipExtent * segmentExtent * s_inverseMax[level];
    }

    /// <summary>Turns a stored integer back into the value it stands for.</summary>
    internal static float Dequantize(uint quantized, int level, float clipMin, float clipExtent, float segmentMin, float segmentExtent)
    {
        if (level == RawLevel)
            return BitConverter.UInt32BitsToSingle(quantized);

        RangeTransform(level, clipMin, clipExtent, segmentMin, segmentExtent, out float offset, out float scale);
        return Dequantize(quantized, offset, scale);
    }

    /// <summary>Turns a stored range reduced integer back into its value, given its range transform.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float Dequantize(uint quantized, float offset, float scale)
        // A stored integer has at most 23 bits, so the signed conversion (cheaper than the unsigned one on
        // x64) gives the same exact float.
        => offset + (int)quantized * scale;

    /// <summary>Rebuilds a rotation from its stored values, recomputing the dropped component when there is one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Quaternion RebuildRotation(float a, float b, float c, float d, int dropped)
    {
        // Rebuilt from the other three, the dropped component makes the rotation unit length already,
        // unless rounding pushed the three past it.
        bool unit = false;
        if (dropped != NoDroppedComponent)
        {
            float rest = 1f - (a * a + b * b + c * c);
            unit = rest >= 0f;
            d = unit ? MathF.Sqrt(rest) : 0f;
        }

        Quaternion q = dropped switch
        {
            0 => new Quaternion(d, a, b, c),
            1 => new Quaternion(a, d, b, c),
            2 => new Quaternion(a, b, d, c),
            _ => new Quaternion(a, b, c, d),
        };
        return unit ? q : Quaternion.Normalize(q);
    }

    /// <summary>A rotation's component by index, in X, Y, Z, W order.</summary>
    internal static float Component(Quaternion q, int index) => index switch
    {
        0 => q.X,
        1 => q.Y,
        2 => q.Z,
        _ => q.W,
    };

    /// <summary>
    /// Reads <paramref name="bits"/> bits (up to 32) starting at a bit offset of a buffer padded by 8 bytes,
    /// given a reference to its first byte. The caller guarantees the offset lies within the buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint ReadBits(ref byte data, int bitOffset, int bits)
    {
        ulong word = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref data, bitOffset >> 3));
        if (!BitConverter.IsLittleEndian)
            word = BinaryPrimitives.ReverseEndianness(word);
        return (uint)((word >> (bitOffset & 7)) & ((1ul << bits) - 1ul));
    }

    /// <summary>Converts a segment range byte to the fraction of the clip range it stands for.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float RangeFraction(byte value) => value * (1f / 255f);

    private static float[] BuildInverseMax()
    {
        var table = new float[LevelCount];
        for (int level = 0; level < RawLevel; level++)
            table[level] = 1f / ((1u << BitsOf(level)) - 1u);
        return table;
    }
}

// Writes values of any bit width one after the other, least significant bit first.
internal sealed class BitWriter
{
    private byte[] _buffer = new byte[256];
    private long _bitPosition;

    // The number of bits written so far.
    internal long BitPosition => _bitPosition;

    /// <summary>Appends the low <paramref name="bits"/> bits of <paramref name="value"/>.</summary>
    internal void Write(uint value, int bits)
    {
        long needed = (_bitPosition + bits + 7) >> 3;
        if (needed > _buffer.Length)
            Array.Resize(ref _buffer, (int)Math.Max(needed, _buffer.Length * 2L));

        while (bits > 0)
        {
            int byteIndex = (int)(_bitPosition >> 3);
            int shift = (int)(_bitPosition & 7);
            int take = Math.Min(8 - shift, bits);
            uint mask = (1u << take) - 1u;
            _buffer[byteIndex] |= (byte)((value & mask) << shift);
            value = take == 32 ? 0u : value >> take;
            bits -= take;
            _bitPosition += take;
        }
    }

    /// <summary>The written bytes, without padding.</summary>
    internal byte[] ToArray()
    {
        var result = new byte[(_bitPosition + 7) >> 3];
        Array.Copy(_buffer, result, result.Length);
        return result;
    }
}
