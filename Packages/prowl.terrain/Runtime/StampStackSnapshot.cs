// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

using Prowl.Graphite.Rendering;
using Prowl.Vector;

using GTerrain = Prowl.Graphite.Rendering.TerrainData;

namespace Prowl.Runtime.Terrain;

/// <summary>
/// Spatial index of stamps across finest-level 128x128 page tiles, separating whole-terrain stamps from localized ones
/// while gathering any tile range in exact ascending stack order.
/// </summary>
internal readonly struct StampIndex
{
    private const int TileShift = 7; // TerrainPage.Quads == 128 == 1 << 7
    private const int StackWords = 8; // Covers up to 512 stamps without renting a bitset

    private readonly int[] _global;
    private readonly int[] _offsets;
    private readonly int[] _indices;
    private readonly int _pagesX;
    private readonly int _pagesZ;
    private readonly int _stampCount;

    private StampIndex(int[] global, int[] offsets, int[] indices, int pagesX, int pagesZ, int stampCount) =>
        (_global, _offsets, _indices, _pagesX, _pagesZ, _stampCount) = (global, offsets, indices, pagesX, pagesZ, stampCount);

    public int StampCount => _stampCount;

    public static StampIndex Build<T>(T[] stamps, in StampGrid grid, int pagesX, int pagesZ) where T : struct, IStampEval<T>
    {
        int count = stamps.Length;
        if (count == 0)
            return new StampIndex([], [], [], pagesX, pagesZ, 0);

        int bucketCount = pagesX * pagesZ;
        List<int> globals = [];
        int[] counts = ArrayPool<int>.Shared.Rent(bucketCount);
        int[] lastStamp = ArrayPool<int>.Shared.Rent(bucketCount);
        try
        {
            counts.AsSpan(0, bucketCount).Clear();
            lastStamp.AsSpan(0, bucketCount).Fill(-1);
            int totalLocalized = 0;

            for (int s = 0; s < count; s++)
            {
                StampFootprint footprint = stamps[s].Footprint;
                if (footprint.Path is { } path)
                {
                    float reach = footprint.ReachOf(path);
                    Float2 margin = new(reach, reach);
                    for (int r = 0; r < path.RunCount; r++)
                    {
                        path.GetRunBounds(r, out Float2 rMin, out Float2 rMax, out _, out _);
                        CellRect cells = grid.CellsOver(rMin - margin, rMax + margin);
                        if (!cells.IsEmpty)
                            CountRect(cells, s, pagesX, pagesZ, counts, lastStamp, ref totalLocalized);
                    }
                    continue;
                }

                CellRect bounds = footprint.Bounds;
                if (bounds.IsEmpty)
                    continue;
                int bx0 = Bucket(bounds.I0, pagesX), bx1 = Bucket(bounds.I1, pagesX);
                int bz0 = Bucket(bounds.J0, pagesZ), bz1 = Bucket(bounds.J1, pagesZ);
                if (footprint.Everywhere || bx0 == 0 && bx1 == pagesX - 1 && bz0 == 0 && bz1 == pagesZ - 1)
                {
                    globals.Add(s);
                    continue;
                }
                for (int bz = bz0; bz <= bz1; bz++)
                {
                    int row = bz * pagesX;
                    for (int bx = bx0; bx <= bx1; bx++)
                    {
                        counts[row + bx]++;
                        totalLocalized++;
                    }
                }
            }

            int[] globalArray = globals.Count > 0 ? [.. globals] : [];
            if (totalLocalized == 0)
                return new StampIndex(globalArray, [], [], pagesX, pagesZ, count);

            int[] offsets = new int[bucketCount + 1];
            int sum = 0;
            for (int b = 0; b < bucketCount; b++)
            {
                offsets[b] = sum;
                sum += counts[b];
            }
            offsets[bucketCount] = sum;

            int[] indices = new int[totalLocalized];
            // Reuse counts as per-bucket write cursors for the fill pass
            offsets.AsSpan(0, bucketCount).CopyTo(counts);
            lastStamp.AsSpan(0, bucketCount).Fill(-1);
            int nextGlobal = 0;
            for (int s = 0; s < count; s++)
            {
                if (nextGlobal < globalArray.Length && globalArray[nextGlobal] == s)
                {
                    nextGlobal++;
                    continue;
                }
                StampFootprint footprint = stamps[s].Footprint;
                if (footprint.Path is { } path)
                {
                    float reach = footprint.ReachOf(path);
                    Float2 margin = new(reach, reach);
                    for (int r = 0; r < path.RunCount; r++)
                    {
                        path.GetRunBounds(r, out Float2 rMin, out Float2 rMax, out _, out _);
                        CellRect cells = grid.CellsOver(rMin - margin, rMax + margin);
                        if (!cells.IsEmpty)
                            FillRect(cells, s, pagesX, pagesZ, counts, lastStamp, indices);
                    }
                    continue;
                }

                CellRect bounds = footprint.Bounds;
                if (bounds.IsEmpty)
                    continue;
                int bx0 = Bucket(bounds.I0, pagesX), bx1 = Bucket(bounds.I1, pagesX);
                int bz0 = Bucket(bounds.J0, pagesZ), bz1 = Bucket(bounds.J1, pagesZ);
                for (int bz = bz0; bz <= bz1; bz++)
                {
                    int row = bz * pagesX;
                    for (int bx = bx0; bx <= bx1; bx++)
                        indices[counts[row + bx]++] = s;
                }
            }

            return new StampIndex(globalArray, offsets, indices, pagesX, pagesZ, count);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(counts);
            ArrayPool<int>.Shared.Return(lastStamp);
        }
    }

    /// <summary>
    /// Writes every stamp index overlapping finest samples [fx0..fx1] x [fz0..fz1] into <paramref name="destination"/>
    /// in ascending stack order, returning how many were written.
    /// </summary>
    public int Gather(int fx0, int fz0, int fx1, int fz1, Span<int> destination)
    {
        if (_stampCount == 0)
            return 0;
        if (_indices.Length == 0)
        {
            _global.CopyTo(destination);
            return _global.Length;
        }

        int bx0 = Bucket(fx0, _pagesX), bx1 = Bucket(fx1, _pagesX);
        int bz0 = Bucket(fz0, _pagesZ), bz1 = Bucket(fz1, _pagesZ);
        if (bx0 == bx1 && bz0 == bz1)
        {
            int b = bz0 * _pagesX + bx0;
            ReadOnlySpan<int> local = _indices.AsSpan(_offsets[b], _offsets[b + 1] - _offsets[b]);
            if (_global.Length == 0)
            {
                local.CopyTo(destination);
                return local.Length;
            }
            if (local.Length == 0)
            {
                _global.CopyTo(destination);
                return _global.Length;
            }
            return MergeSorted(_global, local, destination);
        }

        int words = (_stampCount + 63) >> 6;
        ulong[]? rentedBits = words > StackWords ? ArrayPool<ulong>.Shared.Rent(words) : null;
        try
        {
            Span<ulong> bits = rentedBits != null ? rentedBits.AsSpan(0, words) : stackalloc ulong[words];
            bits.Clear();
            foreach (int s in _global)
                bits[s >> 6] |= 1UL << (s & 63);
            for (int bz = bz0; bz <= bz1; bz++)
            {
                int row = bz * _pagesX;
                for (int bx = bx0; bx <= bx1; bx++)
                {
                    int b = row + bx;
                    for (int k = _offsets[b], end = _offsets[b + 1]; k < end; k++)
                    {
                        int s = _indices[k];
                        bits[s >> 6] |= 1UL << (s & 63);
                    }
                }
            }

            int count = 0;
            for (int w = 0; w < words; w++)
            {
                ulong mask = bits[w];
                int baseIndex = w << 6;
                while (mask != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(mask);
                    destination[count++] = baseIndex + bit;
                    mask &= mask - 1;
                }
            }
            return count;
        }
        finally
        {
            if (rentedBits != null)
                ArrayPool<ulong>.Shared.Return(rentedBits);
        }
    }

    private static int Bucket(int finestSample, int pages) => Math.Clamp(finestSample >> TileShift, 0, pages - 1);

    private static void CountRect(CellRect cells, int stamp, int pagesX, int pagesZ, int[] counts, int[] lastStamp, ref int total)
    {
        int bx0 = Bucket(cells.I0, pagesX), bx1 = Bucket(cells.I1, pagesX);
        int bz0 = Bucket(cells.J0, pagesZ), bz1 = Bucket(cells.J1, pagesZ);
        for (int bz = bz0; bz <= bz1; bz++)
        {
            int row = bz * pagesX;
            for (int bx = bx0; bx <= bx1; bx++)
            {
                int b = row + bx;
                if (lastStamp[b] == stamp)
                    continue;
                lastStamp[b] = stamp;
                counts[b]++;
                total++;
            }
        }
    }

    private static void FillRect(CellRect cells, int stamp, int pagesX, int pagesZ, int[] cursors, int[] lastStamp, int[] indices)
    {
        int bx0 = Bucket(cells.I0, pagesX), bx1 = Bucket(cells.I1, pagesX);
        int bz0 = Bucket(cells.J0, pagesZ), bz1 = Bucket(cells.J1, pagesZ);
        for (int bz = bz0; bz <= bz1; bz++)
        {
            int row = bz * pagesX;
            for (int bx = bx0; bx <= bx1; bx++)
            {
                int b = row + bx;
                if (lastStamp[b] == stamp)
                    continue;
                lastStamp[b] = stamp;
                indices[cursors[b]++] = stamp;
            }
        }
    }

    private static int MergeSorted(ReadOnlySpan<int> a, ReadOnlySpan<int> b, Span<int> destination)
    {
        int ia = 0, ib = 0, o = 0;
        while (ia < a.Length && ib < b.Length)
            destination[o++] = a[ia] < b[ib] ? a[ia++] : b[ib++];
        if (ia < a.Length)
        {
            a[ia..].CopyTo(destination[o..]);
            o += a.Length - ia;
        }
        if (ib < b.Length)
        {
            b[ib..].CopyTo(destination[o..]);
            o += b.Length - ib;
        }
        return o;
    }
}

/// <summary>
/// Immutable stamp-stack snapshot synthesizing virtual Graphite pages on demand over a base terrain, safe for concurrent
/// worker threads and reading base pages through <see cref="GTerrain.ReadPage"/> so base pages are never pinned.
/// </summary>
internal sealed class StampStackSnapshot : ITerrainPageSource
{
    private const int StackStamps = 64;
    private const int StackRowWidth = 256;

    private readonly GTerrain _base;
    private readonly StampGrid _grid;
    private readonly float _spacing;
    private readonly float _unit;
    private readonly int _pagesX0;
    private readonly int _pagesZ0;
    private readonly HeightEval[] _heights;
    private readonly SplatEval[] _splats;
    private readonly HoleEval[] _holes;
    private readonly DetailEval[] _details;
    private readonly StampIndex _heightIndex;
    private readonly StampIndex _splatIndex;
    private readonly StampIndex _holeIndex;
    private readonly StampIndex _detailIndex;

    public StampStackSnapshot(GTerrain baseTerrain, StampSet stamps)
    {
        _base = baseTerrain;
        Header = baseTerrain.Header;
        _spacing = (float)Header.Spacing;
        _unit = (float)(Header.Range / 65535.0);
        (_pagesX0, _pagesZ0) = baseTerrain.PagesAt(0);
        _grid = new StampGrid(Float3.Zero, _spacing, new CellRect(0, 0, Header.QuadsX, Header.QuadsZ), Header.Layers, Header.Details);

        _heights = stamps.Heights.Count > 0 ? [.. stamps.Heights] : [];
        _splats = stamps.Splats.Count > 0 ? [.. stamps.Splats] : [];
        _holes = stamps.Holes.Count > 0 ? [.. stamps.Holes] : [];
        _details = stamps.Details.Count > 0 ? [.. stamps.Details] : [];

        _heightIndex = StampIndex.Build(_heights, _grid, _pagesX0, _pagesZ0);
        _splatIndex = StampIndex.Build(_splats, _grid, _pagesX0, _pagesZ0);
        _holeIndex = StampIndex.Build(_holes, _grid, _pagesX0, _pagesZ0);
        _detailIndex = StampIndex.Build(_details, _grid, _pagesX0, _pagesZ0);
    }

    public TerrainHeader Header { get; }

    public IReadOnlyList<TerrainTree> GetTrees() => _base.Trees;

    public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max)
    {
        min = 0;
        max = ushort.MaxValue;
        if (key.Level != 0 || (uint)key.X >= (uint)_pagesX0 || (uint)key.Z >= (uint)_pagesZ0 || (uint)quarter >= 4)
            return false;
        if (!_base.TryGetQuarterBounds(key, quarter, out double minM, out double maxM))
            return false;
        if (Header.Range <= 0.0)
        {
            min = max = 0;
            return true;
        }

        double origin = Header.Bottom + _base.Position.Y;
        double scale = 65535.0 / Header.Range;
        ushort baseMin = (ushort)Math.Clamp(Math.Round((minM - origin) * scale), 0.0, 65535.0);
        ushort baseMax = (ushort)Math.Clamp(Math.Round((maxM - origin) * scale), 0.0, 65535.0);
        if (_heights.Length == 0)
        {
            (min, max) = (baseMin, baseMax);
            return true;
        }

        const int Half = TerrainPage.Quads / 2;
        int qx = quarter & 1, qz = quarter >> 1;
        CellRect qRect = new(
            Math.Clamp(key.X * TerrainPage.Quads + qx * Half, 0, Header.QuadsX),
            Math.Clamp(key.Z * TerrainPage.Quads + qz * Half, 0, Header.QuadsZ),
            Math.Clamp(key.X * TerrainPage.Quads + (qx + 1) * Half, 0, Header.QuadsX),
            Math.Clamp(key.Z * TerrainPage.Quads + (qz + 1) * Half, 0, Header.QuadsZ));

        int[]? rented = _heights.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_heights.Length) : null;
        try
        {
            Span<int> active = rented != null ? rented.AsSpan(0, _heights.Length) : stackalloc int[_heights.Length];
            int activeCount = _heightIndex.Gather(qRect.I0, qRect.J0, qRect.I1, qRect.J1, active);
            if (activeCount == 0)
            {
                (min, max) = (baseMin, baseMax);
                return true;
            }

            float hMin = baseMin * _unit, hMax = baseMax * _unit;
            bool touched = false;
            for (int i = 0; i < activeCount; i++)
            {
                ref readonly HeightEval stamp = ref _heights[active[i]];
                if (stamp.Footprint.Bounds.Intersect(qRect).IsEmpty)
                    continue;
                if (!PropagateHeightBounds(in stamp, qRect, ref hMin, ref hMax, ref touched))
                    return true;
            }
            if (!touched)
            {
                (min, max) = (baseMin, baseMax);
                return true;
            }
            if (!float.IsFinite(hMin) || !float.IsFinite(hMax))
                return true;
            min = (ushort)Math.Clamp(MathF.Floor(hMin / _unit), 0f, 65535f);
            max = (ushort)Math.Clamp(MathF.Ceiling(hMax / _unit), 0f, 65535f);
            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    private bool PropagateHeightBounds(in HeightEval stamp, CellRect qRect, ref float hMin, ref float hMax, ref bool touched)
    {
        float wMax = stamp.Strength;
        if (wMax <= 0f)
            return true;

        float sMin, sMax, liftMin, liftMax, tMin, tMax;
        if (stamp.Mesh is { } mesh)
        {
            if (!float.IsFinite(mesh.SampleMinY) || !float.IsFinite(mesh.SampleMaxY) || !float.IsFinite(mesh.MinY))
                return false;
            sMin = sMax = 1f;
            liftMin = mesh.SampleMinY - mesh.MinY + stamp.Height;
            liftMax = mesh.SampleMaxY - mesh.MinY + stamp.Height;
            tMin = stamp.Elevation + mesh.SampleMinY + stamp.Height;
            tMax = stamp.Elevation + mesh.SampleMaxY + stamp.Height;
        }
        else if (stamp.Footprint.Path is { } path)
        {
            float reach = stamp.Footprint.ReachOf(path);
            Float2 margin = new(reach, reach);
            float pathMinY = float.PositiveInfinity, pathMaxY = float.NegativeInfinity;
            for (int r = 0; r < path.RunCount; r++)
            {
                path.GetRunBounds(r, out Float2 rMin, out Float2 rMax, out float rMinY, out float rMaxY);
                if (_grid.CellsOver(rMin - margin, rMax + margin).Intersect(qRect).IsEmpty)
                    continue;
                if (!float.IsFinite(rMinY) || !float.IsFinite(rMaxY))
                    return false;
                pathMinY = MathF.Min(pathMinY, rMinY);
                pathMaxY = MathF.Max(pathMaxY, rMaxY);
            }
            if (pathMinY > pathMaxY)
                return true;
            sMin = sMax = 1f;
            liftMin = liftMax = stamp.Height;
            tMin = stamp.Elevation + pathMinY + stamp.Height;
            tMax = stamp.Elevation + pathMaxY + stamp.Height;
        }
        else
        {
            if (stamp.Source == TerrainStampSource.Shape && stamp.Shape == TerrainStampShape.Crater)
                (sMin, sMax) = stamp.Invert ? (-stamp.RimHeight, 1f) : (-1f, stamp.RimHeight);
            else if (stamp.Source == TerrainStampSource.Shape && stamp.Shape == TerrainStampShape.Plateau)
                sMin = sMax = stamp.Invert ? 0f : 1f;
            else
                (sMin, sMax) = (0f, 1f);

            float l0 = sMin * stamp.Height, l1 = sMax * stamp.Height;
            (liftMin, liftMax) = (MathF.Min(l0, l1), MathF.Max(l0, l1));
            tMin = stamp.Elevation + liftMin;
            tMax = stamp.Elevation + liftMax;
        }

        touched = true;
        switch (stamp.BlendMode)
        {
            case TerrainStampBlendMode.Add:
                hMin += MathF.Min(0f, liftMin * wMax);
                hMax += MathF.Max(0f, liftMax * wMax);
                break;
            case TerrainStampBlendMode.Subtract:
                hMin -= MathF.Max(0f, liftMax * wMax);
                hMax -= MathF.Min(0f, liftMin * wMax);
                break;
            case TerrainStampBlendMode.Set:
                hMin = MathF.Min(hMin, hMin + (tMin - hMin) * wMax);
                hMax = MathF.Max(hMax, hMax + (tMax - hMax) * wMax);
                break;
            case TerrainStampBlendMode.Max:
                hMax += MathF.Max(tMax - hMax, 0f) * wMax;
                break;
            case TerrainStampBlendMode.Min:
                hMin += MathF.Min(tMin - hMin, 0f) * wMax;
                break;
            case TerrainStampBlendMode.Multiply:
                float mMin = MathF.Min(1f, 1f + (sMin - 1f) * wMax);
                float mMax = MathF.Max(1f, 1f + (sMax - 1f) * wMax);
                float p0 = hMin * mMin, p1 = hMin * mMax, p2 = hMax * mMin, p3 = hMax * mMax;
                hMin = MathF.Min(MathF.Min(p0, p1), MathF.Min(p2, p3));
                hMax = MathF.Max(MathF.Max(p0, p1), MathF.Max(p2, p3));
                break;
        }
        return true;
    }

    public void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination)
    {
        if (width <= 0 || depth <= 0)
            return;
        ReadBaseHeights(level, x0, z0, width, depth, destination);
        if (_heights.Length == 0)
            return;

        int quadsX = Header.QuadsX, quadsZ = Header.QuadsZ;
        int fx0 = Math.Clamp(x0 << level, 0, quadsX), fx1 = Math.Clamp((x0 + width - 1) << level, 0, quadsX);
        int fz0 = Math.Clamp(z0 << level, 0, quadsZ), fz1 = Math.Clamp((z0 + depth - 1) << level, 0, quadsZ);

        int[]? rentedActive = _heights.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_heights.Length) : null;
        int[]? rentedRowActive = null;
        float[]? rentedMetres = null;
        try
        {
            Span<int> active = rentedActive != null ? rentedActive.AsSpan(0, _heights.Length) : stackalloc int[_heights.Length];
            int activeCount = _heightIndex.Gather(fx0, fz0, fx1, fz1, active);
            if (activeCount == 0)
                return;

            rentedRowActive = activeCount > StackStamps ? ArrayPool<int>.Shared.Rent(activeCount) : null;
            Span<int> rowActive = rentedRowActive != null ? rentedRowActive.AsSpan(0, activeCount) : stackalloc int[activeCount];
            rentedMetres = width > StackRowWidth ? ArrayPool<float>.Shared.Rent(width) : null;
            Span<float> rowMetres = rentedMetres != null ? rentedMetres.AsSpan(0, width) : stackalloc float[width];

            int prevFz = -1;
            for (int z = 0; z < depth; z++)
            {
                int fz = Math.Clamp((z0 + z) << level, 0, quadsZ);
                if (z > 0 && fz == prevFz)
                {
                    destination.Slice((z - 1) * width, width).CopyTo(destination.Slice(z * width, width));
                    continue;
                }
                prevFz = fz;

                int rowCount = 0, colMin = width, colMax = -1;
                for (int i = 0; i < activeCount; i++)
                {
                    int s = active[i];
                    CellRect bounds = _heights[s].Footprint.Bounds;
                    if (fz < bounds.J0 || fz > bounds.J1)
                        continue;
                    SliceColumns(x0, width, level, quadsX, bounds.I0, bounds.I1, out int c0, out int c1);
                    if (c0 > c1)
                        continue;
                    rowActive[rowCount++] = s;
                    if (c0 < colMin) colMin = c0;
                    if (c1 > colMax) colMax = c1;
                }
                if (rowCount == 0)
                    continue;

                Span<ushort> row = destination.Slice(z * width, width);
                for (int c = colMin; c <= colMax; c++)
                    rowMetres[c] = row[c] * _unit;

                float localZ = fz * _spacing;
                for (int r = 0; r < rowCount; r++)
                {
                    ref readonly HeightEval stamp = ref _heights[rowActive[r]];
                    SliceColumns(x0, width, level, quadsX, stamp.Footprint.Bounds.I0, stamp.Footprint.Bounds.I1, out int c0, out int c1);
                    for (int c = c0; c <= c1; c++)
                    {
                        int fx = Math.Clamp((x0 + c) << level, 0, quadsX);
                        rowMetres[c] = stamp.Apply(rowMetres[c], fx * _spacing, localZ);
                    }
                }

                if (_unit > 0f)
                    for (int c = colMin; c <= colMax; c++)
                        row[c] = (ushort)Math.Clamp(MathF.Round(rowMetres[c] / _unit), 0f, 65535f);
                else
                    row.Slice(colMin, colMax - colMin + 1).Clear();
            }
        }
        finally
        {
            if (rentedActive != null) ArrayPool<int>.Shared.Return(rentedActive);
            if (rentedRowActive != null) ArrayPool<int>.Shared.Return(rentedRowActive);
            if (rentedMetres != null) ArrayPool<float>.Shared.Return(rentedMetres);
        }
    }

    public bool FillHoles(TerrainPageKey key, Span<byte> holes)
    {
        TerrainPage? basePage = _base.ReadPage(key);
        bool any = false;
        if (basePage?.Holes is { } baseHoles)
        {
            baseHoles.CopyTo(holes);
            any = true;
        }
        if (_holes.Length == 0)
            return any;

        int quadsX = Header.QuadsX, quadsZ = Header.QuadsZ;
        int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
        int x0 = ox - TerrainPage.Apron, z0 = oz - TerrainPage.Apron;
        int fx0 = Math.Clamp(x0 << key.Level, 0, quadsX), fx1 = Math.Clamp((x0 + TerrainPage.Size - 1) << key.Level, 0, quadsX);
        int fz0 = Math.Clamp(z0 << key.Level, 0, quadsZ), fz1 = Math.Clamp((z0 + TerrainPage.Size - 1) << key.Level, 0, quadsZ);

        int[]? rentedActive = _holes.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_holes.Length) : null;
        int[]? rentedRowActive = null;
        try
        {
            Span<int> active = rentedActive != null ? rentedActive.AsSpan(0, _holes.Length) : stackalloc int[_holes.Length];
            int activeCount = _holeIndex.Gather(fx0, fz0, fx1, fz1, active);
            if (activeCount == 0)
                return any;

            bool needsShape = false, needsSlope = false;
            for (int i = 0; i < activeCount; i++)
            {
                StampMaskEval mask = _holes[active[i]].Coverage.Mask;
                needsShape |= mask.UsesTerrainShape;
                needsSlope |= mask.Slope.On || mask.Curvature.On;
            }

            rentedRowActive = activeCount > StackStamps ? ArrayPool<int>.Shared.Rent(activeCount) : null;
            Span<int> rowActive = rentedRowActive != null ? rentedRowActive.AsSpan(0, activeCount) : stackalloc int[activeCount];

            using ShapeSampler shape = new(this, key, fx0, fz0, fx1, fz1, needsShape, needsSlope);
            float middle = _spacing * 0.5f;
            int prevFz = -1;
            for (int row = 0; row < TerrainPage.Size; row++)
            {
                int fz = Math.Clamp((z0 + row) << key.Level, 0, quadsZ);
                if (row > 0 && fz == prevFz)
                {
                    holes.Slice((row - 1) * TerrainPage.Size, TerrainPage.Size).CopyTo(holes.Slice(row * TerrainPage.Size, TerrainPage.Size));
                    continue;
                }
                prevFz = fz;

                int rowCount = 0;
                for (int i = 0; i < activeCount; i++)
                {
                    int s = active[i];
                    CellRect bounds = _holes[s].Footprint.Bounds;
                    if (fz >= bounds.J0 && fz <= bounds.J1)
                        rowActive[rowCount++] = s;
                }
                if (rowCount == 0)
                    continue;

                float localZ = fz * _spacing;
                for (int r = 0; r < rowCount; r++)
                {
                    ref readonly HoleEval stamp = ref _holes[rowActive[r]];
                    SliceColumns(x0, TerrainPage.Size, key.Level, quadsX, stamp.Footprint.Bounds.I0, stamp.Footprint.Bounds.I1, out int c0, out int c1);
                    bool stampShape = stamp.Coverage.Mask.UsesTerrainShape;
                    for (int c = c0; c <= c1; c++)
                    {
                        int fx = Math.Clamp((x0 + c) << key.Level, 0, quadsX);
                        GroundSample sample = stampShape ? shape.At(c, row, fx, fz) : new GroundSample(fx * _spacing, localZ, 0f, 0f, 0f);
                        if (stamp.Coverage.Evaluate(sample, middle) is > 0f and float strength && strength >= stamp.EdgeCutoff)
                        {
                            holes[row * TerrainPage.Size + c] = stamp.Cut ? (byte)1 : (byte)0;
                            any |= stamp.Cut;
                        }
                    }
                }
            }
            return any;
        }
        finally
        {
            if (rentedActive != null) ArrayPool<int>.Shared.Return(rentedActive);
            if (rentedRowActive != null) ArrayPool<int>.Shared.Return(rentedRowActive);
        }
    }

    public void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails)
    {
        hasSplat = false;
        hasDetails = false;
        TerrainPage? basePage = _base.ReadPage(key);
        if (!splat.IsEmpty && basePage?.Splat is { } baseSplat)
        {
            baseSplat.CopyTo(splat);
            hasSplat = true;
        }
        if (!details.IsEmpty && basePage?.Details is { } baseDetails)
        {
            baseDetails.CopyTo(details);
            hasDetails = true;
        }

        bool wantSplats = !splat.IsEmpty && _splats.Length > 0;
        bool wantDetails = !details.IsEmpty && _details.Length > 0;
        if (!wantSplats && !wantDetails)
            return;

        int quadsX = Header.QuadsX, quadsZ = Header.QuadsZ;
        int x0 = key.X * TerrainPage.Quads - TerrainPage.Apron, z0 = key.Z * TerrainPage.Quads - TerrainPage.Apron;
        int fx0 = Math.Clamp(x0 << key.Level, 0, quadsX), fx1 = Math.Clamp((x0 + TerrainPage.Size - 1) << key.Level, 0, quadsX);
        int fz0 = Math.Clamp(z0 << key.Level, 0, quadsZ), fz1 = Math.Clamp((z0 + TerrainPage.Size - 1) << key.Level, 0, quadsZ);

        int[]? rentedSplat = wantSplats && _splats.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_splats.Length) : null;
        int[]? rentedDetail = wantDetails && _details.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_details.Length) : null;
        int[]? rentedRow = null;
        try
        {
            Span<int> splatActive = wantSplats
                ? (rentedSplat != null ? rentedSplat.AsSpan(0, _splats.Length) : stackalloc int[_splats.Length])
                : Span<int>.Empty;
            int splatCount = wantSplats ? _splatIndex.Gather(fx0, fz0, fx1, fz1, splatActive) : 0;

            Span<int> detailActive = wantDetails
                ? (rentedDetail != null ? rentedDetail.AsSpan(0, _details.Length) : stackalloc int[_details.Length])
                : Span<int>.Empty;
            int detailCount = wantDetails ? _detailIndex.Gather(fx0, fz0, fx1, fz1, detailActive) : 0;
            if (splatCount == 0 && detailCount == 0)
                return;

            bool needsShape = false, needsSlope = false;
            for (int i = 0; i < splatCount; i++)
            {
                StampMaskEval mask = _splats[splatActive[i]].Coverage.Mask;
                needsShape |= mask.UsesTerrainShape;
                needsSlope |= mask.Slope.On || mask.Curvature.On;
            }
            for (int i = 0; i < detailCount; i++)
            {
                StampMaskEval mask = _details[detailActive[i]].Coverage.Mask;
                needsShape |= mask.UsesTerrainShape;
                needsSlope |= mask.Slope.On || mask.Curvature.On;
            }

            int maxRowCount = Math.Max(splatCount, detailCount);
            rentedRow = maxRowCount > StackStamps ? ArrayPool<int>.Shared.Rent(maxRowCount) : null;
            Span<int> rowActive = rentedRow != null ? rentedRow.AsSpan(0, maxRowCount) : stackalloc int[maxRowCount];

            ShapeSampler shape = new(this, key, fx0, fz0, fx1, fz1, needsShape, needsSlope);
            try
            {
                if (splatCount > 0)
                    ApplySplats(key, x0, z0, splatActive[..splatCount], rowActive, ref shape, splat, ref hasSplat);
                if (detailCount > 0)
                    ApplyDetails(key, x0, z0, detailActive[..detailCount], rowActive, ref shape, splat, details, ref hasDetails);
            }
            finally
            {
                shape.Dispose();
            }
        }
        finally
        {
            if (rentedSplat != null) ArrayPool<int>.Shared.Return(rentedSplat);
            if (rentedDetail != null) ArrayPool<int>.Shared.Return(rentedDetail);
            if (rentedRow != null) ArrayPool<int>.Shared.Return(rentedRow);
        }
    }

    private void ApplySplats(TerrainPageKey key, int x0, int z0, ReadOnlySpan<int> active, Span<int> rowActive, ref ShapeSampler shape, Span<byte> splat, ref bool hasSplat)
    {
        int quadsX = Header.QuadsX, quadsZ = Header.QuadsZ, layers = Header.Layers;
        Span<float> mixed = stackalloc float[layers];
        Span<byte> weights = stackalloc byte[layers];

        for (int row = 0; row < TerrainPage.Size; row++)
        {
            int fz = Math.Clamp((z0 + row) << key.Level, 0, quadsZ);
            int rowCount = 0, colMin = TerrainPage.Size, colMax = -1;
            bool rowNeedsShape = false;
            for (int i = 0; i < active.Length; i++)
            {
                int s = active[i];
                CellRect bounds = _splats[s].Footprint.Bounds;
                if (fz < bounds.J0 || fz > bounds.J1)
                    continue;
                SliceColumns(x0, TerrainPage.Size, key.Level, quadsX, bounds.I0, bounds.I1, out int c0, out int c1);
                if (c0 > c1)
                    continue;
                rowActive[rowCount++] = s;
                rowNeedsShape |= _splats[s].Coverage.Mask.UsesTerrainShape;
                if (c0 < colMin) colMin = c0;
                if (c1 > colMax) colMax = c1;
            }
            if (rowCount == 0)
                continue;

            float localZ = fz * _spacing;
            for (int c = colMin; c <= colMax; c++)
            {
                int fx = Math.Clamp((x0 + c) << key.Level, 0, quadsX);
                int sampleIndex = row * TerrainPage.Size + c;
                GroundSample sample = rowNeedsShape ? shape.At(c, row, fx, fz) : new GroundSample(fx * _spacing, localZ, 0f, 0f, 0f);
                bool painted = false;
                for (int r = 0; r < rowCount; r++)
                {
                    ref readonly SplatEval stamp = ref _splats[rowActive[r]];
                    if (fx < stamp.Footprint.Bounds.I0 || fx > stamp.Footprint.Bounds.I1)
                        continue;
                    float amount = stamp.Coverage.Evaluate(sample, 0f) * stamp.Strength;
                    if (amount <= 0f)
                        continue;
                    if (!painted)
                    {
                        for (int layer = 0; layer < layers; layer++)
                            mixed[layer] = splat[TerrainPage.SplatIndex(layer, sampleIndex)];
                        painted = true;
                    }
                    for (int layer = 0; layer < layers; layer++)
                        mixed[layer] = mixed[layer] * (1f - amount) + (layer == stamp.Layer ? 255f * amount : 0f);
                }
                if (!painted)
                    continue;

                TerrainStampStack.NormalizeWeights(mixed, weights);
                for (int layer = 0; layer < layers; layer++)
                    splat[TerrainPage.SplatIndex(layer, sampleIndex)] = weights[layer];
                hasSplat = true;
            }
        }
    }

    private void ApplyDetails(TerrainPageKey key, int x0, int z0, ReadOnlySpan<int> active, Span<int> rowActive, ref ShapeSampler shape, ReadOnlySpan<byte> splat, Span<byte> details, ref bool hasDetails)
    {
        int quadsX = Header.QuadsX, quadsZ = Header.QuadsZ, kinds = Header.Details;
        for (int row = 0; row < TerrainPage.Size; row++)
        {
            int fz = Math.Clamp((z0 + row) << key.Level, 0, quadsZ);
            int rowCount = 0;
            for (int i = 0; i < active.Length; i++)
            {
                int s = active[i];
                CellRect bounds = _details[s].Footprint.Bounds;
                if (fz >= bounds.J0 && fz <= bounds.J1)
                    rowActive[rowCount++] = s;
            }
            if (rowCount == 0)
                continue;

            float localZ = fz * _spacing;
            for (int r = 0; r < rowCount; r++)
            {
                ref readonly DetailEval stamp = ref _details[rowActive[r]];
                SliceColumns(x0, TerrainPage.Size, key.Level, quadsX, stamp.Footprint.Bounds.I0, stamp.Footprint.Bounds.I1, out int c0, out int c1);
                bool stampShape = stamp.Coverage.Mask.UsesTerrainShape;
                for (int c = c0; c <= c1; c++)
                {
                    int fx = Math.Clamp((x0 + c) << key.Level, 0, quadsX);
                    int sampleIndex = row * TerrainPage.Size + c;
                    byte requiredWeight = 255;
                    if (stamp.RequiredLayer >= 0)
                    {
                        requiredWeight = splat.IsEmpty
                            ? (stamp.RequiredLayer == 0 ? (byte)255 : (byte)0)
                            : splat[TerrainPage.SplatIndex(stamp.RequiredLayer, sampleIndex)];
                        if (requiredWeight == 0)
                            continue;
                    }
                    GroundSample sample = stampShape ? shape.At(c, row, fx, fz) : new GroundSample(fx * _spacing, localZ, 0f, 0f, 0f);
                    float amount = stamp.Coverage.Evaluate(sample, 0f) * stamp.Strength;
                    if (stamp.RequiredLayer >= 0)
                        amount *= requiredWeight / 255f;
                    if (amount <= 0f)
                        continue;

                    if (stamp.Mode == TerrainDetailStampMode.ClearAll)
                    {
                        for (int p = 0; p < kinds; p++)
                        {
                            int at = TerrainPage.DetailIndex(p, sampleIndex);
                            details[at] = (byte)MathF.Round(details[at] * (1f - amount));
                        }
                        continue;
                    }
                    int index = TerrainPage.DetailIndex(stamp.Prototype, sampleIndex);
                    float before = details[index], full = stamp.Density * 255f;
                    float after = stamp.Mode switch
                    {
                        TerrainDetailStampMode.Add => before + full * amount,
                        TerrainDetailStampMode.Subtract => before - full * amount,
                        _ => before + (full - before) * amount,
                    };
                    byte next = (byte)Math.Clamp(MathF.Round(after), 0f, 255f);
                    details[index] = next;
                    if (next != 0)
                        hasDetails = true;
                }
            }
        }
    }

    // Reads Base heights directly at the requested level via ReadPage, keeping Base's CPU page cache untouched.
    private void ReadBaseHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination)
    {
        const int Quads = TerrainPage.Quads;
        (int pagesX, int pagesZ) = _base.PagesAt(level);
        int lastX = pagesX * Quads, lastZ = pagesZ * Quads;
        int xEnd = x0 + width, zEnd = z0 + depth;
        for (int px = Math.Clamp(x0 / Quads, 0, pagesX - 1); px < pagesX && (px * Quads < xEnd || px == 0); px++)
        {
            int from = px == 0 ? x0 : Math.Max(px * Quads, x0);
            int to = px == pagesX - 1 ? xEnd : Math.Min((px + 1) * Quads, xEnd);
            int inside = Math.Clamp(from, 0, lastX + 1), end = Math.Clamp(to, 0, lastX + 1);
            ushort[]? pageHeights = null;
            int heldZ = -1;
            for (int j = z0; j < zEnd; j++)
            {
                int z = Math.Clamp(j, 0, lastZ), pz = Math.Min(z / Quads, pagesZ - 1);
                if (pageHeights == null || heldZ != pz)
                {
                    if (_base.ReadPage(new TerrainPageKey(level, px, pz)) is not { } page)
                        continue;
                    pageHeights = page.Heights;
                    heldZ = pz;
                }
                ReadOnlySpan<ushort> heights = pageHeights.AsSpan(TerrainPage.Index(0, z - pz * Quads), Quads + 1);
                Span<ushort> row = destination.Slice((j - z0) * width + (from - x0), to - from);
                if (inside > from)
                    row[..Math.Min(inside - from, row.Length)].Fill(heights[0]);
                if (end > inside)
                    heights[(inside - px * Quads)..(end - px * Quads)].CopyTo(row[(inside - from)..]);
                if (to > end)
                    row[Math.Max(end - from, 0)..].Fill(heights[Quads]);
            }
        }
    }

    private float EvaluateSingleFinestHeight(int fx, int fz, ref BasePageWindow baseWindow)
    {
        ushort sample = baseWindow.SampleHeight(_base, _pagesX0, _pagesZ0, fx, fz);
        if (_heights.Length == 0)
            return sample * _unit;

        int[]? rented = _heights.Length > StackStamps ? ArrayPool<int>.Shared.Rent(_heights.Length) : null;
        try
        {
            Span<int> active = rented != null ? rented.AsSpan(0, _heights.Length) : stackalloc int[_heights.Length];
            int count = _heightIndex.Gather(fx, fz, fx, fz, active);
            if (count == 0)
                return sample * _unit;

            float metres = sample * _unit, localX = fx * _spacing, localZ = fz * _spacing;
            for (int i = 0; i < count; i++)
            {
                ref readonly HeightEval stamp = ref _heights[active[i]];
                if (stamp.Footprint.Bounds.Contains(fx, fz))
                    metres = stamp.Apply(metres, localX, localZ);
            }
            ushort quantized = _unit > 0f ? (ushort)Math.Clamp(MathF.Round(metres / _unit), 0f, 65535f) : (ushort)0;
            return quantized * _unit;
        }
        finally
        {
            if (rented != null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    // Columns c in [0 .. width - 1] whose finest sample Clamp((x0 + c) << level, 0, quadsX) falls in [b0 .. b1].
    private static void SliceColumns(int x0, int width, int level, int quadsX, int b0, int b1, out int c0, out int c1)
    {
        int round = (1 << level) - 1;
        c0 = b0 == 0 ? 0 : Math.Max(0, ((b0 + round) >> level) - x0);
        c1 = b1 == quadsX ? width - 1 : Math.Min(width - 1, (b1 >> level) - x0);
    }

    // Fixed 4x4 direct-mapped cache of Base L0 pages for coarse-level slope/curvature evaluation without pinning Base._pages.
    [InlineArray(16)]
    private struct PageSlots
    {
        private TerrainPage? _element0;
    }

    [InlineArray(16)]
    private struct KeySlots
    {
        private int _element0;
    }

    private struct BasePageWindow
    {
        private PageSlots _pages;
        private KeySlots _px;
        private KeySlots _pz;

        public BasePageWindow()
        {
            for (int i = 0; i < 16; i++)
            {
                _px[i] = -1;
                _pz[i] = -1;
            }
        }

        public ushort SampleHeight(GTerrain baseTerrain, int pagesX, int pagesZ, int fx, int fz)
        {
            int px = Math.Min(fx / TerrainPage.Quads, pagesX - 1);
            int pz = Math.Min(fz / TerrainPage.Quads, pagesZ - 1);
            int slot = (px & 3) | ((pz & 3) << 2);
            if (_px[slot] != px || _pz[slot] != pz)
            {
                _pages[slot] = baseTerrain.ReadPage(new TerrainPageKey(0, px, pz));
                _px[slot] = px;
                _pz[slot] = pz;
            }
            return _pages[slot] is { } page ? page.Heights[TerrainPage.Index(fx - px * TerrainPage.Quads, fz - pz * TerrainPage.Quads)] : (ushort)0;
        }
    }

    // Composed height, slope and curvature at any page sample, using finest-grid central differences at L0 and L1+.
    private struct ShapeSampler : IDisposable
    {
        private readonly StampStackSnapshot _owner;
        private readonly ushort[]? _grid;
        private readonly int _h0x;
        private readonly int _h0z;
        private readonly int _hw;
        private readonly bool _hasGrid;
        private readonly bool _coarseHeightOnly;
        private readonly bool _coarseFinest;
        private BasePageWindow _baseWindow;

        public ShapeSampler(StampStackSnapshot owner, TerrainPageKey key, int fx0, int fz0, int fx1, int fz1, bool needsShape, bool needsSlope)
        {
            _owner = owner;
            _grid = null;
            _h0x = _h0z = _hw = 0;
            _hasGrid = _coarseHeightOnly = _coarseFinest = false;
            _baseWindow = default;
            if (!needsShape)
                return;

            if (key.Level == 0)
            {
                _h0x = Math.Max(fx0 - 1, 0);
                int h1x = Math.Min(fx1 + 1, owner.Header.QuadsX);
                _h0z = Math.Max(fz0 - 1, 0);
                int h1z = Math.Min(fz1 + 1, owner.Header.QuadsZ);
                _hw = h1x - _h0x + 1;
                int hd = h1z - _h0z + 1;
                _grid = ArrayPool<ushort>.Shared.Rent(_hw * hd);
                owner.FillHeights(0, _h0x, _h0z, _hw, hd, _grid.AsSpan(0, _hw * hd));
                _hasGrid = true;
            }
            else if (!needsSlope)
            {
                _grid = ArrayPool<ushort>.Shared.Rent(TerrainPage.Samples);
                owner.FillHeights(key.Level, key.X * TerrainPage.Quads - TerrainPage.Apron, key.Z * TerrainPage.Quads - TerrainPage.Apron,
                    TerrainPage.Size, TerrainPage.Size, _grid.AsSpan(0, TerrainPage.Samples));
                _coarseHeightOnly = true;
            }
            else
            {
                _baseWindow = new BasePageWindow();
                _coarseFinest = true;
            }
        }

        public GroundSample At(int col, int row, int fx, int fz)
        {
            float spacing = _owner._spacing;
            float x = fx * spacing, z = fz * spacing;
            if (_coarseHeightOnly && _grid != null)
                return new GroundSample(x, z, _grid[row * TerrainPage.Size + col] * _owner._unit, 0f, 0f);

            int quadsX = _owner.Header.QuadsX, quadsZ = _owner.Header.QuadsZ;
            if (_hasGrid && _grid != null)
            {
                float h = GridHeight(fx, fz);
                (float dx, float bendX) = TerrainStampStack.Along(GridHeight(Math.Max(fx - 1, 0), fz), h, GridHeight(Math.Min(fx + 1, quadsX), fz), fx > 0 && fx < quadsX, spacing);
                (float dz, float bendZ) = TerrainStampStack.Along(GridHeight(fx, Math.Max(fz - 1, 0)), h, GridHeight(fx, Math.Min(fz + 1, quadsZ)), fz > 0 && fz < quadsZ, spacing);
                return new GroundSample(x, z, h, MathF.Atan(MathF.Sqrt(dx * dx + dz * dz)) * (180f / MathF.PI), bendX + bendZ);
            }
            if (_coarseFinest)
            {
                float h = _owner.EvaluateSingleFinestHeight(fx, fz, ref _baseWindow);
                float left = fx > 0 ? _owner.EvaluateSingleFinestHeight(fx - 1, fz, ref _baseWindow) : h;
                float right = fx < quadsX ? _owner.EvaluateSingleFinestHeight(fx + 1, fz, ref _baseWindow) : h;
                float back = fz > 0 ? _owner.EvaluateSingleFinestHeight(fx, fz - 1, ref _baseWindow) : h;
                float front = fz < quadsZ ? _owner.EvaluateSingleFinestHeight(fx, fz + 1, ref _baseWindow) : h;
                (float dx, float bendX) = TerrainStampStack.Along(left, h, right, fx > 0 && fx < quadsX, spacing);
                (float dz, float bendZ) = TerrainStampStack.Along(back, h, front, fz > 0 && fz < quadsZ, spacing);
                return new GroundSample(x, z, h, MathF.Atan(MathF.Sqrt(dx * dx + dz * dz)) * (180f / MathF.PI), bendX + bendZ);
            }
            return new GroundSample(x, z, 0f, 0f, 0f);
        }

        private readonly float GridHeight(int fx, int fz) =>
            _grid != null ? _grid[(fz - _h0z) * _hw + (fx - _h0x)] * _owner._unit : 0f;

        public readonly void Dispose()
        {
            if (_grid != null)
                ArrayPool<ushort>.Shared.Return(_grid);
        }
    }
}
