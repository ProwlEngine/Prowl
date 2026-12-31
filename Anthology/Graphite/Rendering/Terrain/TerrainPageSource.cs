using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Graphite.Rendering;

/// <summary>A finest-sample box and the page layers invalidated over it in one virtual terrain update.</summary>
public readonly record struct TerrainDirtyRegion(int I0, int J0, int I1, int J1, TerrainPageLayers Layers);

/// <summary>
/// Supplies a terrain's pages, height bounds and trees on demand at any level of detail, without a pre-built package
/// stream. Every method other than <see cref="GetTrees"/> may be called concurrently from worker threads.
/// </summary>
public interface ITerrainPageSource
{
    /// <summary>The world dimensions, level counts, splat map count and detail prototype count. Must stay immutable for the source's lifetime.</summary>
    TerrainHeader Header { get; }

    /// <summary>
    /// Conservative lowest and highest 16-bit height samples under one quarter of a page, 0 to 3 for -x -z, +x -z,
    /// -x +z, +x +z. Returns false when unknown, leaving the full height range until finest pages tighten it.
    /// </summary>
    bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max);

    /// <summary>
    /// Fills a row-major rectangle of height samples at a level from (x0, z0), where sample (x, z) stands on finest
    /// sample (x &lt;&lt; level, z &lt;&lt; level) clamped to the world's edges. Coordinates may be negative or extend past
    /// the terrain's quads (for example, occlusion halos) and must clamp to edge samples.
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
    public long Version;
    public bool FastOcclusion;
    public bool Unbaked;
    public VirtualPageEntry? Cached;
}

/// <summary>Synthesized layers cached for one virtual page, replaced when cached layers or occlusion change.</summary>
internal sealed class VirtualPageEntry
{
    public required ushort[] Heights { get; init; }
    public byte[]? Holes { get; init; }
    public byte[]? NormalAo { get; init; }
    public byte[]? Splat { get; init; }
    public byte[]? Details { get; init; }
    public bool SurfaceReady { get; init; }
    public TerrainPage? Page { get; init; }
    public bool FullOcclusion { get; init; }
    public long Stamp;
}

public sealed partial class TerrainData
{
    /// <summary>Default maximum number of CPU-cached pages kept by a virtual terrain.</summary>
    public const int DefaultCacheCapacity = 256;

    internal readonly record struct PageLayers(ushort[] Heights, byte[]? Holes, byte[]? Splat, byte[]? Details, byte[]? NormalAo)
    {
        public byte[]? Of(TerrainPageLayers channel) => channel switch
        {
            TerrainPageLayers.Splat => Splat,
            TerrainPageLayers.Holes => Holes,
            _ => Details,
        };
    }

    private sealed record SourceState(ITerrainPageSource Source);

    private volatile SourceState? _virtual;
    private readonly object _virtualLock = new();
    private readonly List<TerrainPageKey> _cachedVirtual = [];
    private int _cacheCapacity;
    private int _interestCapacity;
    private long _cacheClock = 1;
    private bool _virtualDisposed;

    private TerrainData(ITerrainPageSource source, int cacheCapacity)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(cacheCapacity, 1);
        TerrainHeader header = source.Header ?? throw new ArgumentException("A terrain page source must provide a header.", nameof(source));
        ValidateHeader(header);

        Header = header;
        _cacheCapacity = cacheCapacity;
        _virtual = new SourceState(source);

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
                    _entries[key] = new TerrainPageEntry { Bounds = new ushort[8], Offsets = [], Lengths = [], Virtual = slot };
                }
        }
        Box all = new(0, header.QuadsX, 0, header.QuadsZ);
        ushort[] initialBounds = ReadFinestBounds(source, all, out int px0, out int px1, out int pz0, out int pz1);
        CommitVirtualBounds(initialBounds, px0, px1, pz0, pz1);
        _trees = [.. source.GetTrees()];
    }

    private static void ValidateHeader(TerrainHeader header)
    {
        if (header.QuadsX < 1 || header.QuadsZ < 1 || !double.IsFinite(header.Spacing) || header.Spacing <= 0 ||
            !double.IsFinite(header.Bottom) || !double.IsFinite(header.Range) || header.Range < 0)
            throw new ArgumentException("The terrain header dimensions, spacing and height range must be finite and valid.", nameof(header));
        if (header.Levels != TerrainHeader.LevelsFor(header.QuadsX, header.QuadsZ) || header.SplatLevels < 1 || header.SplatLevels > header.Levels)
            throw new ArgumentException("The terrain header level counts are out of range.", nameof(header));
        if (header.SplatMaps < 0 || header.SplatMaps > TerrainLayers.MaxLayers / 4 || header.Details < 0)
            throw new ArgumentException("The terrain header splat map or detail count is out of range.", nameof(header));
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
    /// Replaces the active <see cref="ITerrainPageSource"/> and invalidates a box of finest samples from (i0, j0) to
    /// (i1, j1), both ends included. Without <paramref name="bakeOcclusion"/>, refreshed pages estimate occlusion until
    /// <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited SetSource(ITerrainPageSource source, int i0, int j0, int i1, int j1, TerrainPageLayers layers, bool bakeOcclusion, bool treesChanged) =>
        SetSource(source, [new TerrainDirtyRegion(i0, j0, i1, j1, layers)], bakeOcclusion, treesChanged);

    /// <summary>
    /// Atomically replaces the active <see cref="ITerrainPageSource"/> and invalidates every dirty region, raising one
    /// merged <see cref="Edited"/> event. Without <paramref name="bakeOcclusion"/>, refreshed pages estimate occlusion
    /// until <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited SetSource(ITerrainPageSource source, ReadOnlySpan<TerrainDirtyRegion> regions, bool bakeOcclusion, bool treesChanged)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (_virtual == null)
            throw new InvalidOperationException("Only a virtual terrain has a page source.");
        if (source.Header != Header)
            throw new ArgumentException("The new page source must match the terrain's header.", nameof(source));

        List<PreparedDirtyRegion>? prepared = PrepareDirtyRegions(source, regions);
        IReadOnlyList<TerrainTree>? nextTrees = treesChanged ? source.GetTrees() : null;

        List<TerrainPageArea> areas = [];
        Box union = default;
        lock (_editLock)
        {
            lock (_virtualLock)
            {
                ObjectDisposedException.ThrowIf(_virtualDisposed, this);
                _virtual = new SourceState(source);
                if (prepared != null)
                    ApplyDirtyRegionsLocked(prepared, bakeOcclusion, areas, out union);
            }
            if (nextTrees != null)
            {
                lock (_trees)
                {
                    _trees.Clear();
                    _trees.AddRange(nextTrees);
                }
            }
        }
        TerrainEdited result = areas.Count == 0 ? new TerrainEdited(Position.XZ, Position.XZ, []) : Raise(Around(union, areas));
        if (treesChanged)
            TreesChanged?.Invoke();
        return result;
    }

    /// <summary>
    /// Invalidates cached pages and refreshes bounds over a box of finest samples from (i0, j0) to (i1, j1), both ends
    /// included, raising <see cref="Edited"/> for affected page areas. Without <paramref name="bakeOcclusion"/>,
    /// refreshed pages estimate occlusion until <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited InvalidateRegion(int i0, int j0, int i1, int j1, TerrainPageLayers layers, bool bakeOcclusion) =>
        InvalidateRegions([new TerrainDirtyRegion(i0, j0, i1, j1, layers)], bakeOcclusion);

    /// <summary>
    /// Atomically invalidates cached pages and refreshes bounds across multiple dirty regions, raising one merged
    /// <see cref="Edited"/> event. Without <paramref name="bakeOcclusion"/>, refreshed pages estimate occlusion until
    /// <see cref="BakeRegion"/> upgrades them.
    /// </summary>
    public TerrainEdited InvalidateRegions(ReadOnlySpan<TerrainDirtyRegion> regions, bool bakeOcclusion)
    {
        List<TerrainPageArea> areas = [];
        Box union = default;
        lock (_editLock)
        {
            SourceState current = _virtual ?? throw new InvalidOperationException("Only a virtual terrain supports region invalidation.");
            lock (_virtualLock)
                ObjectDisposedException.ThrowIf(_virtualDisposed, this);
            List<PreparedDirtyRegion>? prepared = PrepareDirtyRegions(current.Source, regions);
            if (prepared != null)
                lock (_virtualLock)
                {
                    ObjectDisposedException.ThrowIf(_virtualDisposed, this);
                    ApplyDirtyRegionsLocked(prepared, bakeOcclusion, areas, out union);
                }
        }
        return areas.Count == 0 ? new TerrainEdited(Position.XZ, Position.XZ, []) : Raise(Around(union, areas));
    }

    private readonly record struct PreparedDirtyRegion(Box Box, TerrainPageLayers Layers, ushort[]? NextBounds, int Px0, int Px1, int Pz0, int Pz1);

    private List<PreparedDirtyRegion>? PrepareDirtyRegions(ITerrainPageSource source, ReadOnlySpan<TerrainDirtyRegion> regions)
    {
        List<PreparedDirtyRegion>? prepared = null;
        foreach (ref readonly TerrainDirtyRegion region in regions)
        {
            if (region.Layers == TerrainPageLayers.None)
                continue;
            Box box = InWorld(region.I0, region.J0, region.I1, region.J1);
            if (box.IsEmpty)
                continue;
            ushort[]? nextBounds = null;
            int px0 = 0, px1 = -1, pz0 = 0, pz1 = -1;
            if ((region.Layers & TerrainPageLayers.Ground) != 0)
                nextBounds = ReadFinestBounds(source, box, out px0, out px1, out pz0, out pz1);
            (prepared ??= []).Add(new PreparedDirtyRegion(box, region.Layers, nextBounds, px0, px1, pz0, pz1));
        }
        return prepared;
    }

    private void ApplyDirtyRegionsLocked(List<PreparedDirtyRegion> prepared, bool bakeOcclusion, List<TerrainPageArea> areas, out Box union)
    {
        union = new Box(int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        Dictionary<TerrainPageKey, TerrainPageArea> merged = [];
        foreach (PreparedDirtyRegion item in prepared)
        {
            union = new Box(Math.Min(union.I0, item.Box.I0), Math.Max(union.I1, item.Box.I1), Math.Min(union.J0, item.Box.J0), Math.Max(union.J1, item.Box.J1));
            InvalidateVirtualLocked(item.Box, item.Layers, bakeOcclusion, item.NextBounds, item.Px0, item.Px1, item.Pz0, item.Pz1, merged);
        }
        areas.AddRange(merged.Values);
    }

    private void InvalidateVirtualLocked(in Box box, TerrainPageLayers layers, bool bakeOcclusion, ushort[]? nextBounds, int px0, int px1, int pz0, int pz1, Dictionary<TerrainPageKey, TerrainPageArea> merged)
    {
        if ((layers & TerrainPageLayers.Ground) != 0)
        {
            for (int level = 0; level < Levels; level++)
            {
                Box on = OnLevel(box, level);
                if (on.IsEmpty)
                    continue;
                Box fullHalo = Halo(on, level, TerrainBake.Reach);
                Box activeHalo = bakeOcclusion ? fullHalo : Halo(on, level, TerrainBake.FastReach);
                foreach ((TerrainPageKey key, Box _) in PagesUnder(fullHalo, level))
                {
                    if (_entries[key].Virtual is not { } slot)
                        continue;
                    int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
                    Box active = new(
                        Math.Max(activeHalo.I0 - ox, -TerrainPage.Apron), Math.Min(activeHalo.I1 - ox, TerrainPage.Quads + TerrainPage.Apron),
                        Math.Max(activeHalo.J0 - oz, -TerrainPage.Apron), Math.Min(activeHalo.J1 - oz, TerrainPage.Quads + TerrainPage.Apron));
                    if (!bakeOcclusion && active.IsEmpty)
                    {
                        Volatile.Write(ref slot.Unbaked, true);
                        continue;
                    }
                    bool wasUnbaked = bakeOcclusion && (slot.Unbaked || slot.FastOcclusion);
                    if (bakeOcclusion)
                    {
                        Volatile.Write(ref slot.FastOcclusion, false);
                        Volatile.Write(ref slot.Unbaked, false);
                    }
                    else
                    {
                        Volatile.Write(ref slot.Unbaked, true);
                        Volatile.Write(ref slot.FastOcclusion, true);
                    }
                    EvictSlotLocked(key, slot);
                    Interlocked.Increment(ref slot.Version);
                    MergeArea(merged, wasUnbaked
                        ? TerrainPageArea.Whole(key, TerrainPageLayers.Ground)
                        : new TerrainPageArea(key, active.I0, active.J0, active.I1, active.J1, TerrainPageLayers.Ground));
                }
            }
            if (nextBounds != null)
                CommitVirtualBounds(nextBounds, px0, px1, pz0, pz1);
        }

        TerrainPageLayers surfaceLayers = layers & (TerrainPageLayers.All & ~TerrainPageLayers.Ground);
        if (Header.SplatMaps == 0)
            surfaceLayers &= ~TerrainPageLayers.Splat;
        if (Header.Details == 0)
            surfaceLayers &= ~TerrainPageLayers.Details;
        if (surfaceLayers != TerrainPageLayers.None)
        {
            bool holesChanged = (surfaceLayers & TerrainPageLayers.Holes) != 0;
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
                    if (holesChanged)
                        EvictSlotLocked(key, slot);
                    else if (slot.Cached is { } cached && (cached.SurfaceReady || cached.Page != null))
                        Volatile.Write(ref slot.Cached, new VirtualPageEntry
                        {
                            Heights = cached.Heights,
                            Holes = cached.Holes,
                            NormalAo = cached.NormalAo,
                            FullOcclusion = cached.FullOcclusion,
                            Stamp = Volatile.Read(ref cached.Stamp),
                        });
                    Interlocked.Increment(ref slot.Version);
                    MergeArea(merged, new TerrainPageArea(key, part.I0, part.J0, part.I1, part.J1, atLevel));
                }
            }
        }
    }

    private TerrainEdited BakeVirtualRegion(in Box box)
    {
        List<TerrainPageArea> areas = [];
        lock (_editLock)
            lock (_virtualLock)
            {
                ObjectDisposedException.ThrowIf(_virtualDisposed, this);
                for (int level = 0; level < Levels; level++)
                {
                    Box on = OnLevel(box, level);
                    if (on.IsEmpty)
                        continue;
                    foreach ((TerrainPageKey key, Box _) in PagesUnder(Halo(on, level, TerrainBake.Reach), level))
                    {
                        if (_entries[key].Virtual is not { } slot || !slot.Unbaked && !slot.FastOcclusion)
                            continue;
                        Volatile.Write(ref slot.FastOcclusion, false);
                        Volatile.Write(ref slot.Unbaked, false);
                        if (slot.Cached is { NormalAo: not null } cached)
                            Volatile.Write(ref slot.Cached, new VirtualPageEntry
                            {
                                Heights = cached.Heights,
                                Holes = cached.Holes,
                                Splat = cached.Splat,
                                Details = cached.Details,
                                SurfaceReady = cached.SurfaceReady,
                                Stamp = Volatile.Read(ref cached.Stamp),
                            });
                        Interlocked.Increment(ref slot.Version);
                        areas.Add(TerrainPageArea.Whole(key, TerrainPageLayers.Ground));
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
            _virtualDisposed = true;
            for (int i = _cachedVirtual.Count - 1; i >= 0; i--)
                EvictAtLocked(i);
        }
    }

    private Task SetVirtualInterest(HashSet<TerrainPageKey> wanted)
    {
        lock (_virtualLock)
        {
            if (_virtualDisposed)
                return Task.CompletedTask;
            _interestCapacity = wanted.Count;
            long now = Interlocked.Increment(ref _cacheClock);
            for (int i = _cachedVirtual.Count - 1; i >= 0; i--)
            {
                TerrainPageKey key = _cachedVirtual[i];
                if (wanted.Contains(key))
                {
                    if (_entries[key].Virtual?.Cached is { } kept)
                        Volatile.Write(ref kept.Stamp, now);
                    continue;
                }
                if (key.Level == 0)
                    EvictAtLocked(i);
            }
            TrimCacheLocked();
        }
        return Task.WhenAll(wanted.Where(key => !IsVirtualLoaded(key)).Select(key => Task.Run(() =>
        {
            GetVirtualEntry(key, needSurface: false, needNormalAo: false, needPage: false, cache: true);
        })));
    }

    private void EvictAtLocked(int index)
    {
        TerrainPageKey key = _cachedVirtual[index];
        if (_entries.TryGetValue(key, out TerrainPageEntry entry) && entry.Virtual is { } slot)
            Volatile.Write(ref slot.Cached, null);
        _cachedVirtual[index] = _cachedVirtual[^1];
        _cachedVirtual.RemoveAt(_cachedVirtual.Count - 1);
    }

    private void EvictSlotLocked(TerrainPageKey key, VirtualPageSlot slot)
    {
        if (slot.Cached == null)
            return;
        int index = _cachedVirtual.IndexOf(key);
        if (index >= 0)
            EvictAtLocked(index);
        else
            Volatile.Write(ref slot.Cached, null);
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
            EvictAtLocked(oldestIndex);
        }
    }

    private TerrainPage? GetVirtualPage(TerrainPageKey key, bool cache) =>
        GetVirtualEntry(key, needSurface: true, needNormalAo: true, needPage: true, cache)?.Page;

    internal bool TryGetLayers(TerrainPageKey key, bool needSurface, bool needNormalAo, out PageLayers layers)
    {
        if (_virtual != null)
        {
            if (GetVirtualEntry(key, needSurface, needNormalAo, needPage: false, cache: true) is { } entry)
            {
                layers = new PageLayers(entry.Heights, entry.Holes, entry.Splat, entry.Details, entry.NormalAo);
                return true;
            }
            layers = default;
            return false;
        }
        if (GetPage(key) is { } page)
        {
            layers = new PageLayers(page.Heights, page.Holes, page.Splat, page.Details, page.NormalAo);
            return true;
        }
        layers = default;
        return false;
    }

    private static bool Satisfies([NotNullWhen(true)] VirtualPageEntry? entry, bool needSurface, bool needNormalAo, bool needPage, bool fast) =>
        entry != null
        && (!needSurface && !needPage || entry.SurfaceReady)
        && (!needNormalAo && !needPage || entry.NormalAo != null && (entry.FullOcclusion || fast))
        && (!needPage || entry.Page != null);

    private VirtualPageEntry? GetVirtualEntry(TerrainPageKey key, bool needSurface, bool needNormalAo, bool needPage, bool cache)
    {
        if (Volatile.Read(ref _virtualDisposed))
            return null;
        if (!_entries.TryGetValue(key, out TerrainPageEntry pageEntry) || pageEntry.Virtual is not { } slot)
            return null;

        VirtualPageEntry? hit = Volatile.Read(ref slot.Cached);
        if (Satisfies(hit, needSurface, needNormalAo, needPage, Volatile.Read(ref slot.FastOcclusion)))
        {
            Touch(hit);
            return hit;
        }

        SourceState? state;
        long version;
        bool fast;
        VirtualPageEntry? existing;
        lock (_virtualLock)
        {
            if (_virtualDisposed)
                return null;
            state = _virtual;
            if (state == null)
                return null;
            version = slot.Version;
            fast = slot.FastOcclusion;
            existing = slot.Cached;
            if (Satisfies(existing, needSurface, needNormalAo, needPage, fast))
            {
                Touch(existing);
                return existing;
            }
        }

        bool wantNormalAo = needNormalAo || needPage;
        bool existingNormalAoOk = existing?.NormalAo != null && (existing.FullOcclusion || fast);
        bool synthesizeNormalAo = wantNormalAo && !existingNormalAoOk;

        ushort[] heights;
        byte[]? holes;
        byte[]? normalAo = existing?.NormalAo;
        bool fullOcclusion = existing is { FullOcclusion: true };
        if (existing != null)
        {
            heights = existing.Heights;
            holes = existing.Holes;
            if (synthesizeNormalAo)
            {
                normalAo = SynthesizeNormalAo(state.Source, key, fast, null);
                fullOcclusion = !fast;
            }
        }
        else if (synthesizeNormalAo)
        {
            heights = new ushort[TerrainPage.Samples];
            normalAo = SynthesizeNormalAo(state.Source, key, fast, heights);
            fullOcclusion = !fast;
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

        TerrainPage? page = existing?.Page != null && !synthesizeNormalAo
            ? existing.Page
            : surfaceReady && normalAo != null ? new TerrainPage(key, heights, normalAo, splat, holes, details) : null;
        VirtualPageEntry built = new()
        {
            Heights = heights,
            Holes = holes,
            NormalAo = normalAo,
            Splat = splat,
            Details = details,
            SurfaceReady = surfaceReady,
            Page = page,
            FullOcclusion = fullOcclusion,
        };

        Span<ushort> finestBounds = stackalloc ushort[8];
        if (key.Level == 0 && existing == null)
            TerrainBake.FinestBounds(heights, finestBounds);

        lock (_virtualLock)
        {
            if (!_virtualDisposed && slot.Version == version && ReferenceEquals(_virtual, state))
            {
                if (key.Level == 0 && existing == null)
                    TightenFinestBoundsLocked(key, finestBounds);
                if (cache)
                    StoreCachedLocked(key, slot, MergeEntries(key, slot.Cached, built));
            }
        }
        return built;
    }

    // Combines two entries synthesized for the same slot version while keeping Page aligned with the cached layer arrays
    private static VirtualPageEntry MergeEntries(TerrainPageKey key, VirtualPageEntry? current, VirtualPageEntry incoming)
    {
        if (current == null)
            return incoming;
        bool takeIncomingSurface = incoming.SurfaceReady && !current.SurfaceReady;
        bool takeIncomingNormalAo = incoming.NormalAo != null && (current.NormalAo == null || incoming.FullOcclusion && !current.FullOcclusion);
        if (!takeIncomingSurface && !takeIncomingNormalAo)
            return current;
        if (incoming.Page != null && takeIncomingSurface && takeIncomingNormalAo)
            return incoming;

        ushort[] heights = current.Heights;
        byte[]? holes = current.Holes;
        bool surfaceReady = current.SurfaceReady || takeIncomingSurface;
        byte[]? splat = takeIncomingSurface ? incoming.Splat : current.Splat;
        byte[]? details = takeIncomingSurface ? incoming.Details : current.Details;
        byte[]? normalAo = takeIncomingNormalAo ? incoming.NormalAo : current.NormalAo;
        bool fullOcclusion = takeIncomingNormalAo ? incoming.FullOcclusion : current.FullOcclusion;
        TerrainPage? page = surfaceReady && normalAo != null ? new TerrainPage(key, heights, normalAo, splat, holes, details) : null;
        return new VirtualPageEntry
        {
            Heights = heights,
            Holes = holes,
            NormalAo = normalAo,
            Splat = splat,
            Details = details,
            SurfaceReady = surfaceReady,
            Page = page,
            FullOcclusion = fullOcclusion,
        };
    }

    private byte[] SynthesizeNormalAo(ITerrainPageSource source, TerrainPageKey key, bool fast, ushort[]? copyHeightsInto)
    {
        int reach = fast ? TerrainBake.FastReach : TerrainBake.Reach;
        int x0 = key.X * TerrainPage.Quads - TerrainPage.Apron, z0 = key.Z * TerrainPage.Quads - TerrainPage.Apron;
        int gridWidth = TerrainPage.Size + 2 * reach;
        using TerrainGrid grid = new(x0 - reach, z0 - reach, gridWidth, gridWidth);
        source.FillHeights(key.Level, grid.X, grid.Z, grid.Width, grid.Depth, grid.Samples.AsSpan(0, grid.Width * grid.Depth));

        if (copyHeightsInto != null)
            for (int z = 0; z < TerrainPage.Size; z++)
                grid.Row(z0 + z).Slice(reach, TerrainPage.Size).CopyTo(copyHeightsInto.AsSpan(z * TerrainPage.Size, TerrainPage.Size));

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

    private static void WriteBoundsAtomic(ushort[] target, ReadOnlySpan<ushort> next)
    {
        for (int q = 0; q < 4; q++)
            TerrainPageEntry.WriteQuarter(target, q, next[q * 2], next[q * 2 + 1]);
    }

    private void PageRange(in Box box, out int px0, out int px1, out int pz0, out int pz1)
    {
        const int Quads = TerrainPage.Quads;
        (int pagesX, int pagesZ) = PagesAt(0);
        px0 = Math.Max((box.I0 + Quads - 1) / Quads - 1, 0);
        px1 = Math.Min(box.I1 / Quads, pagesX - 1);
        pz0 = Math.Max((box.J0 + Quads - 1) / Quads - 1, 0);
        pz1 = Math.Min(box.J1 / Quads, pagesZ - 1);
    }

    private ushort[] ReadFinestBounds(ITerrainPageSource source, in Box box, out int px0, out int px1, out int pz0, out int pz1)
    {
        PageRange(box, out px0, out px1, out pz0, out pz1);
        int width = Math.Max(px1 - px0 + 1, 0), depth = Math.Max(pz1 - pz0 + 1, 0);
        ushort[] result = new ushort[width * depth * 8];
        for (int pz = pz0; pz <= pz1; pz++)
            for (int px = px0; px <= px1; px++)
            {
                TerrainPageKey key = new(0, px, pz);
                int baseIndex = ((pz - pz0) * width + px - px0) * 8;
                for (int q = 0; q < 4; q++)
                {
                    if (!source.TryGetQuarterBounds(key, q, out ushort min, out ushort max))
                        (min, max) = (0, ushort.MaxValue);
                    result[baseIndex + q * 2] = Math.Min(min, max);
                    result[baseIndex + q * 2 + 1] = Math.Max(min, max);
                }
            }
        return result;
    }

    private void CommitVirtualBounds(ushort[] finestBounds, int px0, int px1, int pz0, int pz1)
    {
        int width = px1 - px0 + 1;
        for (int pz = pz0; pz <= pz1; pz++)
            for (int px = px0; px <= px1; px++)
            {
                int baseIndex = ((pz - pz0) * width + px - px0) * 8;
                WriteBoundsAtomic(_entries[new TerrainPageKey(0, px, pz)].Bounds, finestBounds.AsSpan(baseIndex, 8));
            }
        RollUpCoarseBoundsLocked(px0, px1, pz0, pz1);
    }

    private void RollUpCoarseBoundsLocked(int px0, int px1, int pz0, int pz1)
    {
        Span<ushort> bounds = stackalloc ushort[8];
        for (int level = 1; level < Levels; level++)
            for (int z = pz0 >> level; z <= pz1 >> level; z++)
                for (int x = px0 >> level; x <= px1 >> level; x++)
                {
                    TerrainPageKey key = new(level, x, z);
                    if (!_entries.TryGetValue(key, out TerrainPageEntry entry))
                        continue;
                    TerrainBake.CoarseBounds(key, Header, (bx, bz) => _entries.TryGetValue(new TerrainPageKey(level - 1, bx, bz), out TerrainPageEntry below) ? below.Bounds : [], bounds);
                    WriteBoundsAtomic(entry.Bounds, bounds);
                }
    }

    private void TightenFinestBoundsLocked(TerrainPageKey finestKey, ReadOnlySpan<ushort> exactBounds)
    {
        WriteBoundsAtomic(_entries[finestKey].Bounds, exactBounds);
        RollUpCoarseBoundsLocked(finestKey.X, finestKey.X, finestKey.Z, finestKey.Z);
    }

    private void SaveVirtual(Stream stream)
    {
        SourceState state;
        TerrainTree[] trees;
        int finestX = Header.PagesX(0), finestZ = Header.PagesZ(0);
        long[] finestVersions = new long[finestX * finestZ];
        lock (_editLock)
        {
            lock (_virtualLock)
            {
                ObjectDisposedException.ThrowIf(_virtualDisposed, this);
                state = _virtual ?? throw new InvalidOperationException("Only a virtual terrain uses virtual package streaming.");
                for (int pz = 0; pz < finestZ; pz++)
                    for (int px = 0; px < finestX; px++)
                        finestVersions[pz * finestX + px] = _entries[new TerrainPageKey(0, px, pz)].Virtual?.Version ?? 0;
            }
            trees = CopyTrees();
        }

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
                        TerrainBake.CoarseBounds(key, Header, (bx, bz) => below.AsSpan((bz * belowPagesX + bx) * 8, 8), pageBounds);
                    }
                });
                for (int px = 0; px < pagesX; px++)
                {
                    if (row[px] is { } page)
                        writer.Add(page, bounds.AsSpan((pz * pagesX + px) * 8, 8));
                    row[px] = null;
                }
            }
            if (level == 0)
            {
                lock (_virtualLock)
                {
                    if (!_virtualDisposed && ReferenceEquals(_virtual, state))
                    {
                        bool anyTightened = false;
                        for (int pz = 0; pz < pagesZ; pz++)
                            for (int px = 0; px < pagesX; px++)
                            {
                                TerrainPageKey key = new(0, px, pz);
                                if (_entries[key].Virtual is { } slot && slot.Version == finestVersions[pz * pagesX + px])
                                {
                                    WriteBoundsAtomic(_entries[key].Bounds, bounds.AsSpan((pz * pagesX + px) * 8, 8));
                                    anyTightened = true;
                                }
                            }
                        if (anyTightened)
                            RollUpCoarseBoundsLocked(0, pagesX - 1, 0, pagesZ - 1);
                    }
                }
            }
            below = bounds;
        }
        writer.Finish(trees);
    }

    private TerrainPage SynthesizeSavePage(ITerrainPageSource source, TerrainPageKey key)
    {
        ushort[] heights = new ushort[TerrainPage.Samples];
        byte[] normalAo = SynthesizeNormalAo(source, key, fast: false, heights);
        byte[]? holes = SynthesizeHoles(source, key);
        SynthesizeSurface(source, key, out byte[]? splat, out byte[]? details);
        return new TerrainPage(key, heights, normalAo, splat, holes, details);
    }
}
