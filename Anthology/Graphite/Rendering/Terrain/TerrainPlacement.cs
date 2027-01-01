using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>One placed instance: a stable id, its prototype, where it stands in the world, its turn about up, its scale across, up and across, the up it leans to, and its tint.</summary>
public readonly record struct TerrainInstance(ulong Id, int Prototype, Double3 Position, float Yaw, Float3 Scale, Float3 Up, Float4 Color);

/// <summary>Instances over a terrain in square cells, which <see cref="TerrainProps"/> keeps placed around a viewer.</summary>
public interface ITerrainInstances
{
    /// <summary>Metres a cell spans.</summary>
    double CellSize { get; }

    /// <summary>The world x and z where cell 0, 0 starts.</summary>
    Double2 Origin { get; }

    /// <summary>The instances whose base lies in a cell. Any thread.</summary>
    IReadOnlyList<TerrainInstance> Cell(int x, int z);

    /// <summary>Raised with a world x and z box whose cells changed, to be placed again.</summary>
    event Action<Double2, Double2>? Changed;

    /// <summary>The cells a world x and z box touches.</summary>
    internal IEnumerable<(int X, int Z)> CellsUnder(Double2 min, Double2 max)
    {
        int x0 = (int)Math.Floor((min.X - Origin.X) / CellSize), x1 = (int)Math.Floor((max.X - Origin.X) / CellSize);
        int z0 = (int)Math.Floor((min.Y - Origin.Y) / CellSize), z1 = (int)Math.Floor((max.Y - Origin.Y) / CellSize);
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
                yield return (x, z);
    }
}

/// <summary>
/// The terrain's trees, see <see cref="TerrainData.Trees"/>, sorted into cells, each standing on the ground under it when
/// its cell is asked for and omitted over holes, following the trees, the ground and the terrain's position as they change. Any thread.
/// </summary>
public sealed class TerrainTreeInstances : ITerrainInstances, IDisposable
{
    private readonly TerrainData _data;
    private volatile Dictionary<(int, int), (int Index, TerrainTree Tree)[]> _sorted = [];
    private readonly ConcurrentDictionary<(int, int), TerrainInstance[]> _cells = new();
    private Double3 _placedAt;
    private long _version;

    public TerrainTreeInstances(TerrainData data, double cellSize = 64)
    {
        _data = data;
        CellSize = cellSize;
        _placedAt = data.Position;
        Sort();
        data.TreesChanged += OnTreesChanged;
        data.Edited += OnEdited;
    }

    public double CellSize { get; }

    public Double2 Origin => new(_data.Position.X, _data.Position.Z);

    public event Action<Double2, Double2>? Changed;

    public IReadOnlyList<TerrainInstance> Cell(int x, int z)
    {
        Forget(_data.Position);
        if (_cells.TryGetValue((x, z), out TerrainInstance[]? cached))
            return cached;
        long version = Interlocked.Read(ref _version);
        TerrainInstance[] built = Build(x, z);
        lock (_cells)
        {
            if (_version == version)
                _cells.TryAdd((x, z), built);
        }
        return built;
    }

    public void Dispose()
    {
        _data.TreesChanged -= OnTreesChanged;
        _data.Edited -= OnEdited;
    }

    private void OnEdited(TerrainEdited edited)
    {
        if (!edited.Heights && (edited.Layers & TerrainPageLayers.Holes) == 0)
            return;
        lock (_cells)
        {
            Interlocked.Increment(ref _version);
            foreach ((int, int) cell in ((ITerrainInstances)this).CellsUnder(edited.Min, edited.Max))
                _cells.TryRemove(cell, out _);
        }
        Changed?.Invoke(edited.Min, edited.Max);
    }

    private void OnTreesChanged()
    {
        Sort();
        lock (_cells)
        {
            Interlocked.Increment(ref _version);
            _cells.Clear();
        }
        Changed?.Invoke(Origin, Origin + new Double2(_data.SizeX, _data.SizeZ));
    }

    // Grounded cells hold world positions, so they go when the terrain moves
    private void Forget(Double3 position)
    {
        lock (_cells)
        {
            if (position == _placedAt)
                return;
            _placedAt = position;
            Interlocked.Increment(ref _version);
            _cells.Clear();
        }
    }

    private void Sort()
    {
        Dictionary<(int, int), List<(int, TerrainTree)>> cells = [];
        IReadOnlyList<TerrainTree> trees = _data.Trees;
        for (int i = 0; i < trees.Count; i++)
        {
            TerrainTree tree = trees[i];
            (int, int) cell = ((int)Math.Floor(tree.Position.X / CellSize), (int)Math.Floor(tree.Position.Z / CellSize));
            if (!cells.TryGetValue(cell, out List<(int, TerrainTree)>? list))
                cells[cell] = list = [];
            list.Add((i, tree));
        }
        Dictionary<(int, int), (int, TerrainTree)[]> sorted = [with(cells.Count)];
        foreach (((int, int) key, List<(int, TerrainTree)> list) in cells)
            sorted[key] = list.ToArray();
        _sorted = sorted;
    }

    private TerrainInstance[] Build(int x, int z)
    {
        if (!_sorted.TryGetValue((x, z), out (int Index, TerrainTree Tree)[]? trees))
            return [];
        TerrainInstance[] built = new TerrainInstance[trees.Length];
        int count = 0;
        for (int i = 0; i < trees.Length; i++)
        {
            TerrainTree tree = trees[i].Tree;
            Double3 at = _data.Position + tree.Position;
            if (_data.TryGetHeight(new Double2(at.X, at.Z), 0, out double ground, out bool hole))
                at = new Double3(at.X, ground, at.Z);
            else if (hole)
                continue;
            built[count++] = new TerrainInstance((ulong)trees[i].Index, tree.Prototype, at, tree.Yaw,
                new Float3(tree.WidthScale, tree.HeightScale, tree.WidthScale), new Float3(0f, 1f, 0f), tree.Tint);
        }
        return count == built.Length ? built : built[..count];
    }
}

/// <summary>
/// The terrain's mesh details grown from its density maps, see <see cref="TerrainDetailPrototype"/>: every finest quad
/// holds each prototype's density times its <see cref="TerrainDetailPrototype.Density"/> per square metre on average,
/// placed by an integer hash of the quad, so the same ground always grows the same details. Smooth noise picks each
/// one's size between the prototype's smallest and largest, and its tint between healthy and dry. Cells are cached until
/// an edit changes them. Safe to use from several threads.
/// </summary>
public sealed class TerrainDetailInstances : ITerrainInstances, IDisposable
{
    private readonly TerrainData _data;
    private readonly TerrainDetailPrototype[] _prototypes;
    private readonly ConcurrentDictionary<(int, int), TerrainInstance[]> _cells = new();
    private Double3 _placedAt;
    private long _version;

    public TerrainDetailInstances(TerrainData data, IReadOnlyList<TerrainDetailPrototype> prototypes, double cellSize = 32)
    {
        _data = data;
        _placedAt = data.Position;
        _prototypes = [.. prototypes];
        CellSize = cellSize;
        data.Edited += OnEdited;
    }

    public double CellSize { get; }

    public Double2 Origin => new(_data.Position.X, _data.Position.Z);

    public event Action<Double2, Double2>? Changed;

    public IReadOnlyList<TerrainInstance> Cell(int x, int z)
    {
        Forget(_data.Position);
        if (_cells.TryGetValue((x, z), out TerrainInstance[]? cached))
            return cached;
        long version = Interlocked.Read(ref _version);
        TerrainInstance[] built = Build(x, z);
        if (Interlocked.Read(ref _version) == version)
            _cells.TryAdd((x, z), built);
        return built;
    }

    public void Dispose() => _data.Edited -= OnEdited;

    // Cached cells hold world positions, so they go when the terrain moves
    private void Forget(Double3 position)
    {
        lock (_cells)
        {
            if (position == _placedAt)
                return;
            _placedAt = position;
            Interlocked.Increment(ref _version);
            _cells.Clear();
        }
    }

    private void OnEdited(TerrainEdited edited)
    {
        if (!edited.Heights && (edited.Layers & (TerrainPageLayers.Holes | TerrainPageLayers.Details)) == 0)
            return;
        Interlocked.Increment(ref _version);
        foreach ((int, int) cell in ((ITerrainInstances)this).CellsUnder(edited.Min, edited.Max))
            _cells.TryRemove(cell, out _);
        Changed?.Invoke(edited.Min, edited.Max);
    }

    private TerrainInstance[] Build(int cx, int cz)
    {
        TerrainHeader header = _data.Header;
        double spacing = header.Spacing;
        int i0 = Math.Max((int)Math.Ceiling(cx * CellSize / spacing), 0), i1 = Math.Min((int)Math.Ceiling((cx + 1) * CellSize / spacing), header.QuadsX);
        int j0 = Math.Max((int)Math.Ceiling(cz * CellSize / spacing), 0), j1 = Math.Min((int)Math.Ceiling((cz + 1) * CellSize / spacing), header.QuadsZ);
        List<TerrainInstance> instances = [];
        (int pagesX, int pagesZ) = _data.PagesAt(0);
        int heldX = -1, heldZ = -1;
        byte[]? holes = null, details = null;
        int detailCount = header.Details;
        for (int j = j0; j < j1; j++)
            for (int i = i0; i < i1; i++)
            {
                int px = Math.Min(i / TerrainPage.Quads, pagesX - 1), pz = Math.Min(j / TerrainPage.Quads, pagesZ - 1);
                if (px != heldX || pz != heldZ)
                {
                    (heldX, heldZ) = (px, pz);
                    (holes, details) = _data.TryGetLayers(new TerrainPageKey(0, px, pz), needSurface: true, needNormalAo: false, out TerrainData.PageLayers pageLayers)
                        ? (pageLayers.Holes, pageLayers.Details)
                        : (null, null);
                }
                if (details == null)
                    continue;
                int index = TerrainPage.Index(i - px * TerrainPage.Quads, j - pz * TerrainPage.Quads);
                if (holes != null && holes[index] != 0)
                    continue;
                for (int p = 0; p < _prototypes.Length && p < detailCount; p++)
                {
                    TerrainDetailPrototype prototype = _prototypes[p];
                    if (prototype.Mesh == null || prototype.Density <= 0)
                        continue;
                    double expected = details[TerrainPage.DetailIndex(p, index)] / 255.0 * prototype.Density * spacing * spacing;
                    if (expected <= 0)
                        continue;
                    ulong quad = Mix((ulong)(uint)i * 0x9E3779B97F4A7C15ul ^ (ulong)(uint)j * 0xC2B2AE3D27D4EB4Ful ^ (ulong)p * 0xD1B54A32D192ED03ul ^ header.Seed);
                    int count = (int)Math.Floor(expected) + (Unit(quad) < expected - Math.Floor(expected) ? 1 : 0);
                    for (int k = 0; k < count; k++)
                    {
                        ulong h = Mix(quad + (ulong)k * 0x9E3779B97F4A7C15ul);
                        Double2 xz = new(_data.Position.X + (i + Unit(h)) * spacing, _data.Position.Z + (j + Unit(Mix(h ^ 1))) * spacing);
                        if (!_data.TryGetGround(xz, out double height, out Float3 normal))
                            continue;
                        float t = (float)Math.Clamp(Noise(xz.X / prototype.NoiseSize, xz.Y / prototype.NoiseSize, (ulong)p) * 0.5 + 0.5, 0, 1);
                        float width = prototype.MinWidth + (prototype.MaxWidth - prototype.MinWidth) * t;
                        float tall = prototype.MinHeight + (prototype.MaxHeight - prototype.MinHeight) * t;
                        Float3 up = Float3.Normalize(Maths.Lerp(new Float3(0f, 1f, 0f), normal, Math.Clamp(prototype.AlignToGround, 0f, 1f)));
                        Float4 color = Maths.Lerp(prototype.HealthyColor, prototype.DryColor, t);
                        ulong id = (ulong)(uint)i << 40 ^ (ulong)(uint)j << 16 ^ (ulong)p << 8 ^ (ulong)k;
                        instances.Add(new TerrainInstance(id, p, new Double3(xz.X, height, xz.Y), (float)(Unit(Mix(h ^ 2)) * Math.Tau),
                            new Float3(width, tall, width), up, color));
                    }
                }
            }
        return instances.ToArray();
    }

    private static ulong Mix(ulong x)
    {
        x ^= x >> 30;
        x *= 0xBF58476D1CE4E5B9ul;
        x ^= x >> 27;
        x *= 0x94D049BB133111EBul;
        return x ^ x >> 31;
    }

    private static double Unit(ulong x) => (x >> 11) * (1.0 / (1ul << 53));

    // Smooth value noise from -1 to 1 with a feature every unit
    private static double Noise(double x, double z, ulong seed)
    {
        double fx = Math.Floor(x), fz = Math.Floor(z);
        double tx = x - fx, tz = z - fz;
        tx = tx * tx * (3 - 2 * tx);
        tz = tz * tz * (3 - 2 * tz);
        long ix = (long)fx, iz = (long)fz;
        double Corner(long a, long b) => Unit(Mix((ulong)a * 0x9E3779B97F4A7C15ul ^ (ulong)b * 0xC2B2AE3D27D4EB4Ful ^ seed * 0xD1B54A32D192ED03ul)) * 2 - 1;
        double c00 = Corner(ix, iz), c10 = Corner(ix + 1, iz), c01 = Corner(ix, iz + 1), c11 = Corner(ix + 1, iz + 1);
        return (c00 + (c10 - c00) * tx) * (1 - tz) + (c01 + (c11 - c01) * tx) * tz;
    }
}
