// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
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

    /// <summary>Whether any of the samples are in a box.</summary>
    public bool Reaches(CellRect cells)
    {
        foreach (CellRect box in _boxes)
            if (!box.Intersect(cells).IsEmpty)
                return true;
        return false;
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
        (TerrainPage page, int index) = TerrainData.Sample(terrain, i, j);
        double unit = terrain.Header.Range / 65535.0;
        return Apply(CollectionsMarshal.AsSpan(stamps), page.Heights[index], i, j, grid.Spacing, (float)unit) * unit;
    }

    /// <summary>A height sample with stamps over it, rounded as the terrain keeps it. The spacing is the metres between samples, the unit those one step of height is worth.</summary>
    public static ushort Apply(ReadOnlySpan<HeightEval> stamps, ushort sample, int i, int j, float spacing, float unit)
    {
        float metres = sample * unit;
        foreach (ref readonly HeightEval stamp in stamps)
            if (stamp.Footprint.Bounds.Contains(i, j))
                metres = stamp.Apply(metres, i * spacing, j * spacing);
        return (ushort)Math.Clamp(MathF.Round(metres / unit), 0f, 65535f);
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
/// The ground of one Graphite terrain with stamps over it, kept in a terrain derived from it so the base never changes.
/// Heights come first and what lies on them after, so stamps that go by the shape of the ground see it as it ends up.
/// Follows edits of the base as they are made. Main thread, though any thread may query <see cref="Composed"/>.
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
    private ushort[] _heights = [];
    private ushort[] _ground = [];
    private byte[] _splats = [];
    private byte[] _composedSplats = [];
    private byte[] _holes = [];
    private byte[] _details = [];
    private readonly CellRegion _baseHeights = new();
    private readonly CellRegion _baseSurface = new();
    private readonly CellRegion _unbaked = new();
    // What one sync works out again, kept as it runs every frame
    private readonly CellRegion _raised = new();
    private readonly CellRegion _shaped = new();
    private readonly CellRegion _painted = new();
    private readonly CellRegion _cut = new();
    private readonly CellRegion _grown = new();
    private readonly CellRegion _surface = new();
    // The stamps over the box being worked out, filled before its rows are and only read by those
    private readonly List<HeightEval> _overHeights = [];
    private readonly List<SplatEval> _overSplats = [];
    private readonly List<HoleEval> _overHoles = [];
    private readonly List<DetailEval> _overDetails = [];
    private bool _heightsWritten;
    private long _lastChange;

    public TerrainStampStack(TerrainData data)
    {
        _data = data;
        Base = data.Terrain;
        Composed = GTerrain.CreateDerived(Base);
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
        _raised.Add(_baseHeights);
        AddChanged(_applied.Heights, _next.Heights, grid, _raised);
        _shaped.Clear();
        // A slope and a curve also read the samples next to them
        foreach (CellRect box in _raised.Boxes)
            _shaped.Add(box.Grow().Intersect(grid.Cells));
        FindDirty(_applied.Splats, _next.Splats, grid, _painted);
        FindDirty(_applied.Holes, _next.Holes, grid, _cut);
        FindDirty(_applied.Details, _next.Details, grid, _grown);
        AddReached(_next.Details, _painted, static stamp => stamp.RequiredLayer >= 0, _grown);
        _surface.Clear();
        _surface.Add(_painted);
        _surface.Add(_cut);
        _surface.Add(_grown);
        (_applied, _next) = (_next, _applied);
        _baseHeights.Clear();
        _baseSurface.Clear();
        if (_raised.IsEmpty && _surface.IsEmpty)
            return false;

        // Until a height stamp has applied, the ground follows the base's heights by itself
        _heightsWritten |= _applied.Heights.Count > 0;
        if (_heightsWritten)
            foreach (CellRect box in _raised.Boxes)
            {
                Composed.ApplyHeightRegion(box.I0, box.J0, box.I1, box.J1, EvaluateHeights(box, _applied.Heights), bakeOcclusion: false);
                _unbaked.Add(box);
            }
        // Only once every height is in place, as masks read past the box they are worked out for
        foreach (CellRect box in _surface.Boxes)
            EvaluateSurface(box, _applied, _painted.Reaches(box), _cut.Reaches(box), _grown.Reaches(box), baking: false).ApplyTo(Composed);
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

        // Both are worked out before either is written, as the stamped ground follows the base at once
        ushort[] raised = heights.IsEmpty ? [] : EvaluateHeights(heights, stamps.Heights);
        SurfaceRegion painted = surface.IsEmpty ? default : EvaluateSurface(surface, stamps, !splats.IsEmpty, !holes.IsEmpty, !details.IsEmpty, baking: true);
        if (!heights.IsEmpty)
            Base.ApplyHeightRegion(heights.I0, heights.J0, heights.I1, heights.J1, raised, bakeOcclusion: true);
        if (!surface.IsEmpty)
            painted.ApplyTo(Base);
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

    // The samples surface stamps have to apply to again: under those that changed, where the base's own surface did, and
    // where the ground those with a mask for its shape go by did
    private void FindDirty<T>(List<T> applied, List<T> next, in StampGrid grid, CellRegion dirty) where T : struct, ISurfaceEval, IStampEval<T>
    {
        dirty.Clear();
        AddChanged(applied, next, grid, dirty);
        AddReached(next, _baseSurface, static _ => true, dirty);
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

    private static CellRect BoundsOf<T>(List<T> stamps) where T : struct, IStampEval<T>
    {
        CellRect bounds = CellRect.Empty;
        foreach (T stamp in stamps)
            bounds = bounds.Union(stamp.Footprint.Bounds);
        return bounds;
    }

    private void OnBaseEdited(TerrainEdited edited)
    {
        Composed.NotifySourceEdited(edited);
        // By the base itself, as the data can have moved on to another package by now
        StampGrid grid = new(Float3.Zero, (float)Base.Header.Spacing, Cells, Layers: 0, Details: 0);
        CellRect cells = grid.CellsOver((Float2)(edited.Min - Base.Position.XZ), (Float2)(edited.Max - Base.Position.XZ));
        if ((edited.Layers & ~TerrainPageLayers.Ground) != 0)
            _baseSurface.Add(cells);
        if (edited.Heights)
            _baseHeights.Add(cells);
    }

    private void OnBaseTreesChanged() => Composed.SetTrees(Base.Trees);

    #endregion

    #region Evaluation

    private static void ForEachRow(CellRect cells, Action<int> row)
    {
        if (cells.Width * cells.Depth >= ParallelSamples)
            Parallel.For(0, cells.Depth, row);
        else
            for (int i = 0; i < cells.Depth; i++)
                row(i);
    }

    // Fills a list with the stamps over a box, none where they are not wanted
    private static void FindOver<T>(List<T> stamps, CellRect cells, bool wanted, List<T> over) where T : struct, IStampEval<T>
    {
        over.Clear();
        if (!wanted)
            return;
        foreach (T stamp in stamps)
            if (!stamp.Footprint.Bounds.Intersect(cells).IsEmpty)
                over.Add(stamp);
    }

    // The buffer, made larger where it is too small. Each keeps what was last read into it until it is next filled.
    private static T[] Sized<T>(ref T[] buffer, int length)
    {
        if (buffer.Length < length)
            buffer = new T[length];
        return buffer;
    }

    // The base's heights in a box with the stamps over them
    private ushort[] EvaluateHeights(CellRect cells, List<HeightEval> stamps)
    {
        int width = cells.Width;
        ushort[] heights = Sized(ref _heights, width * cells.Depth);
        Base.ReadHeightRegion(cells.I0, cells.J0, cells.I1, cells.J1, heights);

        List<HeightEval> over = _overHeights;
        FindOver(stamps, cells, wanted: true, over);
        float spacing = (float)Base.Header.Spacing, unit = (float)(Base.Header.Range / 65535.0);
        ForEachRow(cells, row =>
        {
            ReadOnlySpan<HeightEval> raising = CollectionsMarshal.AsSpan(over);
            int i = cells.I0, j = cells.J0 + row;
            foreach (ref ushort sample in heights.AsSpan(row * width, width))
                sample = StampedHeights.Apply(raising, sample, i++, j, spacing, unit);
        });
        return heights;
    }

    // What lies on the ground in a box, null for what is to stay as it is
    private readonly record struct SurfaceRegion(CellRect Cells, byte[]? Splats, byte[]? Holes, byte[]? Details)
    {
        public void ApplyTo(GTerrain terrain)
        {
            int samples = Cells.Width * Cells.Depth, layers = terrain.Header.Layers, kinds = terrain.Header.Details;
            terrain.ApplySurfaceRegion(Cells.I0, Cells.J0, Cells.I1, Cells.J1,
                Splats != null ? Splats.AsSpan(0, samples * layers) : [],
                Holes != null ? Holes.AsSpan(0, samples) : [],
                Details != null ? Details.AsSpan(0, samples * kinds) : []);
        }
    }

    // The base's surface in a box with the stamps over it, in the channels asked for. Masks see the stamped ground as it
    // stands. Details that keep to a layer see its paint with every stamp over it, wherever they are in the order: as just
    // worked out here, or when baking, which can leave some stamps out, as Composed already has it.
    private SurfaceRegion EvaluateSurface(CellRect cells, StampSet stamps, bool splats, bool holes, bool details, bool baking)
    {
        TerrainHeader header = Base.Header;
        int width = cells.Width, samples = width * cells.Depth, layers = header.Layers, kinds = header.Details;
        (List<SplatEval> overSplats, List<HoleEval> overHoles, List<DetailEval> overDetails) = (_overSplats, _overHoles, _overDetails);
        FindOver(stamps.Splats, cells, splats, overSplats);
        FindOver(stamps.Holes, cells, holes, overHoles);
        FindOver(stamps.Details, cells, details, overDetails);

        byte[] weights = [], cut = [], densities = [];
        bool needsLayer = overDetails.Exists(static stamp => stamp.RequiredLayer >= 0);
        if (splats || needsLayer)
        {
            weights = Sized(ref _splats, samples * layers);
            (splats ? Base : Composed).ReadSplatRegion(cells.I0, cells.J0, cells.I1, cells.J1, weights);
        }
        byte[] growWeights = weights;
        if (baking && splats && needsLayer)
        {
            growWeights = Sized(ref _composedSplats, samples * layers);
            Composed.ReadSplatRegion(cells.I0, cells.J0, cells.I1, cells.J1, growWeights);
        }
        if (holes)
        {
            cut = Sized(ref _holes, samples);
            Base.ReadHoleRegion(cells.I0, cells.J0, cells.I1, cells.J1, cut);
        }
        if (details)
        {
            densities = Sized(ref _details, samples * kinds);
            Base.ReadDetailRegion(cells.I0, cells.J0, cells.I1, cells.J1, densities);
        }

        GroundReader ground = new(this, cells, ReadsShape(overSplats) || ReadsShape(overHoles) || ReadsShape(overDetails));
        // A hole takes the whole quad beside its sample, so its middle decides
        float middle = (float)header.Spacing * 0.5f;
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
                GroundSample sample = ground.At(i, j);
                if (painting.Length > 0)
                    Paint(painting, i, j, sample, weights.AsSpan(at * layers, layers), mixed);
                foreach (ref readonly HoleEval stamp in cutting)
                    if (stamp.Footprint.Bounds.Contains(i, j) && stamp.Coverage.Evaluate(sample, middle) is > 0f and float strength && strength >= stamp.EdgeCutoff)
                        cut[at] = stamp.Cut ? (byte)1 : (byte)0;
                if (growing.Length > 0)
                    Grow(growing, i, j, sample, growWeights.Length > 0 ? growWeights.AsSpan(at * layers, layers) : [], densities.AsSpan(at * kinds, kinds));
            }
        });
        return new SurfaceRegion(cells, splats ? weights : null, holes ? cut : null, details ? densities : null);

        static bool ReadsShape<T>(List<T> over) where T : struct, ISurfaceEval => over.Exists(static stamp => stamp.Coverage.Mask.UsesTerrainShape);
    }

    // Mixes each stamp's layer into a sample's weights, the others giving way in proportion as they do to a brush. They
    // stay whole numbers only at the end, the strongest taking up what rounding leaves, so they always add up to 255.
    private static void Paint(ReadOnlySpan<SplatEval> stamps, int i, int j, in GroundSample sample, Span<byte> weights, Span<float> mixed)
    {
        bool painted = false;
        foreach (ref readonly SplatEval stamp in stamps)
        {
            float amount = stamp.Footprint.Bounds.Contains(i, j) ? stamp.Coverage.Evaluate(sample, 0f) * stamp.Strength : 0f;
            if (amount <= 0f)
                continue;
            if (!painted)
                for (int layer = 0; layer < mixed.Length; layer++)
                    mixed[layer] = weights[layer];
            painted = true;
            for (int layer = 0; layer < mixed.Length; layer++)
                mixed[layer] = mixed[layer] * (1f - amount) + (layer == stamp.Layer ? 255f * amount : 0f);
        }
        if (!painted)
            return;

        int left = 255, strongest = 0;
        for (int layer = 0; layer < mixed.Length; layer++)
        {
            weights[layer] = (byte)Math.Clamp(MathF.Round(mixed[layer]), 0f, 255f);
            left -= weights[layer];
            if (mixed[layer] > mixed[strongest])
                strongest = layer;
        }
        int adjusted = weights[strongest] + left;
        if (left == 0)
            return;
        if (left > 0 ? adjusted <= 255 : adjusted >= 1)
        {
            weights[strongest] = (byte)adjusted;
            return;
        }
        // Spread any remaining residual across other layers so rounding keeps the sum at 255 without zeroing a painted layer
        int step = left > 0 ? 1 : -1;
        for (int floor = left > 0 ? 0 : 1; left != 0 && floor >= 0; floor--)
        {
            bool moved = true;
            while (left != 0 && moved)
            {
                moved = false;
                for (int layer = 0; layer < weights.Length && left != 0; layer++)
                {
                    if (left > 0 ? weights[layer] >= 255 : weights[layer] <= floor)
                        continue;
                    weights[layer] = (byte)(weights[layer] + step);
                    left -= step;
                    moved = true;
                }
            }
            if (left > 0)
                break;
        }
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
            float before = densities[stamp.Prototype], full = stamp.Density * 255f;
            float after = stamp.Mode switch
            {
                TerrainDetailStampMode.Add => before + full * amount,
                TerrainDetailStampMode.Subtract => before - full * amount,
                _ => before + (full - before) * amount,
            };
            densities[stamp.Prototype] = (byte)Math.Clamp(MathF.Round(after), 0f, 255f);
        }
    }

    // The stamped ground's height, slope and curvature at the samples of a box, left at 0 where no stamp asks for them
    private readonly struct GroundReader
    {
        private readonly ushort[] _heights;
        private readonly CellRect _read, _cells;
        private readonly float _spacing, _unit;
        private readonly bool _shaped;

        public GroundReader(TerrainStampStack stack, CellRect cells, bool shaped)
        {
            TerrainHeader header = stack.Base.Header;
            _cells = stack.Cells;
            _read = cells.Grow().Intersect(_cells);
            _spacing = (float)header.Spacing;
            _unit = (float)(header.Range / 65535.0);
            _shaped = shaped;
            _heights = shaped ? Sized(ref stack._ground, _read.Width * _read.Depth) : [];
            if (shaped)
                stack.Composed.ReadHeightRegion(_read.I0, _read.J0, _read.I1, _read.J1, _heights);
        }

        public GroundSample At(int i, int j)
        {
            float x = i * _spacing, z = j * _spacing;
            if (!_shaped)
                return new GroundSample(x, z, 0f, 0f, 0f);
            float height = HeightAt(i, j);
            (float dx, float bendX) = Along(HeightAt(Math.Max(i - 1, 0), j), height, HeightAt(Math.Min(i + 1, _cells.I1), j), i > 0 && i < _cells.I1);
            (float dz, float bendZ) = Along(HeightAt(i, Math.Max(j - 1, 0)), height, HeightAt(i, Math.Min(j + 1, _cells.J1)), j > 0 && j < _cells.J1);
            return new GroundSample(x, z, height, MathF.Atan(MathF.Sqrt(dx * dx + dz * dz)) * (180f / MathF.PI), bendX + bendZ);
        }

        // The slope and bend of the ground across three samples in a line. At the world's edge two of them are the same
        // one, so the slope is taken over the one step there is and the bend is unknown.
        private (float Slope, float Bend) Along(float before, float middle, float after, bool inside) => inside
            ? ((after - before) / (2f * _spacing), (2f * middle - before - after) / (_spacing * _spacing))
            : ((after - before) / _spacing, 0f);

        private float HeightAt(int i, int j) => _heights[(j - _read.J0) * _read.Width + i - _read.I0] * _unit;
    }

    #endregion
}
