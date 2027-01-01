using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>A terrain's edits at one moment, its edited pages, quarter bounds and trees, kept by reference to put back whole.</summary>
public sealed class TerrainState
{
    internal TerrainState(Dictionary<TerrainPageKey, TerrainPage> edited, Dictionary<TerrainPageKey, ushort[]> bounds, TerrainTree[] trees)
    {
        Edited = edited;
        Bounds = bounds;
        Trees = trees;
    }

    internal Dictionary<TerrainPageKey, TerrainPage> Edited { get; }
    internal Dictionary<TerrainPageKey, ushort[]> Bounds { get; }
    internal TerrainTree[] Trees { get; }
}

/// <summary>The finest level of a terrain as the importer takes it, to change what the package cannot and build it again.</summary>
public sealed class TerrainExport
{
    public required TerrainHeightmap Heights { get; init; }
    public required TerrainImportSettings Settings { get; init; }
}

public sealed partial class TerrainData
{
    /// <summary>Writes the package as it stands, edits and trees included, to a seekable stream.</summary>
    public void Save(Stream stream)
    {
        if (_virtual != null)
        {
            SaveVirtual(stream);
            return;
        }
        TerrainPackage.Writer writer = TerrainPackage.Begin(stream, Header);
        foreach (TerrainPageKey key in SortedKeys())
        {
            TerrainPage page = ReadPage(key) ?? throw new InvalidOperationException($"The terrain holds no page {key}.");
            writer.Add(page, _entries[key].Bounds);
        }
        writer.Finish(Trees);
    }

    /// <summary>The edits as they stand, for <see cref="Restore"/>.</summary>
    public TerrainState Capture()
    {
        GuardInPlaceEdit();
        lock (_editLock)
        {
            Dictionary<TerrainPageKey, TerrainPage> edited = [];
            foreach (TerrainPageKey key in _edited.Keys)
                if (_pages.TryGetValue(key, out TerrainPage? page) && page != null)
                    edited[key] = page;
            Dictionary<TerrainPageKey, ushort[]> bounds = _entries.ToDictionary(e => e.Key, e => (ushort[])e.Value.Bounds.Clone());
            return new TerrainState(edited, bounds, CopyTrees());
        }
    }

    /// <summary>Puts the edits back as they were when captured, raising <see cref="Edited"/> for every page that changes.</summary>
    public void Restore(TerrainState state)
    {
        GuardInPlaceEdit();
        TerrainEdited? result = null;
        lock (_editLock)
        {
            HashSet<TerrainPageKey> changed = [with(_edited.Keys)];
            changed.UnionWith(state.Edited.Keys);
            changed.RemoveWhere(key => state.Edited.TryGetValue(key, out TerrainPage? page) && _pages.TryGetValue(key, out TerrainPage? now) && ReferenceEquals(page, now));
            List<TerrainPageArea> areas = [];
            foreach ((TerrainPageKey key, ushort[] bounds) in state.Bounds)
                WriteBoundsAtomic(_entries[key].Bounds, bounds);
            foreach (TerrainPageKey key in changed)
            {
                areas.Add(TerrainPageArea.Whole(key, Differing(key, state.Edited.GetValueOrDefault(key))));
                if (state.Edited.TryGetValue(key, out TerrainPage? page))
                {
                    _edited[key] = 0;
                    _pages[key] = page;
                }
                else
                {
                    _edited.TryRemove(key, out _);
                    _pages.TryRemove(key, out _);
                }
            }
            if (changed.Count > 0)
                result = Region(areas);
        }
        if (result != null)
            Edited?.Invoke(result);
        if (!Trees.SequenceEqual(state.Trees))
            SetTrees(state.Trees);
    }

    /// <summary>The finest level's heights, holes, layer weights and detail densities, one value per sample, and the trees.</summary>
    public TerrainExport Export()
    {
        SourceState? virtualState;
        TerrainTree[] trees;
        lock (_editLock)
        {
            lock (_virtualLock)
                ObjectDisposedException.ThrowIf(_virtualDisposed, this);
            virtualState = _virtual;
            trees = CopyTrees();
        }
        int width = Header.QuadsX + 1, depth = Header.QuadsZ + 1, samples = width * depth;
        ushort[] heights = new ushort[samples];
        bool[]? holes = null;
        int layers = Header.SplatMaps > 0 ? Header.Layers : 0;
        byte[][] weights = Enumerable.Range(0, layers).Select(_ => new byte[samples]).ToArray();
        byte[][] details = Enumerable.Range(0, Header.Details).Select(_ => new byte[samples]).ToArray();
        (int pagesX, int pagesZ) = PagesAt(0);
        ushort[]? scratchHeights = null;
        for (int pz = 0; pz < pagesZ; pz++)
            for (int px = 0; px < pagesX; px++)
            {
                TerrainPageKey key = new(0, px, pz);
                ushort[] pageHeights;
                byte[]? pageHoles, pageSplat, pageDetails;
                if (virtualState != null)
                {
                    pageHeights = scratchHeights ??= new ushort[TerrainPage.Samples];
                    virtualState.Source.FillHeights(0, px * TerrainPage.Quads - TerrainPage.Apron, pz * TerrainPage.Quads - TerrainPage.Apron, TerrainPage.Size, TerrainPage.Size, pageHeights);
                    pageHoles = SynthesizeHoles(virtualState.Source, key);
                    SynthesizeSurface(virtualState.Source, key, out pageSplat, out pageDetails);
                }
                else
                {
                    if (ReadPage(key) is not { } page)
                        continue;
                    (pageHeights, pageHoles, pageSplat, pageDetails) = (page.Heights, page.Holes, page.Splat, page.Details);
                }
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
                Trees = trees,
            },
        };
    }

    private List<TerrainPageKey> SortedKeys()
    {
        List<TerrainPageKey> keys = [with(_entries.Keys)];
        keys.Sort((a, b) => a.Level != b.Level ? a.Level.CompareTo(b.Level) : a.Z != b.Z ? a.Z.CompareTo(b.Z) : a.X.CompareTo(b.X));
        return keys;
    }

    // The layers in which the page as it stands differs from another, every layer where either is only in the package
    private TerrainPageLayers Differing(TerrainPageKey key, TerrainPage? other)
    {
        if (other == null || !_pages.TryGetValue(key, out TerrainPage? page) || page == null)
            return TerrainPageLayers.All;
        TerrainPageLayers layers = TerrainPageLayers.None;
        if (!ReferenceEquals(page.Heights, other.Heights) || !ReferenceEquals(page.NormalAo, other.NormalAo))
            layers |= TerrainPageLayers.Ground;
        if (!ReferenceEquals(page.Splat, other.Splat))
            layers |= TerrainPageLayers.Splat;
        if (!ReferenceEquals(page.Holes, other.Holes))
            layers |= TerrainPageLayers.Holes;
        if (!ReferenceEquals(page.Details, other.Details))
            layers |= TerrainPageLayers.Details;
        return layers;
    }

    // An edit of whole pages, its box the one the finest of them cover
    private TerrainEdited Region(List<TerrainPageArea> areas)
    {
        areas.Sort((a, b) => a.Key.Level != b.Key.Level ? a.Key.Level.CompareTo(b.Key.Level) : a.Key.Z != b.Key.Z ? a.Key.Z.CompareTo(b.Key.Z) : a.Key.X.CompareTo(b.Key.X));
        double minX = double.MaxValue, minZ = double.MaxValue, maxX = double.MinValue, maxZ = double.MinValue;
        foreach (TerrainPageArea area in areas)
        {
            if (area.Key.Level != areas[0].Key.Level)
                break;
            double size = TerrainPage.Quads * SpacingAt(area.Key.Level);
            minX = Math.Min(minX, area.Key.X * size);
            minZ = Math.Min(minZ, area.Key.Z * size);
            maxX = Math.Max(maxX, (area.Key.X + 1) * size);
            maxZ = Math.Max(maxZ, (area.Key.Z + 1) * size);
        }
        Double2 min = new(Position.X + minX, Position.Z + minZ);
        Double2 max = new(Position.X + Math.Min(maxX, SizeX), Position.Z + Math.Min(maxZ, SizeZ));
        return new TerrainEdited(min, max, areas);
    }
}
