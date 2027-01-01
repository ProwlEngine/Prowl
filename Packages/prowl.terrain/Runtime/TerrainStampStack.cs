// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Prowl.Graphite.Rendering;
using Prowl.Vector;

using GTerrain = Prowl.Graphite.Rendering.TerrainData;

namespace Prowl.Runtime.Terrain;

/// <summary>A box of heightmap samples, both ends included.</summary>
internal readonly record struct CellRect(int I0, int J0, int I1, int J1)
{
    public static readonly CellRect Empty = new(0, 0, -1, -1);

    public int Width => I1 - I0 + 1;
    public int Depth => J1 - J0 + 1;
    public bool IsEmpty => I0 > I1 || J0 > J1;

    public bool Contains(int i, int j) => i >= I0 && i <= I1 && j >= J0 && j <= J1;

    public CellRect Union(CellRect other) =>
        IsEmpty ? other : other.IsEmpty ? this : new(Math.Min(I0, other.I0), Math.Min(J0, other.J0), Math.Max(I1, other.I1), Math.Max(J1, other.J1));

    public CellRect Intersect(CellRect other)
    {
        CellRect shared = new(Math.Max(I0, other.I0), Math.Max(J0, other.J0), Math.Min(I1, other.I1), Math.Min(J1, other.J1));
        return shared.IsEmpty ? Empty : shared;
    }

    /// <summary>The box with every sample next to it, empty where it is.</summary>
    public CellRect Grow() => IsEmpty ? Empty : new(I0 - 1, J0 - 1, I1 + 1, J1 + 1);
}

/// <summary>
/// Boxes of heightmap samples, joined where they lie close together and kept apart where they do not, so the ground
/// between two far apart is left alone. Some may overlap.
/// </summary>
internal sealed class CellRegion
{
    // The samples past each side of a box that occlusion is worked out over with it, which makes neighbors cheaper as one
    private const int Margin = 32;

    private readonly List<CellRect> _boxes = [];

    public List<CellRect> Boxes => _boxes;
    public bool IsEmpty => _boxes.Count == 0;

    public void Clear() => _boxes.Clear();

    public void Add(CellRect box)
    {
        if (box.IsEmpty)
            return;
        for (int i = _boxes.Count - 1; i >= 0; i--)
        {
            CellRect joined = _boxes[i].Union(box);
            if (CostOf(joined) > CostOf(_boxes[i]) + CostOf(box))
                continue;
            // Larger now, so it may be close to those already passed over
            box = joined;
            _boxes.RemoveAt(i);
            i = _boxes.Count;
        }
        _boxes.Add(box);
    }

    public void Add(CellRegion other)
    {
        foreach (CellRect box in other._boxes)
            Add(box);
    }

    private static long CostOf(CellRect box) => (box.Width + 2L * Margin) * (box.Depth + 2L * Margin);
}

/// <summary>
/// A terrain's own heights with some height stamps over them, worked out wherever they are asked for. In metres from the
/// terrain's corner and above its base.
/// </summary>
internal readonly struct StampedHeights(GTerrain terrain, StampGrid grid, List<HeightEval> stamps)
{
    private readonly float _size = grid.Cells.I1 * grid.Spacing;
    private readonly float _range = (float)terrain.Header.Range;

    /// <summary>Whether a point is over the terrain.</summary>
    public bool Covers(float x, float z) => x >= 0f && z >= 0f && x <= _size && z <= _size;

    /// <summary>The height at a point as the ground is drawn there, between its samples. Held at the terrain's edge.</summary>
    public float At(float x, float z)
    {
        int quadsX = terrain.Header.QuadsX, quadsZ = terrain.Header.QuadsZ;
        float fx = Math.Clamp(x / grid.Spacing, 0f, quadsX), fz = Math.Clamp(z / grid.Spacing, 0f, quadsZ);
        int cx = Math.Min((int)fx, quadsX - 1), cz = Math.Min((int)fz, quadsZ - 1);
        return (float)TerrainTriangles.Height(Sample(cx, cz), Sample(cx + 1, cz), Sample(cx, cz + 1), Sample(cx + 1, cz + 1), fx - cx, fz - cz);
    }

    // The height at a sample
    private double Sample(int i, int j)
    {
        Span<ushort> height = stackalloc ushort[1];
        terrain.ReadHeightRegion(i, j, i, j, height);
        double unit = terrain.Header.Range / 65535.0;
        return Apply(CollectionsMarshal.AsSpan(stamps), height[0], i, j, grid.Spacing, (float)unit) * unit;
    }

    /// <summary>A height sample with stamps over it, rounded as the terrain keeps it. The spacing is the metres between samples, the unit those one step of height is worth.</summary>
    public static ushort Apply(ReadOnlySpan<HeightEval> stamps, ushort sample, int i, int j, float spacing, float unit)
    {
        float metres = sample * unit;
        foreach (ref readonly HeightEval stamp in stamps)
            if (stamp.Footprint.Bounds.Contains(i, j))
                metres = stamp.Apply(metres, i * spacing, j * spacing);
        return unit > 0f ? (ushort)Math.Clamp(MathF.Round(metres / unit), 0f, 65535f) : (ushort)0;
    }

    /// <summary>Where a ray first meets the heights from above.</summary>
    public bool Raycast(Ray ray, out Float3 hit)
    {
        hit = default;
        ray = new Ray(ray.Origin, Float3.Normalize(ray.Direction));
        // A metre taller each way, so a ray meets ground at the very bottom or top before it leaves
        if (!ray.Intersects(new AABB(new Float3(0f, -1f, 0f), new Float3(_size, _range + 1f, _size)), out float near, out float far) || far <= 0f)
            return false;
        float above = MathF.Max(near, 0f);
        if (IsBelow(ray.GetPoint(above)))
            return false;
        while (above < far)
        {
            // Far out a sample's width is lost to rounding, so a step is at least to the next number there is
            float below = MathF.Min(MathF.Max(above + grid.Spacing, MathF.BitIncrement(above)), far);
            if (below <= above)
                break;
            if (!IsBelow(ray.GetPoint(below)))
            {
                above = below;
                continue;
            }
            for (int i = 0; i < 16; i++)
            {
                float middle = (above + below) * 0.5f;
                if (IsBelow(ray.GetPoint(middle)))
                    below = middle;
                else
                    above = middle;
            }
            hit = ray.GetPoint(below);
            return true;
        }
        return false;
    }

    private bool IsBelow(Float3 point) => point.Y <= At(point.X, point.Z);
}

/// <summary>
/// The ground of one Graphite terrain with stamps over it, backed by a virtual <see cref="GTerrain"/> that synthesizes
/// pages on demand from an immutable <see cref="StampStackSnapshot"/> so the base never changes and untouched pages are
/// never materialized. Heights come first and what lies on them after, so stamps that go by the shape of the ground see
/// it as it ends up. Follows edits of the base as they are made. Main thread, though any thread may query
/// <see cref="Composed"/>.
/// </summary>
internal sealed class TerrainStampStack : IDisposable
{
    // How long the stamps rest before the full occlusion bake, which is too slow for every frame of a drag
    private static readonly TimeSpan s_settle = TimeSpan.FromMilliseconds(150);

    // The samples a pass takes before it is worth spreading over threads
    private const int ParallelSamples = 4096;

    private readonly TerrainData _data;
    private StampSet _applied = new();
    private StampSet _next = new();
    private readonly CellRegion _unbaked = new();
    // What one sync works out again, kept as it runs every frame
    private readonly CellRegion _raised = new();
    private readonly CellRegion _shaped = new();
    private readonly CellRegion _painted = new();
    private readonly CellRegion _cut = new();
    private readonly CellRegion _grown = new();
    private readonly List<TerrainDirtyRegion> _dirtyRegions = [];
    private long _lastChange;

    public TerrainStampStack(TerrainData data)
    {
        _data = data;
        Base = data.Terrain;
        Composed = GTerrain.Create(new StampStackSnapshot(Base, _applied));
        Composed.Position = Base.Position;
        Base.Edited += OnBaseEdited;
        Base.TreesChanged += OnBaseTreesChanged;
    }

    public GTerrain Base { get; }

    /// <summary>The base with the stamps over it.</summary>
    public GTerrain Composed { get; }

    private CellRect Cells => new(0, 0, Base.Header.QuadsX, Base.Header.QuadsZ);

    /// <summary>What stamps over some data are measured against, for a terrain whose corner is at the origin.</summary>
    public static StampGrid GridOf(TerrainData data, Float3 origin)
    {
        TerrainHeader header = data.Terrain.Header;
        // The package keeps its layers in fours, more than the terrain may have
        return new StampGrid(origin, (float)header.Spacing, new CellRect(0, 0, header.QuadsX, header.QuadsZ), Math.Clamp(data.LayerCount, 1, header.Layers), header.Details);
    }

    /// <summary>Whether the ground has stayed as it is long enough to be worth <see cref="FlushPendingBake"/>.</summary>
    public bool HasRested => Stopwatch.GetElapsedTime(_lastChange) >= s_settle;

    /// <summary>
    /// Puts the stamps over the base in the order given, true when that changed any ground. Ambient occlusion is left as
    /// an estimate there until <see cref="FlushPendingBake"/>.
    /// </summary>
    public bool Sync(List<TerrainStampBase> stamps, Float3 origin)
    {
        StampGrid grid = GridOf(_data, origin);
        _next.Clear();
        foreach (TerrainStampBase stamp in stamps)
            stamp.Snapshot(grid, _next);

        _raised.Clear();
        AddChanged(_applied.Heights, _next.Heights, grid, _raised);
        _shaped.Clear();
        // A slope and a curve also read the samples next to them
        foreach (CellRect box in _raised.Boxes)
            _shaped.Add(box.Grow().Intersect(grid.Cells));
        FindDirty(_applied.Splats, _next.Splats, grid, _painted);
        FindDirty(_applied.Holes, _next.Holes, grid, _cut);
        FindDirty(_applied.Details, _next.Details, grid, _grown);
        AddReached(_next.Details, _painted, static stamp => stamp.RequiredLayer >= 0, _grown);
        (_applied, _next) = (_next, _applied);
        if (_raised.IsEmpty && _painted.IsEmpty && _cut.IsEmpty && _grown.IsEmpty)
            return false;

        _dirtyRegions.Clear();
        foreach (CellRect box in _raised.Boxes)
        {
            _dirtyRegions.Add(new TerrainDirtyRegion(box.I0, box.J0, box.I1, box.J1, TerrainPageLayers.Ground));
            _unbaked.Add(box);
        }
        AppendDirty(_painted, TerrainPageLayers.Splat);
        AppendDirty(_cut, TerrainPageLayers.Holes);
        AppendDirty(_grown, TerrainPageLayers.Details);
        Composed.SetSource(new StampStackSnapshot(Base, _applied), CollectionsMarshal.AsSpan(_dirtyRegions), bakeOcclusion: false, treesChanged: false);
        _lastChange = Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>Bakes the full occlusion wherever <see cref="Sync"/> left it as an estimate.</summary>
    public void FlushPendingBake()
    {
        foreach (CellRect box in _unbaked.Boxes)
            Composed.BakeRegion(box.I0, box.J0, box.I1, box.J1);
        _unbaked.Clear();
    }

    /// <summary>
    /// Writes stamps into the base for good, those that go by the shape or paint of the ground seeing it with every stamp
    /// as of the last <see cref="Sync"/>. They need turning off after, or they apply twice.
    /// </summary>
    public void BakeToBase(StampSet stamps)
    {
        CellRect heights = BoundsOf(stamps.Heights), splats = BoundsOf(stamps.Splats), holes = BoundsOf(stamps.Holes), details = BoundsOf(stamps.Details);
        CellRect surface = splats.Union(holes).Union(details);

        ushort[]? rentedHeights = null;
        byte[]? rentedSplats = null, rentedHoles = null, rentedDetails = null;
        try
        {
            int heightCount = heights.IsEmpty ? 0 : heights.Width * heights.Depth;
            if (!heights.IsEmpty)
            {
                rentedHeights = ArrayPool<ushort>.Shared.Rent(heightCount);
                EvaluateHeights(heights, stamps.Heights, rentedHeights);
            }

            TerrainHeader header = Base.Header;
            int surfaceSamples = surface.IsEmpty ? 0 : surface.Width * surface.Depth;
            int layers = header.Layers, kinds = header.Details;
            if (!surface.IsEmpty)
                EvaluateBakeSurface(surface, stamps, !splats.IsEmpty, !holes.IsEmpty, !details.IsEmpty,
                    ref rentedSplats, ref rentedHoles, ref rentedDetails);

            // Both are worked out before either is written, as Base edits immediately invalidate Composed
            if (!heights.IsEmpty && rentedHeights != null)
                Base.ApplyHeightRegion(heights.I0, heights.J0, heights.I1, heights.J1, rentedHeights.AsSpan(0, heightCount), bakeOcclusion: true);
            if (!surface.IsEmpty)
                Base.ApplySurfaceRegion(surface.I0, surface.J0, surface.I1, surface.J1,
                    !splats.IsEmpty && rentedSplats != null ? rentedSplats.AsSpan(0, surfaceSamples * layers) : [],
                    !holes.IsEmpty && rentedHoles != null ? rentedHoles.AsSpan(0, surfaceSamples) : [],
                    !details.IsEmpty && rentedDetails != null ? rentedDetails.AsSpan(0, surfaceSamples * kinds) : []);
        }
        finally
        {
            if (rentedHeights != null) ArrayPool<ushort>.Shared.Return(rentedHeights);
            if (rentedSplats != null) ArrayPool<byte>.Shared.Return(rentedSplats);
            if (rentedHoles != null) ArrayPool<byte>.Shared.Return(rentedHoles);
            if (rentedDetails != null) ArrayPool<byte>.Shared.Return(rentedDetails);
        }
    }

    public void Dispose()
    {
        Base.Edited -= OnBaseEdited;
        Base.TreesChanged -= OnBaseTreesChanged;
        Composed.Dispose();
    }

    #region Dirty Regions

    // Adds the samples under every stamp added, removed, changed or moved in the order. Stamps before the first difference
    // and after the last apply as they did, so only those between can change the ground.
    private static void AddChanged<T>(List<T> applied, List<T> next, in StampGrid grid, CellRegion changed) where T : struct, IStampEval<T>
    {
        int first = 0, last = 0, shortest = Math.Min(applied.Count, next.Count);
        while (first < shortest && applied[first].Equals(next[first]))
            first++;
        while (last < shortest - first && applied[^(last + 1)].Equals(next[^(last + 1)]))
            last++;
        // As many as before, so those in place of an equal one leave the ground under them alone too
        bool paired = applied.Count == next.Count;
        for (int i = first; i < applied.Count - last; i++)
        {
            T was = applied[i];
            if (!paired)
            {
                was.Footprint.AddCells(grid, changed, null);
                continue;
            }
            T now = next[i];
            if (was.Equals(now))
                continue;
            StampFootprint before = was.Footprint, after = now.Footprint;
            // A path that only bends elsewhere leaves the stretches it keeps as they are
            bool bent = before.Path != null && after.Path != null && was.Over(before with { Path = after.Path, Bounds = after.Bounds }).Equals(now);
            before.AddCells(grid, changed, bent ? after.Path : null);
            after.AddCells(grid, changed, bent ? before.Path : null);
        }
        for (int i = first; i < next.Count - last && !paired; i++)
            next[i].Footprint.AddCells(grid, changed, null);
    }

    // The samples surface stamps have to apply to again: under those that changed, and where the ground those with a mask
    // for its shape go by did
    private void FindDirty<T>(List<T> applied, List<T> next, in StampGrid grid, CellRegion dirty) where T : struct, ISurfaceEval, IStampEval<T>
    {
        dirty.Clear();
        AddChanged(applied, next, grid, dirty);
        AddReached(next, _shaped, static stamp => stamp.Coverage.Mask.UsesTerrainShape, dirty);
    }

    private static void AddReached<T>(List<T> stamps, CellRegion cells, Func<T, bool> counts, CellRegion reached) where T : struct, IStampEval<T>
    {
        if (cells.IsEmpty)
            return;
        foreach (T stamp in stamps)
            if (counts(stamp))
                foreach (CellRect box in cells.Boxes)
                    reached.Add(stamp.Footprint.Bounds.Intersect(box));
    }

    private void AppendDirty(CellRegion region, TerrainPageLayers layers)
    {
        foreach (CellRect box in region.Boxes)
            _dirtyRegions.Add(new TerrainDirtyRegion(box.I0, box.J0, box.I1, box.J1, layers));
    }

    private static CellRect BoundsOf<T>(List<T> stamps) where T : struct, IStampEval<T>
    {
        CellRect bounds = CellRect.Empty;
        foreach (T stamp in stamps)
            bounds = bounds.Union(stamp.Footprint.Bounds);
        return bounds;
    }

    private void OnBaseEdited(TerrainEdited edited)
    {
        if (edited.Areas.Count == 0)
            return;
        TerrainPageLayers surface = edited.Layers & (TerrainPageLayers.All & ~TerrainPageLayers.Ground);
        if (!edited.Heights && surface == TerrainPageLayers.None)
            return;

        // By the base itself, as the data can have moved on to another package by now
        StampGrid grid = new(Float3.Zero, (float)Base.Header.Spacing, Cells, Layers: 0, Details: 0);
        CellRect cells = grid.CellsOver((Float2)(edited.Min - Base.Position.XZ), (Float2)(edited.Max - Base.Position.XZ));
        if (cells.IsEmpty)
            return;

        _dirtyRegions.Clear();
        TerrainPageLayers direct = (edited.Heights ? TerrainPageLayers.Ground : TerrainPageLayers.None) | surface;
        _dirtyRegions.Add(new TerrainDirtyRegion(cells.I0, cells.J0, cells.I1, cells.J1, direct));

        _painted.Clear();
        if ((surface & TerrainPageLayers.Splat) != 0)
            _painted.Add(cells);
        _grown.Clear();
        if (edited.Heights)
        {
            _shaped.Clear();
            _shaped.Add(cells.Grow().Intersect(Cells));
            AddReached(_applied.Splats, _shaped, static stamp => stamp.Coverage.Mask.UsesTerrainShape, _painted);
            _cut.Clear();
            AddReached(_applied.Holes, _shaped, static stamp => stamp.Coverage.Mask.UsesTerrainShape, _cut);
            AddReached(_applied.Details, _shaped, static stamp => stamp.Coverage.Mask.UsesTerrainShape, _grown);
            foreach (CellRect box in _painted.Boxes)
                if (box != cells || (surface & TerrainPageLayers.Splat) == 0)
                    _dirtyRegions.Add(new TerrainDirtyRegion(box.I0, box.J0, box.I1, box.J1, TerrainPageLayers.Splat));
            AppendDirty(_cut, TerrainPageLayers.Holes);
        }
        if (!_painted.IsEmpty)
            AddReached(_applied.Details, _painted, static stamp => stamp.RequiredLayer >= 0, _grown);
        AppendDirty(_grown, TerrainPageLayers.Details);
        Composed.InvalidateRegions(CollectionsMarshal.AsSpan(_dirtyRegions), bakeOcclusion: true);
    }

    private void OnBaseTreesChanged() => Composed.SetTrees(Base.Trees);

    #endregion

    #region Shared Surface Math & Baking

    // Ground sample from a point and its four finest neighbors. At the world's edge two of them are the same, so the
    // slope is taken over the one step there is and the bend is unknown.
    internal static GroundSample MakeGroundSample(int i, int j, float height, float left, float right, float back, float front, int quadsX, int quadsZ, float spacing)
    {
        (float dx, float bendX) = Along(left, height, right, i > 0 && i < quadsX, spacing);
        (float dz, float bendZ) = Along(back, height, front, j > 0 && j < quadsZ, spacing);
        return new GroundSample(i * spacing, j * spacing, height, MathF.Atan(MathF.Sqrt(dx * dx + dz * dz)) * (180f / MathF.PI), bendX + bendZ);
    }

    private static (float Slope, float Bend) Along(float before, float middle, float after, bool inside, float spacing) => inside
        ? ((after - before) / (2f * spacing), (2f * middle - before - after) / (spacing * spacing))
        : ((after - before) / spacing, 0f);

    internal static void MixSplat(Span<float> mixed, int targetLayer, float amount)
    {
        for (int layer = 0; layer < mixed.Length; layer++)
            mixed[layer] = mixed[layer] * (1f - amount) + (layer == targetLayer ? 255f * amount : 0f);
    }

    internal static bool HitsHole(in HoleEval stamp, in GroundSample sample, float middle) =>
        stamp.Coverage.Evaluate(sample, middle) is > 0f and float strength && strength >= stamp.EdgeCutoff;

    internal static byte BlendDetail(byte current, in DetailEval stamp, float amount)
    {
        float before = current, full = stamp.Density * 255f;
        float after = stamp.Mode switch
        {
            TerrainDetailStampMode.Add => before + full * amount,
            TerrainDetailStampMode.Subtract => before - full * amount,
            _ => before + (full - before) * amount,
        };
        return (byte)Math.Clamp(MathF.Round(after), 0f, 255f);
    }

    // Rounds mixed layer weights to bytes adding up to 255, the strongest taking up what rounding leaves.
    internal static void NormalizeWeights(ReadOnlySpan<float> mixed, Span<byte> weights)
    {
        int left = 255, strongest = 0;
        for (int layer = 0; layer < mixed.Length; layer++)
        {
            weights[layer] = (byte)Math.Clamp(MathF.Round(mixed[layer]), 0f, 255f);
            left -= weights[layer];
            if (mixed[layer] > mixed[strongest])
                strongest = layer;
        }
        if (left == 0)
            return;
        int adjusted = weights[strongest] + left;
        if (adjusted >= 1)
        {
            weights[strongest] = (byte)adjusted;
            return;
        }
        int floor = weights.Length < 256 ? 1 : 0;
        while (left < 0)
            for (int layer = 0; layer < weights.Length && left < 0; layer++)
                if (weights[layer] > floor) { weights[layer]--; left++; }
    }

    private static void ForEachRow(CellRect cells, Action<int> row)
    {
        if (cells.Width * cells.Depth >= ParallelSamples)
            Parallel.For(0, cells.Depth, row);
        else
            for (int i = 0; i < cells.Depth; i++)
                row(i);
    }

    private void EvaluateHeights(CellRect cells, List<HeightEval> stamps, ushort[] destination)
    {
        int width = cells.Width;
        Base.ReadHeightRegion(cells.I0, cells.J0, cells.I1, cells.J1, destination.AsSpan(0, width * cells.Depth));

        List<HeightEval> over = FindOver(stamps, cells);
        if (over.Count == 0)
            return;
        float spacing = (float)Base.Header.Spacing, unit = (float)(Base.Header.Range / 65535.0);
        ForEachRow(cells, row =>
        {
            ReadOnlySpan<HeightEval> raising = CollectionsMarshal.AsSpan(over);
            int i = cells.I0, j = cells.J0 + row;
            foreach (ref ushort sample in destination.AsSpan(row * width, width))
                sample = StampedHeights.Apply(raising, sample, i++, j, spacing, unit);
        });
    }

    private void EvaluateBakeSurface(
        CellRect cells,
        StampSet stamps,
        bool splats,
        bool holes,
        bool details,
        ref byte[]? weights,
        ref byte[]? cut,
        ref byte[]? densities)
    {
        TerrainHeader header = Base.Header;
        int width = cells.Width, samples = width * cells.Depth, layers = header.Layers, kinds = header.Details;
        List<SplatEval> overSplats = splats ? FindOver(stamps.Splats, cells) : [];
        List<HoleEval> overHoles = holes ? FindOver(stamps.Holes, cells) : [];
        List<DetailEval> overDetails = details ? FindOver(stamps.Details, cells) : [];

        bool needsLayer = overDetails.Exists(static stamp => stamp.RequiredLayer >= 0);
        if (splats || needsLayer)
        {
            weights = ArrayPool<byte>.Shared.Rent(samples * layers);
            (splats ? Base : Composed).ReadSplatRegion(cells.I0, cells.J0, cells.I1, cells.J1, weights.AsSpan(0, samples * layers));
        }
        byte[]? composedWeights = splats && needsLayer ? ArrayPool<byte>.Shared.Rent(samples * layers) : null;
        byte[]? growWeights = composedWeights ?? weights;
        if (holes)
        {
            cut = ArrayPool<byte>.Shared.Rent(samples);
            Base.ReadHoleRegion(cells.I0, cells.J0, cells.I1, cells.J1, cut.AsSpan(0, samples));
        }
        if (details)
        {
            densities = ArrayPool<byte>.Shared.Rent(samples * kinds);
            Base.ReadDetailRegion(cells.I0, cells.J0, cells.I1, cells.J1, densities.AsSpan(0, samples * kinds));
        }

        bool shaped = ReadsShape(overSplats) || ReadsShape(overHoles) || ReadsShape(overDetails);
        CellRect read = cells.Grow().Intersect(Cells);
        ushort[]? groundHeights = shaped ? ArrayPool<ushort>.Shared.Rent(read.Width * read.Depth) : null;
        try
        {
            if (composedWeights != null)
                Composed.ReadSplatRegion(cells.I0, cells.J0, cells.I1, cells.J1, composedWeights.AsSpan(0, samples * layers));
            if (groundHeights != null)
                Composed.ReadHeightRegion(read.I0, read.J0, read.I1, read.J1, groundHeights.AsSpan(0, read.Width * read.Depth));

            float spacing = (float)header.Spacing, unit = (float)(header.Range / 65535.0), middle = spacing * 0.5f;
            CellRect worldCells = Cells;
            byte[]? splatBuffer = weights, growBuffer = growWeights, holeBuffer = cut, detailBuffer = densities;
            ForEachRow(cells, row =>
            {
                ReadOnlySpan<SplatEval> painting = CollectionsMarshal.AsSpan(overSplats);
                ReadOnlySpan<HoleEval> cutting = CollectionsMarshal.AsSpan(overHoles);
                ReadOnlySpan<DetailEval> growing = CollectionsMarshal.AsSpan(overDetails);
                Span<float> mixed = stackalloc float[layers];
                int j = cells.J0 + row;
                for (int column = 0; column < width; column++)
                {
                    int i = cells.I0 + column, at = row * width + column;
                    GroundSample sample = SampleGround(groundHeights, read, worldCells, spacing, unit, i, j);
                    if (painting.Length > 0 && splatBuffer != null)
                        Paint(painting, i, j, sample, splatBuffer.AsSpan(at * layers, layers), mixed);
                    if (holeBuffer != null)
                        foreach (ref readonly HoleEval stamp in cutting)
                            if (stamp.Footprint.Bounds.Contains(i, j) && HitsHole(in stamp, in sample, middle))
                                holeBuffer[at] = stamp.Cut ? (byte)1 : (byte)0;
                    if (growing.Length > 0 && detailBuffer != null)
                        Grow(growing, i, j, sample, growBuffer != null ? growBuffer.AsSpan(at * layers, layers) : [], detailBuffer.AsSpan(at * kinds, kinds));
                }
            });
        }
        finally
        {
            if (composedWeights != null) ArrayPool<byte>.Shared.Return(composedWeights);
            if (groundHeights != null) ArrayPool<ushort>.Shared.Return(groundHeights);
        }

        static bool ReadsShape<T>(List<T> over) where T : struct, ISurfaceEval => over.Exists(static stamp => stamp.Coverage.Mask.UsesTerrainShape);
    }

    private static List<T> FindOver<T>(List<T> stamps, CellRect cells) where T : struct, IStampEval<T>
    {
        List<T> over = [];
        foreach (T stamp in stamps)
            if (!stamp.Footprint.Bounds.Intersect(cells).IsEmpty)
                over.Add(stamp);
        return over;
    }

    private static GroundSample SampleGround(ushort[]? heights, CellRect read, CellRect worldCells, float spacing, float unit, int i, int j)
    {
        if (heights == null)
            return new GroundSample(i * spacing, j * spacing, 0f, 0f, 0f);
        return MakeGroundSample(i, j, HeightAt(i, j),
            HeightAt(Math.Max(i - 1, 0), j), HeightAt(Math.Min(i + 1, worldCells.I1), j),
            HeightAt(i, Math.Max(j - 1, 0)), HeightAt(i, Math.Min(j + 1, worldCells.J1)),
            worldCells.I1, worldCells.J1, spacing);

        float HeightAt(int si, int sj) => heights[(sj - read.J0) * read.Width + si - read.I0] * unit;
    }

    private static void Paint(ReadOnlySpan<SplatEval> stamps, int i, int j, in GroundSample sample, Span<byte> weights, Span<float> mixed)
    {
        bool painted = false;
        foreach (ref readonly SplatEval stamp in stamps)
        {
            float amount = stamp.Footprint.Bounds.Contains(i, j) ? stamp.Coverage.Evaluate(sample, 0f) * stamp.Strength : 0f;
            if (amount <= 0f)
                continue;
            if (!painted)
            {
                for (int layer = 0; layer < mixed.Length; layer++)
                    mixed[layer] = weights[layer];
                painted = true;
            }
            MixSplat(mixed, stamp.Layer, amount);
        }
        if (painted)
            NormalizeWeights(mixed, weights);
    }

    private static void Grow(ReadOnlySpan<DetailEval> stamps, int i, int j, in GroundSample sample, ReadOnlySpan<byte> weights, Span<byte> densities)
    {
        foreach (ref readonly DetailEval stamp in stamps)
        {
            if (!stamp.Footprint.Bounds.Contains(i, j) || stamp.RequiredLayer >= 0 && weights[stamp.RequiredLayer] == 0)
                continue;
            float amount = stamp.Coverage.Evaluate(sample, 0f) * stamp.Strength;
            if (stamp.RequiredLayer >= 0)
                amount *= weights[stamp.RequiredLayer] / 255f;
            if (amount <= 0f)
                continue;
            if (stamp.Mode == TerrainDetailStampMode.ClearAll)
            {
                foreach (ref byte density in densities)
                    density = (byte)MathF.Round(density * (1f - amount));
                continue;
            }
            densities[stamp.Prototype] = BlendDetail(densities[stamp.Prototype], in stamp, amount);
        }
    }

    #endregion
}
