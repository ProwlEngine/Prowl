using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Lanes = System.Numerics.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>A box of a level's height samples, its arrays rented until <see cref="Dispose"/>.</summary>
internal readonly struct TerrainGrid(int x, int z, int width, int depth) : IDisposable
{
    public readonly int X = x, Z = z, Width = width, Depth = depth;
    public readonly ushort[] Samples = ArrayPool<ushort>.Shared.Rent(width * depth);

    public Span<ushort> Row(int j) => Samples.AsSpan((j - Z) * Width, Width);

    public void Dispose() => ArrayPool<ushort>.Shared.Return(Samples);
}

/// <summary>What the importer and runtime edits both bake from heights, so an edit gives what importing it would.</summary>
internal static class TerrainBake
{
    /// <summary>The farthest sample, in a level's own samples, the bake of one sample reads.</summary>
    public const int Reach = 32;

    /// <summary>The farthest <see cref="BoxFast"/> reads, no less than a vector so that a box grown by it always holds one.</summary>
    public static readonly int FastReach = Math.Max(8, Vector<float>.Count);

    private const int Directions = 8, FastDirections = 4;

    // Horizon search for ambient occlusion: per direction the sample offsets it looks at and how far away they are in samples
    private static readonly (int X, int Z, double Away)[] s_horizon = Horizon(Directions, [1, 2, 3, 4, 6, 8, 12, 16, 24, Reach]);
    private static readonly (int X, int Z, double Away)[] s_fastHorizon = Horizon(FastDirections, [2, 8]);

    /// <summary>
    /// Bakes a box of samples into four bytes each, row by row: normal x and z from central differences, horizon based
    /// ambient occlusion and a cavity mask from the four neighbours. The grid must hold <see cref="Reach"/> samples
    /// around the box, and the box be at least as wide as a vector of floats.
    /// </summary>
    public static void Box(in TerrainGrid grid, int x0, int z0, int width, int depth, double spacing, double metresPerUnit, byte[] output) =>
        Bake(grid, x0, z0, width, depth, spacing, metresPerUnit, output, s_horizon, Directions);

    /// <summary>
    /// As <see cref="Box"/>, the ambient occlusion only estimated from eight near samples, for heights changing every
    /// frame. The grid need only hold <see cref="FastReach"/> samples around the box.
    /// </summary>
    public static void BoxFast(in TerrainGrid grid, int x0, int z0, int width, int depth, double spacing, double metresPerUnit, byte[] output) =>
        Bake(grid, x0, z0, width, depth, spacing, metresPerUnit, output, s_fastHorizon, FastDirections);

    private static void Bake(in TerrainGrid grid, int x0, int z0, int width, int depth, double spacing, double metresPerUnit, byte[] output, (int X, int Z, double Away)[] horizon, int directions)
    {
        int stride = grid.Width, samples = grid.Width * grid.Depth;
        float[] heights = ArrayPool<float>.Shared.Rent(samples);
        int[] offsets = ArrayPool<int>.Shared.Rent(horizon.Length);
        float[] slopes = ArrayPool<float>.Shared.Rent(horizon.Length);
        try
        {
            ToFloats(grid.Samples.AsSpan(0, samples), heights);
            for (int i = 0; i < horizon.Length; i++)
            {
                offsets[i] = horizon[i].Z * stride + horizon[i].X;
                slopes[i] = (float)(metresPerUnit / (horizon[i].Away * spacing));
            }
            int first = (z0 - grid.Z) * stride + x0 - grid.X;
            // Rented arrays can be longer than asked for, so the horizon itself says how many steps a direction has
            int steps = horizon.Length / directions;
            float slope = (float)(metresPerUnit / spacing);
            Rows(depth, width, z => Row(heights, first + z * stride, stride, offsets, slopes, directions, steps, slope, output.AsSpan(z * width * 4, width * 4)));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(heights);
            ArrayPool<int>.Shared.Return(offsets);
            ArrayPool<float>.Shared.Return(slopes);
        }
    }

    private static void Row(float[] heights, int first, int stride, int[] offsets, float[] slopes, int directions, int steps, float slope, Span<byte> output)
    {
        int width = output.Length / 4, count = Vector<float>.Count;
        ref float centre = ref heights[first];
        ref byte target = ref MemoryMarshal.GetReference(output);
        Vector<float> one = Vector<float>.One, half = new(0.5f);

        // The last vector overlaps the one before it where the width is no multiple of a vector
        for (int x = 0; ; x = Math.Min(x + count, width - count))
        {
            ref float at = ref Unsafe.Add(ref centre, x);
            Vector<float> h = Lanes.LoadUnsafe(ref at);
            Vector<float> left = Lanes.LoadUnsafe(ref Unsafe.Add(ref at, -1)), right = Lanes.LoadUnsafe(ref Unsafe.Add(ref at, 1));
            Vector<float> back = Lanes.LoadUnsafe(ref Unsafe.Add(ref at, -stride)), front = Lanes.LoadUnsafe(ref Unsafe.Add(ref at, stride));
            Vector<float> dx = (right - left) * (slope * 0.5f), dz = (front - back) * (slope * 0.5f);
            Vector<float> length = Lanes.SquareRoot(dx * dx + dz * dz + one);

            Vector<float> open = new(directions);
            for (int d = 0; d < directions; d++)
            {
                Vector<float> horizon = Vector<float>.Zero;
                for (int s = d * steps; s < (d + 1) * steps; s++)
                    horizon = Lanes.Max(horizon, (Lanes.LoadUnsafe(ref Unsafe.Add(ref at, offsets[s])) - h) * slopes[s]);
                open -= horizon / Lanes.SquareRoot(one + horizon * horizon);
            }
            Vector<float> cavity = half + ((left + right + back + front) * 0.25f - h) * (slope * 0.5f);

            Vector<int> packed = Bytes((one - dx / length) * 127.5f)
                | Bytes((one - dz / length) * 127.5f) << 8
                | Bytes(open * (255f / directions)) << 16
                | Bytes(Lanes.Min(Lanes.Max(cavity, Vector<float>.Zero), one) * 255f) << 24;
            Lanes.AsVectorByte(packed).StoreUnsafe(ref Unsafe.Add(ref target, x * 4));
            if (x == width - count)
                break;
        }
    }

    private static Vector<int> Bytes(Vector<float> value) => Lanes.ConvertToInt32(value + new Vector<float>(0.5f));

    private static void ToFloats(ReadOnlySpan<ushort> samples, Span<float> floats)
    {
        int i = 0, count = Vector<float>.Count;
        for (; i <= samples.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
        {
            Lanes.Widen(new Vector<ushort>(samples[i..]), out Vector<uint> low, out Vector<uint> high);
            Lanes.ConvertToSingle(Lanes.AsVectorInt32(low)).CopyTo(floats[i..]);
            Lanes.ConvertToSingle(Lanes.AsVectorInt32(high)).CopyTo(floats[(i + count)..]);
        }
        for (; i < samples.Length; i++)
            floats[i] = samples[i];
    }

    /// <summary>Each quarter's lowest and highest sample of a finest level page.</summary>
    public static void FinestBounds(TerrainPage page, Span<ushort> bounds) => FinestBounds(page.Heights, bounds);

    /// <summary>Each quarter's lowest and highest sample of a finest level page's heights.</summary>
    public static void FinestBounds(ReadOnlySpan<ushort> heights, Span<ushort> bounds)
    {
        const int Half = TerrainPage.Quads / 2;
        for (int q = 0; q < 4; q++)
        {
            int qx = q & 1, qz = q >> 1;
            ushort min = ushort.MaxValue, max = 0;
            for (int z = qz * Half; z <= (qz + 1) * Half; z++)
                Extremes(heights.Slice(TerrainPage.Index(qx * Half, z), Half + 1), ref min, ref max);
            bounds[q * 2] = min;
            bounds[q * 2 + 1] = max;
        }
    }

    private static void Extremes(ReadOnlySpan<ushort> samples, ref ushort min, ref ushort max)
    {
        Vector<ushort> low = new(min), high = new(max);
        int i = 0;
        for (; i <= samples.Length - Vector<ushort>.Count; i += Vector<ushort>.Count)
        {
            Vector<ushort> values = new(samples[i..]);
            low = Lanes.Min(low, values);
            high = Lanes.Max(high, values);
        }
        for (int lane = 0; lane < Vector<ushort>.Count; lane++)
        {
            min = Math.Min(min, low[lane]);
            max = Math.Max(max, high[lane]);
        }
        for (; i < samples.Length; i++)
        {
            min = Math.Min(min, samples[i]);
            max = Math.Max(max, samples[i]);
        }
    }

    public delegate ReadOnlySpan<ushort> BoundsLookup(int x, int z);

    /// <summary>A coarser page's quarter bounds, each covering exactly one page of the level below, given that page's bounds or empty where it has none.</summary>
    public static void CoarseBounds(TerrainPageKey key, TerrainHeader header, BoundsLookup below, Span<ushort> bounds)
    {
        for (int q = 0; q < 4; q++)
        {
            int qx = q & 1, qz = q >> 1;
            int childX = Math.Min(key.X * 2 + qx, header.PagesX(key.Level - 1) - 1);
            int childZ = Math.Min(key.Z * 2 + qz, header.PagesZ(key.Level - 1) - 1);
            ReadOnlySpan<ushort> child = below(childX, childZ);
            ushort min = ushort.MaxValue, max = 0;
            for (int c = 0; child.Length >= 8 && c < 4; c++)
            {
                min = Math.Min(min, child[c * 2]);
                max = Math.Max(max, child[c * 2 + 1]);
            }
            bounds[q * 2] = min;
            bounds[q * 2 + 1] = max;
        }
    }

    /// <summary>Runs an action per row, across threads once the rows hold enough samples to be worth it.</summary>
    public static void Rows(int count, int samplesEach, Action<int> row)
    {
        if (count > 1 && count * (long)samplesEach > 1 << 15)
            Parallel.For(0, count, row);
        else
            for (int i = 0; i < count; i++)
                row(i);
    }

    private static (int X, int Z, double Away)[] Horizon(int directions, int[] steps)
    {
        (int, int, double)[] horizon = new (int, int, double)[directions * steps.Length];
        for (int i = 0; i < horizon.Length; i++)
        {
            double angle = i / steps.Length * Math.Tau / directions;
            int step = steps[i % steps.Length];
            int x = (int)Math.Round(Math.Cos(angle) * step), z = (int)Math.Round(Math.Sin(angle) * step);
            horizon[i] = (x, z, Math.Sqrt(x * x + z * z));
        }
        return horizon;
    }
}
