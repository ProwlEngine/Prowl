using System;
using System.Collections.Generic;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

public sealed partial class TerrainData
{
    /// <summary>
    /// Reads the finest layer weights of the box from i0, j0 to i1, j1, both ends included, row by row from j0, the
    /// header's Layers of a sample beside each other. A page without weights reads as all layer 0, and samples past the
    /// world's edge as the edge.
    /// </summary>
    public void ReadSplatRegion(int i0, int j0, int i1, int j1, Span<byte> destination) =>
        ReadRegion(TerrainPageLayers.Splat, i0, j0, i1, j1, destination);

    /// <summary>
    /// Reads the finest holes of the box from i0, j0 to i1, j1, both ends included, row by row from j0: 1 where the quad
    /// whose lowest corner the sample is is cut out, else 0. Samples past the world's edge read as the edge.
    /// </summary>
    public void ReadHoleRegion(int i0, int j0, int i1, int j1, Span<byte> destination) =>
        ReadRegion(TerrainPageLayers.Holes, i0, j0, i1, j1, destination);

    /// <summary>
    /// Reads the detail densities of the box from i0, j0 to i1, j1, both ends included, row by row from j0, the header's
    /// Details of a sample beside each other. Samples past the world's edge read as the edge.
    /// </summary>
    public void ReadDetailRegion(int i0, int j0, int i1, int j1, Span<byte> destination) =>
        ReadRegion(TerrainPageLayers.Details, i0, j0, i1, j1, destination);

    /// <summary>
    /// Replaces the finest layer weights, holes and detail densities of the box from i0, j0 to i1, j1, both ends included,
    /// laid out as <see cref="ReadSplatRegion"/>, <see cref="ReadHoleRegion"/> and <see cref="ReadDetailRegion"/> give
    /// them, then every coarser level that keeps them. An empty span leaves its channel alone, and samples past the
    /// world's edge are left out. Pages where nothing changes stay as they are, and without any there is no edit.
    /// </summary>
    public TerrainEdited ApplySurfaceRegion(int i0, int j0, int i1, int j1, ReadOnlySpan<byte> splats, ReadOnlySpan<byte> holes, ReadOnlySpan<byte> details)
    {
        GuardInPlaceEdit();
        int width = i1 - i0 + 1, samples = Math.Max(width, 0) * Math.Max(j1 - j0 + 1, 0);
        if (!splats.IsEmpty)
            CheckRegion(TerrainPageLayers.Splat, samples, splats.Length);
        if (!holes.IsEmpty)
            CheckRegion(TerrainPageLayers.Holes, samples, holes.Length);
        if (!details.IsEmpty)
            CheckRegion(TerrainPageLayers.Details, samples, details.Length);
        // A terrain of one layer keeps no weights
        if (Header.SplatMaps == 0)
            splats = [];

        // Coarser levels keep no details, and weights and holes only up to a point
        Box box = InWorld(i0, j0, i1, j1);
        int levels = box.IsEmpty ? 0 : splats.IsEmpty && holes.IsEmpty ? 1 : Math.Min(Header.SplatLevels, Levels);
        List<TerrainPageArea> areas = [];
        lock (_editLock)
            for (int level = 0; level < levels; level++)
            {
                Box on = OnLevel(box, level);
                if (on.IsEmpty)
                    continue;
                foreach ((TerrainPageKey key, Box part) in PagesUnder(on, level))
                {
                    TerrainPage page = Held(key);
                    TerrainPageArea? changed = null;
                    byte[]? weights = Write(page, part, TerrainPageLayers.Splat, i0, j0, width, splats, ref changed);
                    byte[]? cut = Write(page, part, TerrainPageLayers.Holes, i0, j0, width, holes, ref changed);
                    byte[]? densities = Write(page, part, TerrainPageLayers.Details, i0, j0, width, level == 0 ? details : [], ref changed);
                    if (changed == null)
                        continue;
                    Publish(page, page.With(splat: weights, holes: cut, details: densities));
                    areas.Add(changed.Value);
                }
            }
        if (areas.Count == 0)
            return new TerrainEdited(Position.XZ, Position.XZ, []);

        // Only around what changed, as a region is often larger
        Box around = new(int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        foreach (TerrainPageArea area in areas)
        {
            int level = area.Key.Level, ox = area.Key.X * TerrainPage.Quads, oz = area.Key.Z * TerrainPage.Quads;
            around = new Box(
                Math.Min(around.I0, (ox + area.X0) << level), Math.Max(around.I1, (ox + area.X1) << level),
                Math.Min(around.J0, (oz + area.Z0) << level), Math.Max(around.J1, (oz + area.Z1) << level));
        }
        return Raise(Around(around, areas));
    }

    private void ReadRegion(TerrainPageLayers channel, int i0, int j0, int i1, int j1, Span<byte> destination)
    {
        int width = i1 - i0 + 1, layers = CheckRegion(channel, Math.Max(width, 0) * Math.Max(j1 - j0 + 1, 0), destination.Length);
        (int pagesX, int pagesZ) = PagesAt(0);
        for (int y = j0; y <= j1; y++)
        {
            int j = Math.Clamp(y, 0, Header.QuadsZ), pz = Math.Min(j / TerrainPage.Quads, pagesZ - 1), held = -1;
            byte[]? values = null;
            for (int x = i0; x <= i1; x++)
            {
                int i = Math.Clamp(x, 0, Header.QuadsX), px = Math.Min(i / TerrainPage.Quads, pagesX - 1);
                if (px != held)
                    (held, values) = (px, ChannelValues(new TerrainPageKey(0, px, pz), channel));
                int index = TerrainPage.Index(i - px * TerrainPage.Quads, j - pz * TerrainPage.Quads), to = ((y - j0) * width + x - i0) * layers;
                for (int layer = 0; layer < layers; layer++)
                    destination[to + layer] = values != null ? values[At(channel, layer, index)] : Blank(channel, layer);
            }
        }
    }

    // The values a region holds for each sample, throwing when it has too few for its samples
    private int CheckRegion(TerrainPageLayers channel, int samples, int length)
    {
        int layers = channel == TerrainPageLayers.Splat ? Header.Layers : LayersOf(channel);
        if (length < samples * layers)
            throw new ArgumentException($"{samples} samples need {samples * layers} {channel} values, {length} were given.");
        return layers;
    }

    // A page's values for a channel with a region's put over a part of it, each sample taking what the finest one it
    // stands on does, null where all stay as they are. The region's first sample is i0, j0 and it is so many wide.
    private byte[]? Write(TerrainPage page, in Box part, TerrainPageLayers channel, int i0, int j0, int width, ReadOnlySpan<byte> given, ref TerrainPageArea? changed)
    {
        if (given.IsEmpty)
            return null;
        TerrainPageKey key = page.Key;
        byte[]? old = ValuesOf(page, channel), values = null;
        int layers = channel == TerrainPageLayers.Splat ? Header.Layers : LayersOf(channel), ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
        for (int z = part.J0; z <= part.J1; z++)
        {
            int row = (Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ) - j0) * width - i0;
            for (int x = part.I0; x <= part.I1; x++)
            {
                int from = (row + Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX)) * layers, index = TerrainPage.Index(x, z);
                bool differs = false;
                for (int layer = 0; layer < layers; layer++)
                {
                    int at = At(channel, layer, index);
                    if (given[from + layer] == (old != null ? old[at] : Blank(channel, layer)))
                        continue;
                    (values ??= Copy(channel, old))[at] = given[from + layer];
                    differs = true;
                }
                if (!differs)
                    continue;
                TerrainPageArea sample = new(key, x, z, x, z, channel);
                changed = changed?.Union(sample) ?? sample;
            }
        }
        return values;
    }

    private TerrainPage Held(TerrainPageKey key) => GetPage(key) ?? throw new InvalidOperationException($"The terrain holds no page {key}.");

    private byte[]? ChannelValues(TerrainPageKey key, TerrainPageLayers channel)
    {
        if (_virtual == null)
            return ValuesOf(Held(key), channel);
        if (channel == TerrainPageLayers.Holes)
            return TryGetGeometry(key, needSplat: false, out _, out byte[]? holes, out _) ? holes : throw new InvalidOperationException($"The terrain holds no page {key}.");
        if (!TryGetSurface(key, out _, out _, out byte[]? splat, out byte[]? details))
            throw new InvalidOperationException($"The terrain holds no page {key}.");
        return channel == TerrainPageLayers.Splat ? splat : details;
    }

    private static byte[]? ValuesOf(TerrainPage page, TerrainPageLayers channel) => channel switch
    {
        TerrainPageLayers.Splat => page.Splat,
        TerrainPageLayers.Holes => page.Holes,
        _ => page.Details,
    };

    // How many values a page keeps for each sample
    private int LayersOf(TerrainPageLayers channel) => channel switch
    {
        TerrainPageLayers.Splat => Header.SplatMaps * 4,
        TerrainPageLayers.Holes => 1,
        _ => Header.Details,
    };

    // Where a page keeps a layer of a sample, see TerrainPage.Splat and TerrainPage.Details
    private static int At(TerrainPageLayers channel, int layer, int index) =>
        channel == TerrainPageLayers.Splat ? TerrainPage.SplatIndex(layer, index) : TerrainPage.DetailIndex(layer, index);

    // What a layer is on a page that does not keep the channel
    private static byte Blank(TerrainPageLayers channel, int layer) => channel == TerrainPageLayers.Splat && layer == 0 ? (byte)255 : (byte)0;

    private byte[] Copy(TerrainPageLayers channel, byte[]? values) =>
        values != null ? (byte[])values.Clone() : channel == TerrainPageLayers.Splat ? FirstLayerOnly() : new byte[LayersOf(channel) * TerrainPage.Samples];

    // A channel of a page changed here once the source's page went from before to now: the source's wherever the page still
    // was as before. A sample's layer weights stay together, as they add up to a whole.
    private byte[]? Follow(TerrainPageLayers channel, TerrainPage own, TerrainPage before, TerrainPage now)
    {
        byte[]? mine = ValuesOf(own, channel), old = ValuesOf(before, channel), next = ValuesOf(now, channel);
        if (mine == null || ReferenceEquals(mine, old))
            return next;
        if (ReferenceEquals(old, next))
            return mine;
        bool together = channel == TerrainPageLayers.Splat;
        int layers = together ? LayersOf(channel) : 1, count = mine.Length / layers;
        old ??= Copy(channel, null);
        next ??= Copy(channel, null);
        byte[] merged = (byte[])mine.Clone();
        for (int index = 0; index < count; index++)
        {
            bool changed = false;
            for (int layer = 0; layer < layers; layer++)
                changed |= mine[At(channel, layer, index)] != old[At(channel, layer, index)];
            for (int layer = 0; !changed && layer < layers; layer++)
                merged[At(channel, layer, index)] = next[At(channel, layer, index)];
        }
        return merged;
    }
}
