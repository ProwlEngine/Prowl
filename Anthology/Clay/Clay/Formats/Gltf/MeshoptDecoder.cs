// This file is part of the Prowl Game Engine
// Derived from meshoptimizer (https://github.com/zeux/meshoptimizer), js/meshopt_decoder_reference.js by Jasper St. Pierre.
// Copyright (c) 2016-2026 Arseny Kapoulkine
// Licensed under the MIT License. See THIRD-PARTY-NOTICES.md in the project root.
// Modified for Prowl: translated to C#, with checks for invalid data.

using System.Runtime.InteropServices;

namespace Prowl.Clay.Formats.Gltf;

/// <summary>
/// Decompresses the data of buffer views that use
/// <see href="https://github.com/KhronosGroup/glTF/blob/main/extensions/2.0/Vendor/EXT_meshopt_compression/README.md">EXT_meshopt_compression</see>.
/// </summary>
internal static class MeshoptDecoder
{
    private const int GroupSize = 16;
    private const int MaxBlockElements = 256;

    /// <summary>
    /// Decompresses a buffer view.
    /// </summary>
    /// <param name="source">The compressed data, exactly as long as the extension says it is.</param>
    /// <param name="count">The number of elements.</param>
    /// <param name="stride">The size of an element, in bytes.</param>
    /// <param name="mode">The extension's <c>mode</c>.</param>
    /// <param name="filter">The extension's <c>filter</c>.</param>
    /// <exception cref="ImportException">The data or the parameters are invalid.</exception>
    public static byte[] Decode(ReadOnlySpan<byte> source, int count, int stride, string mode, string filter)
    {
        if (count < 0) throw Invalid($"count is {count}");
        if (mode != "ATTRIBUTES")
        {
            if (stride is not (2 or 4)) throw Invalid($"byteStride is {stride}, but {mode} needs 2 or 4");
            if (filter != "NONE") throw Invalid($"filter {filter} can't be used with {mode}");
        }

        switch (mode)
        {
            case "ATTRIBUTES":
                bool validStride = filter switch
                {
                    "NONE" or "EXPONENTIAL" => stride is > 0 and <= 256 && stride % 4 == 0,
                    "OCTAHEDRAL" => stride is 4 or 8,
                    "QUATERNION" => stride == 8,
                    _ => throw Invalid($"unknown filter '{filter}'"),
                };
                if (!validStride) throw Invalid($"byteStride is {stride}, which filter {filter} doesn't allow");

                byte[] data = DecodeAttributes(source, count, stride);
                switch (filter)
                {
                    case "OCTAHEDRAL" when stride == 4: FilterOctahedral8(MemoryMarshal.Cast<byte, sbyte>(data.AsSpan())); break;
                    case "OCTAHEDRAL": FilterOctahedral16(MemoryMarshal.Cast<byte, short>(data.AsSpan())); break;
                    case "QUATERNION": FilterQuaternion(MemoryMarshal.Cast<byte, short>(data.AsSpan())); break;
                    case "EXPONENTIAL": FilterExponential(data); break;
                }
                return data;

            case "TRIANGLES":
                if (count % 3 != 0) throw Invalid($"count is {count}, but TRIANGLES needs a multiple of 3");
                return DecodeTriangles(source, count, stride);

            case "INDICES":
                return DecodeIndices(source, count, stride);

            default:
                throw Invalid($"unknown mode '{mode}'");
        }
    }

    /// <summary>Decompresses <c>ATTRIBUTES</c> data, without applying a filter.</summary>
    private static byte[] DecodeAttributes(ReadOnlySpan<byte> source, int count, int stride)
    {
        // The stream ends with the element that the first one is relative to, padded at the front to at least 32 bytes.
        int tailSize = Math.Max(stride, 32);
        CheckHeader(source, 0xa0, 1 + tailSize);
        Span<byte> previous = stackalloc byte[stride];
        source[^stride..].CopyTo(previous);
        var reader = new Reader(source[1..^tailSize]);

        // Every 64 elements take at least a byte for each byte of the stride, so a bad count can't allocate much.
        if ((long)count * stride > reader.Remaining * 64L) throw Invalid("it is too short");
        byte[] result = new byte[count * stride];

        int blockSize = Math.Min(8192 / stride & ~(GroupSize - 1), MaxBlockElements);
        Span<byte> deltas = stackalloc byte[MaxBlockElements];

        for (int start = 0; start < count; start += blockSize)
        {
            int elements = Math.Min(count - start, blockSize);
            int groups = (elements + GroupSize - 1) / GroupSize;

            // Each byte of the element is stored separately, as the differences between consecutive elements.
            for (int k = 0; k < stride; k++)
            {
                ReadOnlySpan<byte> header = reader.Take((groups + 3) / 4);
                for (int g = 0; g < groups; g++)
                    ReadGroup(ref reader, header[g / 4] >> (g % 4 * 2) & 3, deltas.Slice(g * GroupSize, GroupSize));

                byte value = previous[k];
                int at = start * stride + k;
                foreach (byte delta in deltas[..elements])
                {
                    value += (byte)(delta >> 1 ^ -(delta & 1));
                    result[at] = value;
                    at += stride;
                }
                previous[k] = value;
            }
        }

        if (reader.Remaining != 0) throw Invalid("it has unused bytes");
        return result;
    }

    /// <summary>Reads the differences for one byte of 16 consecutive elements.</summary>
    private static void ReadGroup(ref Reader reader, int mode, scoped Span<byte> deltas)
    {
        if (mode == 0)
        {
            deltas.Clear();
            return;
        }
        if (mode == 3)
        {
            reader.Take(GroupSize).CopyTo(deltas);
            return;
        }

        // 2 or 4 bits each, starting from the high bits. All ones means the delta didn't fit, and is a byte after the group.
        int bits = mode * 2;
        int perByte = 8 / bits;
        int sentinel = (1 << bits) - 1;
        ReadOnlySpan<byte> packed = reader.Take(GroupSize / perByte);
        for (int i = 0; i < GroupSize; i++)
        {
            int delta = packed[i / perByte] >> (8 - bits - i % perByte * bits) & sentinel;
            deltas[i] = delta == sentinel ? reader.Byte() : (byte)delta;
        }
    }

    /// <summary>Decompresses <c>TRIANGLES</c> data into a triangle list.</summary>
    private static byte[] DecodeTriangles(ReadOnlySpan<byte> source, int count, int stride)
    {
        const int TableSize = 16;
        int triangles = count / 3;
        CheckHeader(source, 0xe1, 1L + triangles + TableSize);
        ReadOnlySpan<byte> codes = source.Slice(1, triangles);
        ReadOnlySpan<byte> table = source[^TableSize..];
        var reader = new Reader(source[(1 + triangles)..^TableSize]);

        byte[] result = new byte[count * stride];
        var edges = new Fifo(stackalloc uint[32]); // Pairs of vertices
        var vertices = new Fifo(stackalloc uint[16]);
        uint next = 0, last = 0;
        int at = 0;

        foreach (byte code in codes)
        {
            int high = code >> 4, low = code & 15;
            uint a, b, c;

            if (high < 15)
            {
                // Shares an edge with a recent triangle
                a = edges.Recent(high * 2);
                b = edges.Recent(high * 2 + 1);
                c = low switch
                {
                    0 => next++,
                    < 13 => vertices.Recent(low),
                    13 => --last,
                    14 => ++last,
                    _ => ReadIndex(ref reader, ref last),
                };
                if (low is 0 or >= 13) vertices.Push(c);
            }
            else
            {
                // 0 is a new vertex, 15 is written in full, and anything else is a recent vertex
                bool explicitCode = low >= 14;
                int pair = explicitCode ? reader.Byte() : table[low];
                if (explicitCode && pair == 0) next = 0;
                int second = pair >> 4, third = pair & 15;
                if (!explicitCode && (second == 15 || third == 15)) throw Invalid("its lookup table is wrong");

                a = low == 15 ? ReadIndex(ref reader, ref last) : next++;
                b = second == 0 ? next++ : second == 15 ? ReadIndex(ref reader, ref last) : vertices.Recent(second - 1);
                c = third == 0 ? next++ : third == 15 ? ReadIndex(ref reader, ref last) : vertices.Recent(third - 1);

                vertices.Push(a);
                if (second is 0 or 15) vertices.Push(b);
                if (third is 0 or 15) vertices.Push(c);
                edges.Push(a);
                edges.Push(b);
            }

            edges.Push(b);
            edges.Push(c);
            edges.Push(c);
            edges.Push(a);

            WriteIndex(result, at++, stride, a);
            WriteIndex(result, at++, stride, b);
            WriteIndex(result, at++, stride, c);
        }

        if (reader.Remaining != 0) throw Invalid("it has unused bytes");
        return result;
    }

    /// <summary>Decompresses <c>INDICES</c> data.</summary>
    private static byte[] DecodeIndices(ReadOnlySpan<byte> source, int count, int stride)
    {
        const int TailSize = 4;
        CheckHeader(source, 0xd1, 1L + count + TailSize);
        var reader = new Reader(source[1..^TailSize]);
        byte[] result = new byte[count * stride];

        // Each index is relative to one of two running values
        Span<uint> last = stackalloc uint[2];
        last.Clear();
        for (int i = 0; i < count; i++)
        {
            uint value = reader.VarInt();
            ref uint baseline = ref last[(int)(value & 1)];
            baseline += UnZigZag(value >> 1);
            WriteIndex(result, i, stride, baseline);
        }

        if (reader.Remaining != 0) throw Invalid("it has unused bytes");
        return result;
    }

    /// <summary>Applies the <c>OCTAHEDRAL</c> filter to 8 bit components, in place.</summary>
    private static void FilterOctahedral8(Span<sbyte> data)
    {
        for (int i = 0; i < data.Length; i += 4)
        {
            (int x, int y, int z) = DecodeOctahedral(data[i], data[i + 1], data[i + 2], sbyte.MaxValue);
            (data[i], data[i + 1], data[i + 2]) = ((sbyte)x, (sbyte)y, (sbyte)z);
        }
    }

    /// <summary>Applies the <c>OCTAHEDRAL</c> filter to 16 bit components, in place.</summary>
    private static void FilterOctahedral16(Span<short> data)
    {
        for (int i = 0; i < data.Length; i += 4)
        {
            (int x, int y, int z) = DecodeOctahedral(data[i], data[i + 1], data[i + 2], short.MaxValue);
            (data[i], data[i + 1], data[i + 2]) = ((short)x, (short)y, (short)z);
        }
    }

    /// <summary>Converts a position on an octahedron to a unit vector.</summary>
    /// <param name="x">The position's X.</param>
    /// <param name="y">The position's Y.</param>
    /// <param name="one">The value that stands for 1 in the position.</param>
    /// <param name="max">The value that stands for 1 in the result.</param>
    private static (int X, int Y, int Z) DecodeOctahedral(float x, float y, float one, float max)
    {
        x /= one;
        y /= one;
        float z = 1f - MathF.Abs(x) - MathF.Abs(y);
        float fold = MathF.Max(-z, 0f);
        x -= x >= 0f ? fold : -fold;
        y -= y >= 0f ? fold : -fold;
        float scale = max / MathF.Sqrt(x * x + y * y + z * z);
        return (Round(x * scale), Round(y * scale), Round(z * scale));
    }

    /// <summary>Applies the <c>QUATERNION</c> filter, in place.</summary>
    private static void FilterQuaternion(Span<short> data)
    {
        // The largest component is left out. The low 2 bits of the fourth value say which it is, and the rest stand for 1.
        for (int i = 0; i < data.Length; i += 4)
        {
            Span<short> q = data.Slice(i, 4);
            int largest = q[3] & 3;
            float scale = MathF.Sqrt(0.5f) / (q[3] | 3);
            float x = q[0] * scale, y = q[1] * scale, z = q[2] * scale;
            float w = MathF.Sqrt(MathF.Max(1f - x * x - y * y - z * z, 0f));
            q[(largest + 1) % 4] = (short)Round(x * short.MaxValue);
            q[(largest + 2) % 4] = (short)Round(y * short.MaxValue);
            q[(largest + 3) % 4] = (short)Round(z * short.MaxValue);
            q[largest] = (short)Round(w * short.MaxValue);
        }
    }

    /// <summary>Applies the <c>EXPONENTIAL</c> filter, turning the data into floats in place.</summary>
    private static void FilterExponential(byte[] data)
    {
        // Floats stored as an 8 bit exponent above a 24 bit mantissa, both signed.
        Span<int> encoded = MemoryMarshal.Cast<byte, int>(data.AsSpan());
        Span<float> decoded = MemoryMarshal.Cast<byte, float>(data.AsSpan());
        for (int i = 0; i < encoded.Length; i++)
        {
            int value = encoded[i];
            decoded[i] = MathF.ScaleB(value << 8 >> 8, value >> 24);
        }
    }

    /// <summary>Rounds to the nearest integer, with halves going away from zero.</summary>
    private static int Round(float value) => (int)MathF.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>Undoes zigzag encoding, which stores small negative numbers as small positive ones.</summary>
    private static uint UnZigZag(uint value) => value >> 1 ^ 0u - (value & 1);

    /// <summary>Reads an index stored relative to <paramref name="last"/>, and updates it.</summary>
    private static uint ReadIndex(ref Reader reader, ref uint last) => last += UnZigZag(reader.VarInt());

    /// <summary>Writes an index as 2 or 4 bytes, depending on the stride.</summary>
    private static void WriteIndex(byte[] result, int index, int stride, uint value)
    {
        if (stride == 2) MemoryMarshal.Cast<byte, ushort>(result.AsSpan())[index] = (ushort)value;
        else MemoryMarshal.Cast<byte, uint>(result.AsSpan())[index] = value;
    }

    /// <summary>Throws if the data is too short or starts with the wrong byte.</summary>
    private static void CheckHeader(ReadOnlySpan<byte> source, byte header, long minLength)
    {
        if (source.Length < minLength) throw Invalid("it is too short");
        if (source[0] != header) throw Invalid($"it starts with 0x{source[0]:x2} instead of 0x{header:x2}");
    }

    /// <summary>Creates the exception for invalid data.</summary>
    private static ImportException Invalid(string reason) => new($"Invalid EXT_meshopt_compression data: {reason}.");

    /// <summary>Reads through compressed data, throwing if it runs out.</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;

        public readonly int Remaining => _data.Length;

        /// <summary>Reads a number of bytes.</summary>
        public ReadOnlySpan<byte> Take(int count)
        {
            if (count > _data.Length) throw Invalid("it is too short");
            ReadOnlySpan<byte> taken = _data[..count];
            _data = _data[count..];
            return taken;
        }

        /// <summary>Reads one byte.</summary>
        public byte Byte() => Take(1)[0];

        /// <summary>Reads an integer stored in 1 to 5 bytes.</summary>
        public uint VarInt()
        {
            // 7 bits per byte, lowest first, with the high bit set on all but the last.
            uint value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte part = Byte();
                if (shift == 28 && part > 15) throw Invalid("an index doesn't fit in 32 bits");
                value |= (uint)(part & 127) << shift;
                if (part < 128) return value;
            }
        }
    }

    /// <summary>
    /// Remembers the most recent values, as many as its storage holds. Ones that were never written read as 0.
    /// </summary>
    private ref struct Fifo
    {
        private readonly Span<uint> _values;
        private int _next;

        /// <summary>Creates an empty queue. The storage's length must be a power of two.</summary>
        public Fifo(Span<uint> storage)
        {
            _values = storage;
            _values.Clear();
        }

        /// <summary>Gets a recent value, where 0 is the latest.</summary>
        public readonly uint Recent(int age) => _values[_next - 1 - age & _values.Length - 1];

        /// <summary>Adds a value, replacing the oldest.</summary>
        public void Push(uint value)
        {
            _values[_next] = value;
            _next = _next + 1 & _values.Length - 1;
        }
    }
}
