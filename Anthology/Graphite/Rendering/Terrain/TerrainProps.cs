using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>What a prototype's instances draw as.</summary>
public sealed class TerrainPropKind
{
    public required GpuMesh Mesh { get; init; }
    public LodSet? Lods { get; init; }
    public required Material[] Materials { get; init; }
    public RenderableFlags Flags { get; init; } = RenderableFlags.Static | RenderableFlags.CastShadows | RenderableFlags.ReceiveShadows;
    public float LodBias { get; init; } = 1f;
}

/// <summary>
/// Keeps instances placed as renderables in the cells around a viewer, from trees (<see cref="TerrainTreeInstances"/>)
/// or mesh details (<see cref="TerrainDetailInstances"/>). Cells are built on worker threads and added on
/// <see cref="Update"/>, nearest first, and leave once a cell beyond the range. When the instances change the cells
/// under the change are built again at once, instances that stay keeping their renderables and moving to their new
/// place. Host thread, the thread that edits the terrain.
/// </summary>
public sealed class TerrainProps : IDisposable
{
    private readonly RenderWorld _world;
    private readonly ITerrainInstances _source;
    private readonly TerrainPropKind?[] _kinds;
    private readonly Dictionary<(int, int), List<Placed>> _placed = [];
    private readonly Dictionary<(int, int), Task<IReadOnlyList<TerrainInstance>>> _building = [];
    private readonly List<((int, int) Cell, double Away)> _wanted = [];
    private readonly List<(int, int)> _stale = [];

    /// <param name="world">The world the props draw in.</param>
    /// <param name="source">Where the placed instances come from.</param>
    /// <param name="kinds">One per prototype by index, null for one drawn some other way.</param>
    public TerrainProps(RenderWorld world, ITerrainInstances source, IReadOnlyList<TerrainPropKind?> kinds)
    {
        _world = world;
        _source = source;
        _kinds = [.. kinds];
        source.Changed += OnChanged;
    }

    private readonly record struct Placed(TerrainInstance Instance, RenderableHandle Handle);

    /// <summary>Metres around the viewer whose cells are placed.</summary>
    public double Range { get; set; } = 400;

    /// <summary>The most cells added in one update.</summary>
    public int CellsPerUpdate { get; set; } = 4;

    /// <summary>The renderables placed.</summary>
    public int Count { get; private set; }

    /// <summary>The cells placed.</summary>
    public int Cells => _placed.Count;

    /// <summary>The cells still building.</summary>
    public int Building => _building.Count;

    public void Update(Double3 viewer)
    {
        Double2 at = new(viewer.X, viewer.Z);
        double size = _source.CellSize;
        int cx = (int)Math.Floor((at.X - _source.Origin.X) / size), cz = (int)Math.Floor((at.Y - _source.Origin.Y) / size);
        int reach = (int)Math.Ceiling(Range / size) + 1;
        List<((int, int) Cell, double Away)> wanted = _wanted;
        wanted.Clear();
        for (int z = cz - reach; z <= cz + reach; z++)
            for (int x = cx - reach; x <= cx + reach; x++)
            {
                double away = Away(x, z, at);
                if (away <= Range)
                    wanted.Add(((x, z), away));
            }
        wanted.Sort((a, b) => a.Away.CompareTo(b.Away));

        _stale.Clear();
        foreach ((int, int) cell in _placed.Keys)
            if (Away(cell.Item1, cell.Item2, at) > Range + size)
                _stale.Add(cell);
        foreach ((int, int) cell in _stale)
            Clear(cell);

        int added = 0;
        foreach (((int x, int z) cell, double _) in wanted)
        {
            if (_placed.ContainsKey(cell))
                continue;
            if (!_building.TryGetValue(cell, out Task<IReadOnlyList<TerrainInstance>>? task))
            {
                _building[cell] = Task.Run(() => _source.Cell(cell.x, cell.z));
                continue;
            }
            if (!task.IsCompleted || added >= CellsPerUpdate)
                continue;
            _building.Remove(cell);
            Place(cell, task.Result);
            added++;
        }

        _stale.Clear();
        foreach (((int, int) cell, Task<IReadOnlyList<TerrainInstance>> task) in _building)
            if (task.IsCompleted && Away(cell.Item1, cell.Item2, at) > Range)
                _stale.Add(cell);
        foreach ((int, int) cell in _stale)
            _building.Remove(cell);
    }

    /// <summary>Waits for every cell still building.</summary>
    public Task Settle() => Task.WhenAll(_building.Values);

    internal bool TryGetHandle(ulong id, out RenderableHandle handle)
    {
        foreach (List<Placed> list in _placed.Values)
        {
            int index = list.FindIndex(p => p.Instance.Id == id);
            if (index >= 0)
            {
                handle = list[index].Handle;
                return true;
            }
        }
        handle = default;
        return false;
    }

    /// <summary>Takes every cell away, to be placed again on the next updates.</summary>
    public void Reset()
    {
        foreach ((int, int) cell in _placed.Keys.ToArray())
            Clear(cell);
    }

    public void Dispose()
    {
        _source.Changed -= OnChanged;
        Reset();
    }

    private void OnChanged(Double2 min, Double2 max)
    {
        List<(int X, int Z)> changed = [];
        foreach ((int, int) cell in _source.CellsUnder(min, max))
        {
            _building.Remove(cell);
            if (_placed.ContainsKey(cell))
                changed.Add(cell);
        }
        IReadOnlyList<TerrainInstance>[] built = new IReadOnlyList<TerrainInstance>[changed.Count];
        if (built.Length > 1)
            Parallel.For(0, built.Length, i => built[i] = _source.Cell(changed[i].X, changed[i].Z));
        else if (built.Length == 1)
            built[0] = _source.Cell(changed[0].X, changed[0].Z);
        for (int i = 0; i < built.Length; i++)
            Replace(changed[i], _placed[changed[i]], built[i]);
    }

    // Moves the instances that stay, adds the new ones and removes the gone ones
    private void Replace((int, int) cell, List<Placed> old, IReadOnlyList<TerrainInstance> instances)
    {
        if (SameInstances(old, instances))
        {
            for (int i = 0; i < old.Count; i++)
                old[i] = Move(old[i], instances[i]);
            return;
        }
        Dictionary<ulong, Placed> before = [with(old.Count)];
        foreach (Placed placed in old)
            before[placed.Instance.Id] = placed;
        List<Placed> list = [with(instances.Count)];
        foreach (TerrainInstance instance in instances)
        {
            if (before.Remove(instance.Id, out Placed kept))
            {
                if (kept.Instance.Prototype == instance.Prototype)
                {
                    list.Add(Move(kept, instance));
                    continue;
                }
                _world.Remove(kept.Handle);
            }
            if (Add(instance) is Placed added)
                list.Add(added);
        }
        foreach (Placed gone in before.Values)
            _world.Remove(gone.Handle);
        Count += list.Count - old.Count;
        _placed[cell] = list;
    }

    private static bool SameInstances(List<Placed> old, IReadOnlyList<TerrainInstance> instances)
    {
        if (old.Count != instances.Count)
            return false;
        for (int i = 0; i < old.Count; i++)
            if (old[i].Instance.Id != instances[i].Id || old[i].Instance.Prototype != instances[i].Prototype)
                return false;
        return true;
    }

    // Gives a placed instance's renderable its new place and tint where they changed
    private Placed Move(in Placed placed, in TerrainInstance instance)
    {
        if (placed.Instance == instance)
            return placed;
        _world.SetTransform(placed.Handle, Transform(instance));
        if (placed.Instance.Color != instance.Color)
            _world.SetColor(placed.Handle, instance.Color);
        return placed with { Instance = instance };
    }

    private Placed? Add(in TerrainInstance instance)
    {
        TerrainPropKind? kind = (uint)instance.Prototype < (uint)_kinds.Length ? _kinds[instance.Prototype] : null;
        if (kind == null)
            return null;
        RenderableHandle handle = _world.Add(new RenderableDesc
        {
            Mesh = kind.Mesh,
            Lods = kind.Lods,
            LodBias = kind.LodBias,
            Flags = kind.Flags,
            Transform = Transform(instance),
            Color = instance.Color,
        }, kind.Materials);
        return new Placed(instance, handle);
    }

    private static Double4x4 Transform(in TerrainInstance instance)
    {
        Quaternion turn = Quaternion.FromToRotation(new Float3(0f, 1f, 0f), instance.Up) * Quaternion.RotateY(instance.Yaw);
        return Double4x4.CreateTRS(instance.Position, turn, new Double3(instance.Scale.X, instance.Scale.Y, instance.Scale.Z));
    }

    private void Place((int, int) cell, IReadOnlyList<TerrainInstance> instances)
    {
        List<Placed> list = [with(instances.Count)];
        foreach (TerrainInstance instance in instances)
            if (Add(instance) is Placed added)
                list.Add(added);
        _placed[cell] = list;
        Count += list.Count;
    }

    private void Clear((int, int) cell)
    {
        foreach (Placed placed in _placed[cell])
            _world.Remove(placed.Handle);
        Count -= _placed[cell].Count;
        _placed.Remove(cell);
    }

    // The distance in x and z from a point to the nearest edge of a cell, 0 inside it
    private double Away(int x, int z, Double2 at)
    {
        double size = _source.CellSize;
        double ox = _source.Origin.X + x * size, oz = _source.Origin.Y + z * size;
        double dx = Math.Max(Math.Max(ox - at.X, at.X - ox - size), 0);
        double dz = Math.Max(Math.Max(oz - at.Y, at.Y - oz - size), 0);
        return Math.Sqrt(dx * dx + dz * dz);
    }
}
