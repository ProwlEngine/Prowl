// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

using Prowl.Aperture.Decoders.Dds;

namespace Prowl.Aperture.Encoders.Blocks;

/// <summary>
/// BC6H: sixteen RGB half floats a block, in fourteen modes that trade endpoint precision against
/// how far apart the endpoints may be and whether the block splits into two groups of pixels.
/// <para>
/// Everything is measured on the bit patterns of the halves read as integers, which is the scale
/// the format interpolates on and is close to logarithmic, so an error in a dark pixel counts for
/// as much as the same relative error in a bright one. Each group starts on its principal axis and
/// is refined by least squares against its own index choice; every candidate is scored by
/// expanding it exactly as the decoder would. Mode tables and bit positions come from
/// <see cref="BlockTables"/>, shared with <see cref="Bc6h"/>, so any block written here reads back
/// through the same description.
/// </para>
/// </summary>
internal sealed class Bc6hBlockEncoder : IBlockEncoder
{
    /// <summary>The largest finite half, as a bit pattern.</summary>
    private const int MaxHalf = 0x7BFF;

    private const int FieldMode = 1;
    private const int FieldShape = 2;
    private const int FieldFirst = 3;

    // Rows of BlockTables.Bc6Modes. One region modes first: the plain ten bit mode, then the
    // ones that store the second endpoint as a difference at higher precision.
    private static readonly int[] s_oneRegionRows = [10, 11, 12, 13];
    private static readonly int[] s_twoRegionRows = [9, 0, 1, 2, 3, 4, 5, 6, 7, 8];

    private readonly bool _signed;
    private readonly int _shapes;
    private readonly int _refinements;
    private readonly int _nudgeRounds;
    private readonly long _partitionThreshold;

    /// <summary>Creates an encoder that searches as hard as <paramref name="quality"/> asks.</summary>
    /// <param name="quality">How many modes, shapes and refinement passes to try per block.</param>
    /// <param name="signed">Whether to write the signed variant, which keeps negative values.</param>
    public Bc6hBlockEncoder(TextureEncodeQuality quality, bool signed)
    {
        _signed = signed;

        switch (quality)
        {
            case TextureEncodeQuality.Fast:
                _shapes = 0;
                _refinements = 1;
                _nudgeRounds = 0;
                break;

            case TextureEncodeQuality.Balanced:
                _shapes = 4;
                _refinements = 2;
                _nudgeRounds = 0;
                _partitionThreshold = 48;
                break;

            default:
                _shapes = 32;
                _refinements = 3;
                _nudgeRounds = 4;
                break;
        }
    }

    /// <summary>BC6H blocks are fitted to three half floats a pixel.</summary>
    public PixelFormat InputFormat => PixelFormat.RgbF16;

    /// <summary>Creates the working buffers one thread needs to encode blocks.</summary>
    /// <returns>A new scratch object to pass to <see cref="EncodeBlock"/> on the same thread.</returns>
    public object CreateScratch() => new Scratch();

    /// <summary>Encodes a single 4x4 block of RGB half floats into a 16 byte BC6H block.</summary>
    /// <param name="pixels">The 16 source pixels, in row-major order, six bytes each.</param>
    /// <param name="output">The buffer that receives the 16 byte encoded block.</param>
    /// <param name="scratch">Working buffers from <see cref="CreateScratch"/>, owned by the calling thread.</param>
    public void EncodeBlock(ReadOnlySpan<byte> pixels, Span<byte> output, object scratch)
    {
        Scratch s = (Scratch)scratch;
        Load(pixels, s);

        s.Best.Error = long.MaxValue;

        FitRegion(s, groups: 0, shape: 0, region: 0, s.Fitted);
        foreach (int row in s_oneRegionRows)
            TryMode(s, row, 0);

        if (_shapes > 0 && s.Best.Error > _partitionThreshold)
        {
            int count = RankShapes(s);
            for (int i = 0; i < count; i++)
            {
                int shape = s.Ranking[i].Shape;
                FitRegion(s, groups: 1, shape, region: 0, s.Fitted);
                FitRegion(s, groups: 1, shape, region: 1, s.Fitted);

                foreach (int row in s_twoRegionRows)
                    TryMode(s, row, shape);
            }
        }

        if (_nudgeRounds > 0)
            Nudge(s);

        Pack(s.Best, output);
    }

    /// <summary>Reads the halves as integers on the scale the format interpolates on.</summary>
    private void Load(ReadOnlySpan<byte> pixels, Scratch s)
    {
        ReadOnlySpan<ushort> halves = MemoryMarshal.Cast<byte, ushort>(pixels[..96]);

        for (int i = 0; i < 48; i++)
        {
            int h = halves[i];
            bool negative = (h & 0x8000) != 0;
            int magnitude = h & 0x7FFF;

            if (magnitude >= 0x7C00)
            {
                // Infinity becomes the largest finite value and NaN becomes zero.
                magnitude = magnitude == 0x7C00 ? MaxHalf : 0;
            }

            int value = _signed
                ? (negative ? -magnitude : magnitude)
                : (negative ? 0 : magnitude);

            s.Target[i] = value;

            // Undo the decoder's last scaling, so interpolation is linear in these values.
            s.Value[i] = value * (_signed ? 32f / 31f : 64f / 31f);
        }
    }

    /// <summary>Fits, quantises and scores one mode, then refines it by least squares while that helps.</summary>
    private void TryMode(Scratch s, int row, int shape)
    {
        Quantise(s.Fitted, row, s.Quantised);
        if (!Evaluate(s, row, shape, s.Quantised, s.Trial))
            return;

        Keep(s, s.Trial);

        for (int pass = 0; pass < _refinements; pass++)
        {
            int groups = BlockTables.Bc6Modes[(row * 16) + 1];
            for (int region = 0; region <= groups; region++)
                LeastSquares(s, groups, shape, region, s.Trial.Indices, s.Refined);

            Quantise(s.Refined, row, s.Quantised);
            if (!Evaluate(s, row, shape, s.Quantised, s.Second) || s.Second.Error >= s.Trial.Error)
                return;

            s.Trial.CopyFrom(s.Second);
            Keep(s, s.Trial);
        }
    }

    /// <summary>Makes <paramref name="candidate"/> the best block so far if it beats it.</summary>
    private static void Keep(Scratch s, Candidate candidate)
    {
        if (candidate.Error < s.Best.Error)
            s.Best.CopyFrom(candidate);
    }

    /// <summary>Tries moving each stored endpoint component a step either way while that lowers the error.</summary>
    private void Nudge(Scratch s)
    {
        if (s.Best.Error == 0 || s.Best.Error == long.MaxValue)
            return;

        for (int round = 0; round < _nudgeRounds; round++)
        {
            bool improved = false;
            int row = s.Best.Row;
            int count = (BlockTables.Bc6Modes[(row * 16) + 1] + 1) * 6;

            for (int j = 0; j < count; j++)
            {
                for (int step = -1; step <= 1; step += 2)
                {
                    s.Best.Q.CopyTo(s.Quantised, 0);
                    int bits = BlockTables.Bc6Modes[(row * 16) + 4 + (j % 3)];
                    int value = s.Quantised[j] + step;
                    if (value < MinQuantised(bits) || value > MaxQuantised(bits))
                        continue;

                    s.Quantised[j] = value;
                    if (Evaluate(s, row, s.Best.Shape, s.Quantised, s.Trial) && s.Trial.Error < s.Best.Error)
                    {
                        s.Best.CopyFrom(s.Trial);
                        improved = true;
                    }
                }
            }

            if (!improved)
                return;
        }
    }

    /// <summary>
    /// Ranks the two region shapes by how far each group's pixels fall from a straight line through
    /// them, and returns how many of the best to try.
    /// </summary>
    private int RankShapes(Scratch s)
    {
        Span<float> unused = stackalloc float[12];

        for (int shape = 0; shape < 32; shape++)
        {
            float residual = FitRegion(s, 1, shape, 0, unused) + FitRegion(s, 1, shape, 1, unused);
            s.Ranking[shape] = (residual, shape);
        }

        Array.Sort(s.Ranking, (a, b) => a.Score.CompareTo(b.Score));
        return Math.Min(_shapes, 32);
    }

    /// <summary>
    /// Puts a group's endpoints at the extremes of its pixels along their principal axis, writing
    /// them to <paramref name="ends"/> at the group's two endpoint slots. Returns the squared
    /// distance of the pixels from that axis.
    /// </summary>
    private float FitRegion(Scratch s, int groups, int shape, int region, Span<float> ends)
    {
        Span<float> mean = stackalloc float[3];
        int count = 0;

        for (int i = 0; i < 16; i++)
        {
            if (GroupOf(groups, shape, i) != region)
                continue;

            count++;
            for (int c = 0; c < 3; c++)
                mean[c] += s.Value[(i * 3) + c];
        }

        if (count == 0)
            return 0;

        for (int c = 0; c < 3; c++)
            mean[c] /= count;

        // Covariance: xx, xy, xz, yy, yz, zz.
        Span<float> cov = stackalloc float[6];
        float total = 0;

        for (int i = 0; i < 16; i++)
        {
            if (GroupOf(groups, shape, i) != region)
                continue;

            float x = s.Value[i * 3] - mean[0];
            float y = s.Value[(i * 3) + 1] - mean[1];
            float z = s.Value[(i * 3) + 2] - mean[2];
            cov[0] += x * x;
            cov[1] += x * y;
            cov[2] += x * z;
            cov[3] += y * y;
            cov[4] += y * z;
            cov[5] += z * z;
            total += (x * x) + (y * y) + (z * z);
        }

        // Power iteration, starting from the channel that varies most.
        float ax, ay, az;
        if (cov[0] >= cov[3] && cov[0] >= cov[5])
            (ax, ay, az) = (cov[0], cov[1], cov[2]);
        else if (cov[3] >= cov[5])
            (ax, ay, az) = (cov[1], cov[3], cov[4]);
        else
            (ax, ay, az) = (cov[2], cov[4], cov[5]);

        for (int iteration = 0; iteration < 8; iteration++)
        {
            float nx = (cov[0] * ax) + (cov[1] * ay) + (cov[2] * az);
            float ny = (cov[1] * ax) + (cov[3] * ay) + (cov[4] * az);
            float nz = (cov[2] * ax) + (cov[4] * ay) + (cov[5] * az);
            float length = MathF.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
            if (length < 1e-12f)
                break;

            (ax, ay, az) = (nx / length, ny / length, nz / length);
        }

        float norm = MathF.Sqrt((ax * ax) + (ay * ay) + (az * az));
        if (norm < 1e-12f)
        {
            (ax, ay, az) = (0, 0, 0);
        }
        else
        {
            ax /= norm;
            ay /= norm;
            az /= norm;
        }

        float low = float.MaxValue, high = float.MinValue, along = 0;
        for (int i = 0; i < 16; i++)
        {
            if (GroupOf(groups, shape, i) != region)
                continue;

            float t = ((s.Value[i * 3] - mean[0]) * ax) + ((s.Value[(i * 3) + 1] - mean[1]) * ay) +
                      ((s.Value[(i * 3) + 2] - mean[2]) * az);
            low = Math.Min(low, t);
            high = Math.Max(high, t);
            along += t * t;
        }

        int first = region * 6;
        ends[first] = Clamp(mean[0] + (ax * low));
        ends[first + 1] = Clamp(mean[1] + (ay * low));
        ends[first + 2] = Clamp(mean[2] + (az * low));
        ends[first + 3] = Clamp(mean[0] + (ax * high));
        ends[first + 4] = Clamp(mean[1] + (ay * high));
        ends[first + 5] = Clamp(mean[2] + (az * high));

        return Math.Max(0, total - along);
    }

    /// <summary>Solves for the endpoints of one group that best fit its pixels at their chosen indices.</summary>
    private void LeastSquares(Scratch s, int groups, int shape, int region, ReadOnlySpan<int> indices,
                              Span<float> ends)
    {
        ReadOnlySpan<byte> weights = groups > 0 ? BlockTables.Weights3 : BlockTables.Weights4;
        float aa = 0, ab = 0, bb = 0;
        Span<float> ra = stackalloc float[3];
        Span<float> rb = stackalloc float[3];
        Span<float> mean = stackalloc float[3];
        int count = 0;

        for (int i = 0; i < 16; i++)
        {
            if (GroupOf(groups, shape, i) != region)
                continue;

            float t = weights[indices[i]] / 64f;
            float u = 1 - t;
            aa += u * u;
            ab += u * t;
            bb += t * t;
            count++;

            for (int c = 0; c < 3; c++)
            {
                float v = s.Value[(i * 3) + c];
                ra[c] += u * v;
                rb[c] += t * v;
                mean[c] += v;
            }
        }

        int first = region * 6;
        float det = (aa * bb) - (ab * ab);

        for (int c = 0; c < 3; c++)
        {
            if (count == 0 || MathF.Abs(det) < 1e-6f)
            {
                // Every pixel at one index: both endpoints at the average is the best a line can do.
                float average = count == 0 ? 0 : mean[c] / count;
                ends[first + c] = Clamp(average);
                ends[first + 3 + c] = Clamp(average);
                continue;
            }

            ends[first + c] = Clamp(((bb * ra[c]) - (ab * rb[c])) / det);
            ends[first + 3 + c] = Clamp(((aa * rb[c]) - (ab * ra[c])) / det);
        }
    }

    /// <summary>Rounds every endpoint to the nearest value the mode can store at its base precision.</summary>
    private void Quantise(ReadOnlySpan<float> ends, int row, Span<int> quantised)
    {
        ReadOnlySpan<byte> info = BlockTables.Bc6Modes.Slice(row * 16, 16);
        int endpoints = (info[1] + 1) * 2;

        for (int k = 0; k < endpoints; k++)
        {
            for (int c = 0; c < 3; c++)
                quantised[(k * 3) + c] = QuantiseValue(ends[(k * 3) + c], info[4 + c]);
        }
    }

    /// <summary>The stored value whose expansion lands nearest <paramref name="value"/>.</summary>
    private int QuantiseValue(float value, int bits)
    {
        int estimate;
        if (_signed)
        {
            if (bits >= 16)
                return Math.Clamp((int)MathF.Round(value), -32767, 32767);

            estimate = (int)(MathF.Abs(value) * (1 << (bits - 1)) / 32768f);
            if (value < 0)
                estimate = -estimate;
        }
        else
        {
            if (bits >= 15)
                return Math.Clamp((int)MathF.Round(value), 0, (1 << bits) - 1);

            estimate = (int)(value * (1 << bits) / 65536f);
        }

        int best = estimate;
        float bestDistance = float.MaxValue;

        for (int q = estimate - 1; q <= estimate + 1; q++)
        {
            int candidate = Math.Clamp(q, MinQuantised(bits), MaxQuantised(bits));
            float distance = MathF.Abs(Bc6h.Unquantise(candidate, bits, _signed) - value);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    private int MinQuantised(int bits) => _signed ? -((1 << (bits - 1)) - 1) : 0;

    private int MaxQuantised(int bits) => _signed ? (1 << (bits - 1)) - 1 : (1 << bits) - 1;

    /// <summary>
    /// Scores quantised endpoints as the decoder would expand them, choosing each pixel's index and
    /// orienting each group so its anchor pixel's index fits a bit short. Returns false where the
    /// mode cannot store the endpoints, which happens when a difference outgrows its width.
    /// </summary>
    private bool Evaluate(Scratch s, int row, int shape, ReadOnlySpan<int> quantised, Candidate result)
    {
        ReadOnlySpan<byte> info = BlockTables.Bc6Modes.Slice(row * 16, 16);
        int groups = info[1];
        bool transformed = info[2] != 0;
        int levels = groups > 0 ? 8 : 16;
        int endpoints = (groups + 1) * 2;
        ReadOnlySpan<byte> weights = groups > 0 ? BlockTables.Weights3 : BlockTables.Weights4;

        result.Row = row;
        result.Shape = shape;
        quantised[..(endpoints * 3)].CopyTo(result.Q);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (transformed)
                ClampToBase(result.Q, info, endpoints);

            // Every level of each group's palette, exactly as the decoder makes it.
            Span<int> palette = s.Palette;
            for (int region = 0; region <= groups; region++)
            {
                for (int c = 0; c < 3; c++)
                {
                    int bits = info[4 + c];
                    int low = Bc6h.Unquantise(result.Q[(region * 6) + c], bits, _signed);
                    int high = Bc6h.Unquantise(result.Q[(region * 6) + 3 + c], bits, _signed);

                    for (int k = 0; k < levels; k++)
                    {
                        int w = weights[k];
                        int mixed = ((low * (64 - w)) + (high * w) + 32) >> 6;
                        palette[(((region * 16) + k) * 3) + c] = Bc6h.Finish(mixed, _signed);
                    }
                }
            }

            long error = 0;
            for (int i = 0; i < 16; i++)
            {
                int region = GroupOf(groups, shape, i);
                int t0 = s.Target[i * 3], t1 = s.Target[(i * 3) + 1], t2 = s.Target[(i * 3) + 2];
                long bestError = long.MaxValue;
                int bestIndex = 0;

                for (int k = 0; k < levels; k++)
                {
                    int at = ((region * 16) + k) * 3;
                    long d0 = palette[at] - t0, d1 = palette[at + 1] - t1, d2 = palette[at + 2] - t2;
                    long e = (d0 * d0) + (d1 * d1) + (d2 * d2);
                    if (e < bestError)
                    {
                        bestError = e;
                        bestIndex = k;
                    }
                }

                result.Indices[i] = bestIndex;
                error += bestError;
            }

            result.Error = error;

            // The anchor pixel's index is stored without its top bit, so it must sit in the
            // lower half. Swapping a group's endpoints mirrors its indices without changing a pixel,
            // because the weights are symmetric.
            for (int region = 0; region <= groups; region++)
            {
                int anchor = BlockTables.FixUps[(((groups * 64) + shape) * 3) + region];
                if (result.Indices[anchor] < levels / 2)
                    continue;

                for (int c = 0; c < 3; c++)
                {
                    (result.Q[(region * 6) + c], result.Q[(region * 6) + 3 + c]) =
                        (result.Q[(region * 6) + 3 + c], result.Q[(region * 6) + c]);
                }

                for (int i = 0; i < 16; i++)
                {
                    if (GroupOf(groups, shape, i) == region)
                        result.Indices[i] = levels - 1 - result.Indices[i];
                }
            }

            if (!transformed || DifferencesFit(result.Q, info, endpoints))
                return true;

            // Swapping the first group moved the base; clamp against the new one and try again.
        }

        return false;
    }

    /// <summary>Pulls every later endpoint to within the difference its mode can store from the first.</summary>
    private void ClampToBase(Span<int> q, ReadOnlySpan<byte> info, int endpoints)
    {
        for (int k = 1; k < endpoints; k++)
        {
            for (int c = 0; c < 3; c++)
            {
                int bits = info[4 + c];
                int width = info[4 + (k * 3) + c];
                int low = Math.Max(q[c] - (1 << (width - 1)), MinQuantised(bits));
                int high = Math.Min(q[c] + (1 << (width - 1)) - 1, MaxQuantised(bits));
                q[(k * 3) + c] = Math.Clamp(q[(k * 3) + c], low, high);
            }
        }
    }

    /// <summary>Whether every later endpoint's difference from the first fits the width it is stored in.</summary>
    private static bool DifferencesFit(ReadOnlySpan<int> q, ReadOnlySpan<byte> info, int endpoints)
    {
        for (int k = 1; k < endpoints; k++)
        {
            for (int c = 0; c < 3; c++)
            {
                int width = info[4 + (k * 3) + c];
                int difference = Wrap(q[(k * 3) + c] - q[c], info[4 + c]);
                if (difference < -(1 << (width - 1)) || difference > (1 << (width - 1)) - 1)
                    return false;
            }
        }

        return true;
    }

    /// <summary>Brings a difference into the signed range of the base width, as the decoder's wrap would.</summary>
    private static int Wrap(int value, int bits)
    {
        int mask = (1 << bits) - 1;
        value &= mask;
        return value >= 1 << (bits - 1) ? value - (1 << bits) : value;
    }

    /// <summary>Writes the mode, shape, endpoints and indices into their bit positions.</summary>
    private static void Pack(Candidate best, Span<byte> output)
    {
        output[..16].Clear();

        ReadOnlySpan<byte> info = BlockTables.Bc6Modes.Slice(best.Row * 16, 16);
        int code = info[0];
        int groups = info[1];
        bool transformed = info[2] != 0;
        int indexBits = info[3];
        int endpoints = (groups + 1) * 2;
        int header = groups > 0 ? 82 : 65;

        Span<int> stored = stackalloc int[12];
        for (int k = 0; k < endpoints; k++)
        {
            for (int c = 0; c < 3; c++)
            {
                int width = info[4 + (k * 3) + c];
                int value = transformed && k > 0
                    ? Wrap(best.Q[(k * 3) + c] - best.Q[c], info[4 + c])
                    : best.Q[(k * 3) + c];

                stored[(k * 3) + c] = value & ((1 << width) - 1);
            }
        }

        ReadOnlySpan<byte> layout = BlockTables.Bc6Layout;
        for (int at = 0; at < header; at++)
        {
            int field = layout[((best.Row * 82) + at) * 2];
            int bit = layout[(((best.Row * 82) + at) * 2) + 1];

            int value = field switch
            {
                FieldMode => code >> bit,
                FieldShape => best.Shape >> bit,
                >= FieldFirst => stored[(((field - FieldFirst) & 3) * 3) + ((field - FieldFirst) >> 2)] >> bit,
                _ => 0,
            };

            if ((value & 1) != 0)
                output[at >> 3] |= (byte)(1 << (at & 7));
        }

        int position = header;
        for (int i = 0; i < 16; i++)
        {
            bool anchor = false;
            for (int region = 0; region <= groups; region++)
                anchor |= BlockTables.FixUps[(((groups * 64) + best.Shape) * 3) + region] == i;

            int bits = anchor ? indexBits - 1 : indexBits;
            for (int b = 0; b < bits; b++, position++)
            {
                if (((best.Indices[i] >> b) & 1) != 0)
                    output[position >> 3] |= (byte)(1 << (position & 7));
            }
        }
    }

    private static int GroupOf(int groups, int shape, int pixel) =>
        BlockTables.Partitions[(((groups * 64) + shape) * 16) + pixel];

    private float Clamp(float value) => _signed
        ? Math.Clamp(value, -32767f, 32767f)
        : Math.Clamp(value, 0f, 65535f);

    /// <summary>One way of storing a block: its mode, shape, stored endpoints, indices and error.</summary>
    private sealed class Candidate
    {
        public int Row;
        public int Shape;
        public readonly int[] Q = new int[12];
        public readonly int[] Indices = new int[16];
        public long Error;

        public void CopyFrom(Candidate other)
        {
            Row = other.Row;
            Shape = other.Shape;
            other.Q.CopyTo(Q, 0);
            other.Indices.CopyTo(Indices, 0);
            Error = other.Error;
        }
    }

    /// <summary>Per-thread working buffers.</summary>
    private sealed class Scratch
    {
        public readonly int[] Target = new int[48];
        public readonly float[] Value = new float[48];
        public readonly float[] Fitted = new float[12];
        public readonly float[] Refined = new float[12];
        public readonly int[] Quantised = new int[12];
        public readonly int[] Palette = new int[2 * 16 * 3];
        public readonly (float Score, int Shape)[] Ranking = new (float, int)[32];
        public readonly Candidate Trial = new();
        public readonly Candidate Second = new();
        public readonly Candidate Best = new();
    }
}
