using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Graphite.Rendering;

/// <summary>
/// Supplies a terrain's pages, height bounds and trees on demand at any level of detail, without a pre-built package
/// stream. Every method other than <see cref="GetTrees"/> may be called concurrently from worker threads.
/// </summary>
public interface ITerrainPageSource
{
    /// <summary>The world dimensions, level counts, splat map count and detail prototype count of the terrain.</summary>
    TerrainHeader Header { get; }

    /// <summary>
    /// Conservative lowest and highest 16-bit height samples under one quarter of a page, 0 to 3 for -x -z, +x -z,
    /// -x +z, +x +z. Returns false when unknown, leaving the full height range until finest pages tighten it.
    /// </summary>
    bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max);

    /// <summary>
    /// Fills a row-major rectangle of height samples at a level from (x0, z0), where sample (x, z) stands on finest
    /// sample (x &lt;&lt; level, z &lt;&lt; level) clamped to the world's edges.
    /// </summary>
    void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination);

    /// <summary>
    /// Fills a zeroed buffer of <see cref="TerrainPage.Samples"/> hole flags (1 where the quad whose lowest corner the
    /// sample is is cut out) for a page below <see cref="TerrainHeader.SplatLevels"/>, returning whether any hole exists.
    /// </summary>
    bool FillHoles(TerrainPageKey key, Span<byte> holes);

    /// <summary>
    /// Fills a page's splat weights (indexed by <see cref="TerrainPage.SplatIndex"/>, pre-filled to layer 0) and
    /// finest-level detail densities (indexed by <see cref="TerrainPage.DetailIndex"/>, pre-filled to 0). Empty spans
    /// indicate channels the level or terrain omits.
    /// </summary>
    void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails);

    /// <summary>The trees standing on the terrain, in local coordinates from <see cref="TerrainData.Position"/>.</summary>
    IReadOnlyList<TerrainTree> GetTrees();
}

/// <summary>Per-page state and cached layers for a virtual <see cref="TerrainData"/>.</summary>
internal sealed class VirtualPageSlot
{
    public readonly ushort[] Bounds = new ushort[8];
    public long Version;
    public bool FastOcclusion;
    public bool Unbaked;
    public VirtualPageEntry? Cached;
}

/// <summary>Immutable synthesized layers cached for one virtual page, upgraded in place as richer queries hit it.</summary>
internal sealed class VirtualPageEntry
{
    public required ushort[] Heights { get; init; }
    public byte[]? Holes { get; init; }
    public byte[]? Splat { get; init; }
    public byte[]? Details { get; init; }
    public bool SurfaceReady { get; init; }
    public TerrainPage? Page { get; init; }
    public bool FullOcclusion { get; init; }
    public long Stamp;
}

public sealed partial class TerrainData
{
    public const int DefaultCacheCapacity = 256;

    private sealed record SourceState(ITerrainPageSource Source, long Version);

    private volatile SourceState? _virtual;
    private readonly object _virtualLock = new();
    private readonly List<TerrainPageKey> _cachedVirtual = [];
    private int _cacheCapacity;
    private int _interestCapacity;
    private long _cacheClock = 1;

    private TerrainData(ITerrainPageSource source, int cacheCapacity)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheCapacity, 1);
        TerrainHeader header = source.Header ?? throw new ArgumentException("A terrain page source must provide a header.", nameof(source));
        if (header.QuadsX < 1 || header.QuadsZ < 1 || header.Levels < 1 || header.Spacing <= 0 || header.Range < 0)
            throw new ArgumentException("The terrain header dimensions and spacing must be positive.", nameof(source));

        Header = header;
        _cacheCapacity = cacheCapacity;
        _virtual = new SourceState(source, 1);

        int totalPages = 0;
        for (int level = 0; level < header.Levels; level++)
            totalPages += header.PagesX(level) * header.PagesZ(level);
        _entries = new Dictionary<TerrainPageKey, TerrainPageEntry>(totalPages);
        for (int level = 0; level < header.Levels; level++)
        {
            int pagesX = header.PagesX(level), pagesZ = header.PagesZ(level);
            for (int pz = 0; pz < pagesZ; pz++)
                for (int px = 0; px < pagesX; px++)
                {
                    VirtualPageSlot slot = new();
                    TerrainPageKey key = new(level, px, pz);
                    _entries[key] = new TerrainPageEntry { Bounds = slot.Bounds, Offsets = [], Lengths = [], Virtual = slot };
                }
        }
        RefreshVirtualBounds(source, new Box(0, header.QuadsX, 0, header.QuadsZ));
        _trees = [.. source.GetTrees()];
    }

    /// <summary>Whether the terrain synthesizes pages on demand from an <see cref="ITerrainPageSource"/>.</summary>
    public bool IsVirtual => _virtual != null;

    /// <summary>The source supplying virtual pages, or null when backed by a package stream.</summary>
    public ITerrainPageSource? PageSource => _virtual?.Source;

    /// <summary>Creates a virtual terrain backed by an <see cref="ITerrainPageSource"/> with <see cref="DefaultCacheCapacity"/> cached CPU pages.</summary>
    public static TerrainData Create(ITerrainPageSource source) => new(source, DefaultCacheCapacity);

    /// <summary>Creates a virtual terrain backed by an <see cref="ITerrainPageSource"/> with a bounded CPU page cache.</summary>
    public static TerrainData Create(ITerrainPageSource source, int cacheCapacity) => new(source, cacheCapacity);

    /// <summary>
    /// Replaces the active <see cref="ITerrainPageSource"/> without invalidating pages yet, reloading trees when
    /// <paramref name="treesChanged"/> is set. Pair with <see cref="InvalidateRegion"/> over each dirty sample box.
    /// </summary>
    public void SetSource(ITerrainPageSource source, bool treesChanged)
    {
        ValidateNewSource(source);
        lock (_editLock)
        {
            lock (_virtualLock)
            {
                SourceState current = _virtual ?? throw new InvalidOperationException("Only a virtual terrain has a page source.");
                _virtual = new SourceState(source, current.Version + 1);
            }
            if (treesChanged)
                ReloadSourceTrees(source);
        }
        if (treesChanged)
            TreesChanged?.Invoke();
    }

    /// <summary>
    /// Replaces the active <see cref="ITerrainPageSource"/> and invalidates a box of finest samples from (i0, j0) to
    /// (i1, j1), both ends included. Without <paramref name="bakeOcclusion"/>, refreshed pages estimate occlusion via
    /// <see cref="TerrainBake.BoxFast"/> until <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited SetSource(ITerrainPageSource source, int i0, int j0, int i1, int j1, TerrainPageLayers layers, bool bakeOcclusion, bool treesChanged)
    {
        ValidateNewSource(source);
        Box box = InWorld(i0, j0, i1, j1);
        List<TerrainPageArea> areas = [];
        lock (_editLock)
        {
            lock (_virtualLock)
            {
                SourceState current = _virtual ?? throw new InvalidOperationException("Only a virtual terrain has a page source.");
                _virtual = new SourceState(source, current.Version + 1);
                InvalidateVirtualLocked(source, box, layers, bakeOcclusion, areas);
            }
            if (treesChanged)
                ReloadSourceTrees(source);
        }
        TerrainEdited result = areas.Count == 0 ? new TerrainEdited(Position.XZ, Position.XZ, []) : Raise(Around(box, areas));
        if (treesChanged)
            TreesChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// Invalidates cached pages and refreshes bounds over a box of finest samples from (i0, j0) to (i1, j1), both ends
    /// included, raising <see cref="Edited"/> for affected page areas. Without <paramref name="bakeOcclusion"/>,
    /// refreshed pages estimate occlusion until <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited InvalidateRegion(int i0, int j0, int i1, int j1, TerrainPageLayers layers, bool bakeOcclusion)
    {
        if (_virtual == null)
            throw new InvalidOperationException("Only a virtual terrain supports region invalidation.");
        Box box = InWorld(i0, j0, i1, j1);
        if (box.IsEmpty || layers == TerrainPageLayers.None)
            return new TerrainEdited(Position.XZ, Position.XZ, []);

        List<TerrainPageArea> areas = [];
        lock (_editLock)
            lock (_virtualLock)
            {
                SourceState current = _virtual ?? throw new InvalidOperationException("Only a virtual terrain supports region invalidation.");
                InvalidateVirtualLocked(current.Source, box, layers, bakeOcclusion, areas);
            }
        return areas.Count == 0 ? new TerrainEdited(Position.XZ, Position.XZ, []) : Raise(Around(box, areas));
    }

    private void ValidateNewSource(ITerrainPageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_virtual == null)
            throw new InvalidOperationException("Only a virtual terrain has a page source.");
        if (source.Header != Header)
            throw new ArgumentException("The new page source must match the terrain's header.", nameof(source));
    }

    private void ReloadSourceTrees(ITerrainPageSource source)
    {
        IReadOnlyList<TerrainTree> next = source.GetTrees();
        lock (_trees)
        {
            _trees.Clear();
            _trees.AddRange(next);
        }
    }

    private void InvalidateVirtualLocked(ITerrainPageSource source, in Box box, TerrainPageLayers layers, bool bakeOcclusion, List<TerrainPageArea> areas)
    {
        if (box.IsEmpty || layers == TerrainPageLayers.None)
            return;

        Dictionary<TerrainPageKey, TerrainPageArea> merged = [];
        bool ground = (layers & TerrainPageLayers.Ground) != 0;
        if (ground)
        {
            for (int level = 0; level < Levels; level++)
            {
                Box on = OnLevel(box, level);
                if (on.IsEmpty)
                    continue;
                (int pagesX, int pagesZ) = PagesAt(level);
                Box fullHalo = new(
                    Math.Max(on.I0 - TerrainBake.Reach, -TerrainPage.Apron), Math.Min(on.I1 + TerrainBake.Reach, pagesX * TerrainPage.Quads + TerrainPage.Apron),
                    Math.Max(on.J0 - TerrainBake.Reach, -TerrainPage.Apron), Math.Min(on.J1 + TerrainBake.Reach, pagesZ * TerrainPage.Quads + TerrainPage.Apron));
                foreach ((TerrainPageKey key, Box _) in PagesUnder(fullHalo, level))
                {
                    if (_entries[key].Virtual is not { } slot)
                        continue;
                    Interlocked.Increment(ref slot.Version);
                    EvictSlotLocked(key, slot);
                    if (bakeOcclusion)
                    {
                        Volatile.Write(ref slot.FastOcclusion, false);
                        Volatile.Write(ref slot.Unbaked, false);
                    }
                    else
                        Volatile.Write(ref slot.Unbaked, true);
                }

                int reach = bakeOcclusion ? TerrainBake.Reach : TerrainBake.FastReach;
                Box activeHalo = bakeOcclusion
                    ? fullHalo
                    : new Box(
                        Math.Max(on.I0 - reach, -TerrainPage.Apron), Math.Min(on.I1 + reach, pagesX * TerrainPage.Quads + TerrainPage.Apron),
                        Math.Max(on.J0 - reach, -TerrainPage.Apron), Math.Min(on.J1 + reach, pagesZ * TerrainPage.Quads + TerrainPage.Apron));
                foreach ((TerrainPageKey key, Box part) in PagesUnder(activeHalo, level))
                {
                    if (!bakeOcclusion && _entries[key].Virtual is { } activeSlot)
                        Volatile.Write(ref activeSlot.FastOcclusion, true);
                    MergeArea(merged, new TerrainPageArea(key, part.I0, part.J0, part.I1, part.J1, TerrainPageLayers.Ground));
                }
            }
            RefreshVirtualBounds(source, box);
        }

        TerrainPageLayers surfaceLayers = layers & (TerrainPageLayers.Splat | TerrainPageLayers.Holes | TerrainPageLayers.Details);
        if (Header.SplatMaps == 0)
            surfaceLayers &= ~TerrainPageLayers.Splat;
        if (Header.Details == 0)
            surfaceLayers &= ~TerrainPageLayers.Details;
        if (surfaceLayers != TerrainPageLayers.None)
        {
            int maxLevels = (surfaceLayers & (TerrainPageLayers.Splat | TerrainPageLayers.Holes)) != 0 ? Math.Min(Header.SplatLevels, Levels) : 1;
            for (int level = 0; level < maxLevels; level++)
            {
                TerrainPageLayers atLevel = level == 0 ? surfaceLayers : surfaceLayers & (TerrainPageLayers.Splat | TerrainPageLayers.Holes);
                if (atLevel == TerrainPageLayers.None)
                    continue;
                Box on = OnLevel(box, level);
                if (on.IsEmpty)
                    continue;
                foreach ((TerrainPageKey key, Box part) in PagesUnder(on, level))
                {
                    if (_entries[key].Virtual is not { } slot)
                        continue;
                    Interlocked.Increment(ref slot.Version);
                    EvictSlotLocked(key, slot);
                    MergeArea(merged, new TerrainPageArea(key, part.I0, part.J0, part.I1, part.J1, atLevel));
                }
            }
        }

        areas.AddRange(merged.Values);
    }

    private TerrainEdited BakeVirtualRegion(in Box box)
    {
        List<TerrainPageArea> areas = [];
        lock (_editLock)
            lock (_virtualLock)
            {
                for (int level = 0; level < Levels; level++)
                {
                    Box on = OnLevel(box, level);
                    if (on.IsEmpty)
                        continue;
                    (int pagesX, int pagesZ) = PagesAt(level);
                    Box baked = new(
                        Math.Max(on.I0 - TerrainBake.Reach, -TerrainPage.Apron), Math.Min(on.I1 + TerrainBake.Reach, pagesX * TerrainPage.Quads + TerrainPage.Apron),
                        Math.Max(on.J0 - TerrainBake.Reach, -TerrainPage.Apron), Math.Min(on.J1 + TerrainBake.Reach, pagesZ * TerrainPage.Quads + TerrainPage.Apron));
                    foreach ((TerrainPageKey key, Box part) in PagesUnder(baked, level))
                    {
                        if (_entries[key].Virtual is not { } slot || !slot.Unbaked && !slot.FastOcclusion)
                            continue;
                        Volatile.Write(ref slot.FastOcclusion, false);
                        Volatile.Write(ref slot.Unbaked, false);
                        Interlocked.Increment(ref slot.Version);
                        if (slot.Cached is { Page: not null, FullOcclusion: false } cached)
                            Volatile.Write(ref slot.Cached, new VirtualPageEntry
                            {
                                Heights = cached.Heights,
                                Holes = cached.Holes,
                                Splat = cached.Splat,
                                Details = cached.Details,
                                SurfaceReady = cached.SurfaceReady,
                                Stamp = Volatile.Read(ref cached.Stamp),
                            });
                        areas.Add(new TerrainPageArea(key, part.I0, part.J0, part.I1, part.J1, TerrainPageLayers.Ground));
                    }
                }
            }
        return areas.Count == 0 ? new TerrainEdited(Position.XZ, Position.XZ, []) { Heights = false } : Raise(Around(box, areas) with { Heights = false });
    }

    private static void MergeArea(Dictionary<TerrainPageKey, TerrainPageArea> merged, in TerrainPageArea area) =>
        merged[area.Key] = merged.TryGetValue(area.Key, out TerrainPageArea existing) ? existing.Union(area) : area;

    private void GuardInPlaceEdit()
    {
        if (_virtual != null)
            throw new InvalidOperationException("A virtual terrain follows its page source rather than in-place edits.");
    }

    private int EffectiveCacheCapacity => Math.Max(_cacheCapacity, _interestCapacity);

    private void Touch(VirtualPageEntry entry)
    {
        long now = Volatile.Read(ref _cacheClock);
        if (Volatile.Read(ref entry.Stamp) != now)
            Volatile.Write(ref entry.Stamp, now);
    }

    private bool IsVirtualLoaded(TerrainPageKey key) =>
        _entries.TryGetValue(key, out TerrainPageEntry entry) && entry.Virtual is { } slot && Volatile.Read(ref slot.Cached) != null;

    private void UnloadVirtual(TerrainPageKey key)
    {
        if (!_entries.TryGetValue(key, out TerrainPageEntry entry) || entry.Virtual is not { } slot)
            return;
        lock (_virtualLock)
            EvictSlotLocked(key, slot);
    }

    private void DisposeVirtual()
    {
        lock (_virtualLock)
        {
            foreach (TerrainPageKey key in _cachedVirtual)
                if (_entries.TryGetValue(key, out TerrainPageEntry entry) && entry.Virtual is { } slot)
                    Volatile.Write(ref slot.Cached, null);
            _cachedVirtual.Clear();
        }
    }

    private Task SetVirtualInterest(HashSet<TerrainPageKey> wanted)
    {
        lock (_virtualLock)
        {
            _interestCapacity = wanted.Count;
            for (int i = _cachedVirtual.Count - 1; i >= 0; i--)
            {
                TerrainPageKey key = _cachedVirtual[i];
                if (key.Level != 0 || wanted.Contains(key))
                    continue;
                if (_entries.TryGetValue(key, out TerrainPageEntry entry) && entry.Virtual is { } slot)
                    Volatile.Write(ref slot.Cached, null);
                _cachedVirtual[i] = _cachedVirtual[^1];
                _cachedVirtual.RemoveAt(_cachedVirtual.Count - 1);
            }
            TrimCacheLocked();
        }
        return Task.WhenAll(wanted.Where(key => !IsVirtualLoaded(key)).Select(key => Task.Run(() =>
        {
            GetVirtualEntry(key, needSurface: false, needPage: false, cache: true, forceFullOcclusion: false);
        })));
    }

    private void EvictSlotLocked(TerrainPageKey key, VirtualPageSlot slot)
    {
        if (slot.Cached == null)
            return;
        Volatile.Write(ref slot.Cached, null);
        int index = _cachedVirtual.IndexOf(key);
        if (index >= 0)
        {
            _cachedVirtual[index] = _cachedVirtual[^1];
            _cachedVirtual.RemoveAt(_cachedVirtual.Count - 1);
        }
    }

    private void StoreCachedLocked(TerrainPageKey key, VirtualPageSlot slot, VirtualPageEntry entry)
    {
        bool alreadyTracked = slot.Cached != null;
        entry.Stamp = Interlocked.Increment(ref _cacheClock);
        Volatile.Write(ref slot.Cached, entry);
        if (!alreadyTracked)
        {
            _cachedVirtual.Add(key);
            TrimCacheLocked();
        }
    }

    private void TrimCacheLocked()
    {
        int limit = EffectiveCacheCapacity;
        while (_cachedVirtual.Count > limit)
        {
            int oldestIndex = 0;
            long oldestStamp = long.MaxValue;
            for (int i = 0; i < _cachedVirtual.Count; i++)
            {
                TerrainPageKey candidate = _cachedVirtual[i];
                long stamp = _entries[candidate].Virtual?.Cached is { } cached ? Volatile.Read(ref cached.Stamp) : long.MinValue;
                if (stamp < oldestStamp)
                {
                    oldestStamp = stamp;
                    oldestIndex = i;
                }
            }
            TerrainPageKey victim = _cachedVirtual[oldestIndex];
            if (_entries.TryGetValue(victim, out TerrainPageEntry entry) && entry.Virtual is { } slot)
                Volatile.Write(ref slot.Cached, null);
            _cachedVirtual[oldestIndex] = _cachedVirtual[^1];
            _cachedVirtual.RemoveAt(_cachedVirtual.Count - 1);
        }
    }

    private TerrainPage? GetVirtualPage(TerrainPageKey key, bool cache, bool forceFullOcclusion) =>
        GetVirtualEntry(key, needSurface: true, needPage: true, cache, forceFullOcclusion)?.Page;

    internal bool TryGetHeights(TerrainPageKey key, out ushort[] heights)
    {
        if (_virtual != null)
        {
            if (GetVirtualEntry(key, needSurface: false, needPage: false, cache: true, forceFullOcclusion: false) is { } virtualEntry)
            {
                heights = virtualEntry.Heights;
                return true;
            }
            heights = [];
            return false;
        }
        if (GetPage(key) is { } page)
        {
            heights = page.Heights;
            return true;
        }
        heights = [];
        return false;
    }

    internal bool TryGetGeometry(TerrainPageKey key, bool needSplat, out ushort[] heights, out byte[]? holes, out byte[]? splat)
    {
        if (_virtual != null)
        {
            bool surface = needSplat && Header.SplatMaps > 0 && key.Level < Header.SplatLevels;
            if (GetVirtualEntry(key, surface, needPage: false, cache: true, forceFullOcclusion: false) is { } virtualEntry)
            {
                heights = virtualEntry.Heights;
                holes = virtualEntry.Holes;
                splat = virtualEntry.Splat;
                return true;
            }
            heights = [];
            holes = null;
            splat = null;
            return false;
        }
        if (GetPage(key) is { } page)
        {
            heights = page.Heights;
            holes = page.Holes;
            splat = page.Splat;
            return true;
        }
        heights = [];
        holes = null;
        splat = null;
        return false;
    }

    internal bool TryGetSurface(TerrainPageKey key, out ushort[] heights, out byte[]? holes, out byte[]? splat, out byte[]? details)
    {
        if (_virtual != null)
        {
            if (GetVirtualEntry(key, needSurface: true, needPage: false, cache: true, forceFullOcclusion: false) is { } virtualEntry)
            {
                heights = virtualEntry.Heights;
                holes = virtualEntry.Holes;
                splat = virtualEntry.Splat;
                details = virtualEntry.Details;
                return true;
            }
            heights = [];
            holes = null;
            splat = null;
            details = null;
            return false;
        }
        if (GetPage(key) is { } page)
        {
            heights = page.Heights;
            holes = page.Holes;
            splat = page.Splat;
            details = page.Details;
            return true;
        }
        heights = [];
        holes = null;
        splat = null;
        details = null;
        return false;
    }

    private VirtualPageEntry? GetVirtualEntry(TerrainPageKey key, bool needSurface, bool needPage, bool cache, bool forceFullOcclusion)
    {
        if (!_entries.TryGetValue(key, out TerrainPageEntry pageEntry) || pageEntry.Virtual is not { } slot || _virtual is not { } state)
            return null;

        bool fast = !forceFullOcclusion && Volatile.Read(ref slot.FastOcclusion);
        VirtualPageEntry? existing = Volatile.Read(ref slot.Cached);
        if (existing != null && (!needSurface && !needPage || existing.SurfaceReady) && (!needPage || existing.Page != null && (existing.FullOcclusion || fast)))
        {
            Touch(existing);
            return existing;
        }

        long version = Volatile.Read(ref slot.Version);
        ushort[] heights;
        byte[]? holes;
        byte[]? normalAo = null;
        if (existing != null)
        {
            heights = existing.Heights;
            holes = existing.Holes;
            if (needPage)
                normalAo = SynthesizeNormalAo(state.Source, key, fast);
        }
        else if (needPage)
        {
            (heights, normalAo) = SynthesizeHeightsAndNormalAo(state.Source, key, fast);
            holes = SynthesizeHoles(state.Source, key);
        }
        else
        {
            heights = new ushort[TerrainPage.Samples];
            state.Source.FillHeights(key.Level, key.X * TerrainPage.Quads - TerrainPage.Apron, key.Z * TerrainPage.Quads - TerrainPage.Apron, TerrainPage.Size, TerrainPage.Size, heights);
            holes = SynthesizeHoles(state.Source, key);
        }

        byte[]? splat = null;
        byte[]? details = null;
        bool surfaceReady = existing is { SurfaceReady: true };
        if (surfaceReady && existing != null)
        {
            splat = existing.Splat;
            details = existing.Details;
        }
        else if (needSurface || needPage)
        {
            SynthesizeSurface(state.Source, key, out splat, out details);
            surfaceReady = true;
        }

        TerrainPage? page = needPage && normalAo != null ? new TerrainPage(key, heights, normalAo, splat, holes, details) : existing?.Page;
        VirtualPageEntry built = new()
        {
            Heights = heights,
            Holes = holes,
            Splat = splat,
            Details = details,
            SurfaceReady = surfaceReady,
            Page = page,
            FullOcclusion = page != null && (needPage ? !fast : existing is { FullOcclusion: true }),
        };

        Span<ushort> finestBounds = stackalloc ushort[8];
        if (key.Level == 0)
            TerrainBake.FinestBounds(heights, finestBounds);

        lock (_virtualLock)
        {
            if (slot.Version == version && ReferenceEquals(_virtual, state))
            {
                if (key.Level == 0)
                    TightenFinestBoundsLocked(key, finestBounds);
                if (cache || slot.Cached != null)
                    StoreCachedLocked(key, slot, built);
            }
        }
        return built;
    }

    private (ushort[] Heights, byte[] NormalAo) SynthesizeHeightsAndNormalAo(ITerrainPageSource source, TerrainPageKey key, bool fast)
    {
        int reach = fast ? TerrainBake.FastReach : TerrainBake.Reach;
        int x0 = key.X * TerrainPage.Quads - TerrainPage.Apron, z0 = key.Z * TerrainPage.Quads - TerrainPage.Apron;
        int gridWidth = TerrainPage.Size + 2 * reach;
        using TerrainGrid grid = new(x0 - reach, z0 - reach, gridWidth, gridWidth);
        source.FillHeights(key.Level, grid.X, grid.Z, grid.Width, grid.Depth, grid.Samples.AsSpan(0, grid.Width * grid.Depth));

        ushort[] heights = new ushort[TerrainPage.Samples];
        for (int z = 0; z < TerrainPage.Size; z++)
            grid.Row(z0 + z).Slice(reach, TerrainPage.Size).CopyTo(heights.AsSpan(z * TerrainPage.Size, TerrainPage.Size));

        byte[] normalAo = new byte[TerrainPage.Samples * 4];
        if (fast)
            TerrainBake.BoxFast(grid, x0, z0, TerrainPage.Size, TerrainPage.Size, SpacingAt(key.Level), Header.Range / 65535.0, normalAo);
        else
            TerrainBake.Box(grid, x0, z0, TerrainPage.Size, TerrainPage.Size, SpacingAt(key.Level), Header.Range / 65535.0, normalAo);
        return (heights, normalAo);
    }

    private byte[] SynthesizeNormalAo(ITerrainPageSource source, TerrainPageKey key, bool fast)
    {
        int reach = fast ? TerrainBake.FastReach : TerrainBake.Reach;
        int x0 = key.X * TerrainPage.Quads - TerrainPage.Apron, z0 = key.Z * TerrainPage.Quads - TerrainPage.Apron;
        int gridWidth = TerrainPage.Size + 2 * reach;
        using TerrainGrid grid = new(x0 - reach, z0 - reach, gridWidth, gridWidth);
        source.FillHeights(key.Level, grid.X, grid.Z, grid.Width, grid.Depth, grid.Samples.AsSpan(0, grid.Width * grid.Depth));

        byte[] normalAo = new byte[TerrainPage.Samples * 4];
        if (fast)
            TerrainBake.BoxFast(grid, x0, z0, TerrainPage.Size, TerrainPage.Size, SpacingAt(key.Level), Header.Range / 65535.0, normalAo);
        else
            TerrainBake.Box(grid, x0, z0, TerrainPage.Size, TerrainPage.Size, SpacingAt(key.Level), Header.Range / 65535.0, normalAo);
        return normalAo;
    }

    private byte[]? SynthesizeHoles(ITerrainPageSource source, TerrainPageKey key)
    {
        if (key.Level >= Header.SplatLevels)
            return null;
        byte[] scratch = ArrayPool<byte>.Shared.Rent(TerrainPage.Samples);
        try
        {
            Span<byte> span = scratch.AsSpan(0, TerrainPage.Samples);
            span.Clear();
            return source.FillHoles(key, span) && span.ContainsAnyExcept((byte)0) ? span.ToArray() : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private void SynthesizeSurface(ITerrainPageSource source, TerrainPageKey key, out byte[]? splat, out byte[]? details)
    {
        splat = null;
        details = null;
        int splatLength = key.Level < Header.SplatLevels && Header.SplatMaps > 0 ? TerrainPage.Samples * 4 * Header.SplatMaps : 0;
        int detailLength = key.Level == 0 && Header.Details > 0 ? TerrainPage.Samples * Header.Details : 0;
        if (splatLength == 0 && detailLength == 0)
            return;

        byte[]? rentedSplat = splatLength > 0 ? ArrayPool<byte>.Shared.Rent(splatLength) : null;
        byte[]? rentedDetails = detailLength > 0 ? ArrayPool<byte>.Shared.Rent(detailLength) : null;
        try
        {
            Span<byte> splatSpan = rentedSplat != null ? rentedSplat.AsSpan(0, splatLength) : Span<byte>.Empty;
            Span<byte> detailSpan = rentedDetails != null ? rentedDetails.AsSpan(0, detailLength) : Span<byte>.Empty;
            if (!splatSpan.IsEmpty)
            {
                splatSpan.Clear();
                for (int i = 0; i < TerrainPage.Samples; i++)
                    splatSpan[i * 4] = 255;
            }
            detailSpan.Clear();

            source.FillSurface(key, splatSpan, detailSpan, out bool hasSplat, out bool hasDetails);
            if (hasSplat && !splatSpan.IsEmpty)
                splat = splatSpan.ToArray();
            if (hasDetails && !detailSpan.IsEmpty && detailSpan.ContainsAnyExcept((byte)0))
                details = detailSpan.ToArray();
        }
        finally
        {
            if (rentedSplat != null)
                ArrayPool<byte>.Shared.Return(rentedSplat);
            if (rentedDetails != null)
                ArrayPool<byte>.Shared.Return(rentedDetails);
        }
    }

    // Writes quarter bounds so lock-free readers never observe an inverted or narrower interval mid-write
    private static void WriteBoundsSafe(ushort[] target, ReadOnlySpan<ushort> next)
    {
        for (int q = 0; q < 4; q++)
        {
            int at = q * 2;
            ushort low = Math.Min(next[at], next[at + 1]);
            ushort high = Math.Max(next[at], next[at + 1]);
            if (low <= target[at])
            {
                Volatile.Write(ref target[at], low);
                Volatile.Write(ref target[at + 1], high);
            }
            else
            {
                Volatile.Write(ref target[at + 1], high);
                Volatile.Write(ref target[at], low);
            }
        }
    }

    private void RefreshVirtualBounds(ITerrainPageSource source, in Box box)
    {
        const int Quads = TerrainPage.Quads;
        (int pagesX, int pagesZ) = PagesAt(0);
        int px0 = Math.Max((box.I0 + Quads - 1) / Quads - 1, 0), px1 = Math.Min(box.I1 / Quads, pagesX - 1);
        int pz0 = Math.Max((box.J0 + Quads - 1) / Quads - 1, 0), pz1 = Math.Min(box.J1 / Quads, pagesZ - 1);
        Span<ushort> bounds = stackalloc ushort[8];
        for (int pz = pz0; pz <= pz1; pz++)
            for (int px = px0; px <= px1; px++)
            {
                TerrainPageKey key = new(0, px, pz);
                for (int q = 0; q < 4; q++)
                {
                    if (!source.TryGetQuarterBounds(key, q, out ushort min, out ushort max))
                        (min, max) = (0, ushort.MaxValue);
                    bounds[q * 2] = Math.Min(min, max);
                    bounds[q * 2 + 1] = Math.Max(min, max);
                }
                WriteBoundsSafe(_entries[key].Bounds, bounds);
            }
        for (int level = 1; level < Levels; level++)
            for (int z = pz0 >> level; z <= pz1 >> level; z++)
                for (int x = px0 >> level; x <= px1 >> level; x++)
                {
                    TerrainPageKey key = new(level, x, z);
                    if (!_entries.TryGetValue(key, out TerrainPageEntry entry))
                        continue;
                    TerrainBake.CoarseBounds(key, Header, (bx, bz) => _entries.TryGetValue(new TerrainPageKey(level - 1, bx, bz), out TerrainPageEntry below) ? below.Bounds : null, bounds);
                    WriteBoundsSafe(entry.Bounds, bounds);
                }
    }

    private void TightenFinestBoundsLocked(TerrainPageKey finestKey, ReadOnlySpan<ushort> exactBounds)
    {
        WriteBoundsSafe(_entries[finestKey].Bounds, exactBounds);
        Span<ushort> coarse = stackalloc ushort[8];
        int x = finestKey.X, z = finestKey.Z;
        for (int level = 1; level < Levels; level++)
        {
            x >>= 1;
            z >>= 1;
            TerrainPageKey parent = new(level, x, z);
            if (!_entries.TryGetValue(parent, out TerrainPageEntry entry))
                break;
            TerrainBake.CoarseBounds(parent, Header, (bx, bz) => _entries.TryGetValue(new TerrainPageKey(level - 1, bx, bz), out TerrainPageEntry below) ? below.Bounds : null, coarse);
            WriteBoundsSafe(entry.Bounds, coarse);
        }
    }

    private void SaveVirtual(Stream stream)
    {
        SourceState state = _virtual ?? throw new InvalidOperationException("Only a virtual terrain uses virtual package streaming.");
        ITerrainPageSource source = state.Source;
        TerrainPackage.Writer writer = TerrainPackage.Begin(stream, Header);
        ushort[]? below = null;
        for (int level = 0; level < Levels; level++)
        {
            int pagesX = Header.PagesX(level), pagesZ = Header.PagesZ(level);
            ushort[] bounds = new ushort[pagesX * pagesZ * 8];
            TerrainPage?[] row = new TerrainPage?[pagesX];
            for (int pz = 0; pz < pagesZ; pz++)
            {
                int z = pz;
                Parallel.For(0, pagesX, px =>
                {
                    TerrainPageKey key = new(level, px, z);
                    TerrainPage page = SynthesizeSavePage(source, key);
                    row[px] = page;
                    Span<ushort> pageBounds = bounds.AsSpan((z * pagesX + px) * 8, 8);
                    if (below == null)
                        TerrainBake.FinestBounds(page, pageBounds);
                    else
                    {
                        int belowPagesX = Header.PagesX(level - 1);
                        TerrainBake.CoarseBounds(key, Header, (bx, bz) => below.AsSpan((bz * belowPagesX + bx) * 8, 8).ToArray(), pageBounds);
                    }
                });
                for (int px = 0; px < pagesX; px++)
                {
                    if (row[px] is { } page)
                        writer.Add(page, bounds.AsSpan((pz * pagesX + px) * 8, 8));
                    row[px] = null;
                }
            }
            lock (_virtualLock)
            {
                if (ReferenceEquals(_virtual, state))
                    for (int pz = 0; pz < pagesZ; pz++)
                        for (int px = 0; px < pagesX; px++)
                            WriteBoundsSafe(_entries[new TerrainPageKey(level, px, pz)].Bounds, bounds.AsSpan((pz * pagesX + px) * 8, 8));
            }
            below = bounds;
        }
        writer.Finish(Trees);
    }

    private TerrainPage SynthesizeSavePage(ITerrainPageSource source, TerrainPageKey key)
    {
        (ushort[] heights, byte[] normalAo) = SynthesizeHeightsAndNormalAo(source, key, fast: false);
        byte[]? holes = SynthesizeHoles(source, key);
        SynthesizeSurface(source, key, out byte[]? splat, out byte[]? details);
        return new TerrainPage(key, heights, normalAo, splat, holes, details);
    }

    private TerrainExport ExportVirtual()
    {
        SourceState state = _virtual ?? throw new InvalidOperationException("Only a virtual terrain uses virtual export.");
        ITerrainPageSource source = state.Source;
        int width = Header.QuadsX + 1, depth = Header.QuadsZ + 1, samples = width * depth;
        ushort[] heights = new ushort[samples];
        bool[]? holes = null;
        int layers = Header.SplatMaps > 0 ? Header.Layers : 0;
        byte[][] weights = Enumerable.Range(0, layers).Select(_ => new byte[samples]).ToArray();
        byte[][] details = Enumerable.Range(0, Header.Details).Select(_ => new byte[samples]).ToArray();
        (int pagesX, int pagesZ) = PagesAt(0);
        ushort[] pageHeights = new ushort[TerrainPage.Samples];
        for (int pz = 0; pz < pagesZ; pz++)
            for (int px = 0; px < pagesX; px++)
            {
                TerrainPageKey key = new(0, px, pz);
                source.FillHeights(0, px * TerrainPage.Quads - TerrainPage.Apron, pz * TerrainPage.Quads - TerrainPage.Apron, TerrainPage.Size, TerrainPage.Size, pageHeights);
                byte[]? pageHoles = SynthesizeHoles(source, key);
                SynthesizeSurface(source, key, out byte[]? pageSplat, out byte[]? pageDetails);
                for (int z = 0; z <= TerrainPage.Quads; z++)
                    for (int x = 0; x <= TerrainPage.Quads; x++)
                    {
                        int i = px * TerrainPage.Quads + x, j = pz * TerrainPage.Quads + z;
                        if (i >= width || j >= depth)
                            continue;
                        int at = j * width + i, index = TerrainPage.Index(x, z);
                        heights[at] = pageHeights[index];
                        if (pageHoles != null && pageHoles[index] != 0)
                            (holes ??= new bool[samples])[at] = true;
                        for (int l = 0; l < layers; l++)
                            weights[l][at] = pageSplat != null ? pageSplat[TerrainPage.SplatIndex(l, index)] : (l == 0 ? (byte)255 : (byte)0);
                        for (int d = 0; d < details.Length; d++)
                            details[d][at] = pageDetails != null ? pageDetails[TerrainPage.DetailIndex(d, index)] : (byte)0;
                    }
            }
        return new TerrainExport
        {
            Heights = new TerrainHeightmap(width, depth, heights) { Holes = holes },
            Settings = new TerrainImportSettings
            {
                Spacing = Header.Spacing,
                Bottom = Header.Bottom,
                Range = Header.Range,
                SplatMaxSpacing = Header.Spacing * (1 << (Header.SplatLevels - 1)),
                Seed = Header.Seed,
                Layers = weights.Select(w => new TerrainWeightMap(width, depth, w)).ToArray(),
                Details = details.Select(d => new TerrainWeightMap(width, depth, d)).ToArray(),
                Trees = Trees.ToArray(),
            },
        };
    }
}
