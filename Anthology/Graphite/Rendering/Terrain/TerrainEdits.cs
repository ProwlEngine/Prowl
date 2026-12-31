using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

public enum TerrainBrush : byte
{
    /// <summary>Lifts the ground by Strength metres at the middle, lowering it when negative.</summary>
    Raise,

    /// <summary>Pulls the ground toward Height by Strength, 0 to 1.</summary>
    Flatten,

    /// <summary>Pulls each sample toward the average of its neighbours by Strength, 0 to 1.</summary>
    Smooth,

    /// <summary>A bowl Strength metres deep with a raised rim out to half the radius again.</summary>
    Crater,

    /// <summary>Paints the material Layer over the ground by Strength, 0 to 1, fully inside seven tenths of the radius, the other layers giving way.</summary>
    Paint,

    /// <summary>Cuts out the quads whose middles lie in the circle, or with a negative Strength fills them back in.</summary>
    Hole,

    /// <summary>Adds Strength, -1 to 1, to the density of the detail prototype Layer, fully inside seven tenths of the radius.</summary>
    Detail,
}

/// <summary>One edit: a brush over a circle of world x and z, fading to nothing at its edge. Height is Flatten's target, Layer is Paint's layer or Detail's prototype.</summary>
public readonly record struct TerrainEdit(TerrainBrush Brush, Double2 Center, double Radius, double Strength, double Height = 0, int Layer = 0);

/// <summary>What a page keeps for each of its samples.</summary>
[Flags]
public enum TerrainPageLayers : byte
{
    None = 0,

    /// <summary>The heights, normals, occlusion and cavity.</summary>
    Ground = 1,
    Splat = 2,
    Holes = 4,
    Details = 8,
    All = Ground | Splat | Holes | Details,
}

/// <summary>The part of a page an edit changed: its first and last sample along x and z, -1 to 129, and the layers that changed there.</summary>
public readonly record struct TerrainPageArea(TerrainPageKey Key, int X0, int Z0, int X1, int Z1, TerrainPageLayers Layers)
{
    private const int First = -TerrainPage.Apron, Last = TerrainPage.Quads + TerrainPage.Apron;

    public static TerrainPageArea Whole(TerrainPageKey key, TerrainPageLayers layers = TerrainPageLayers.All) => new(key, First, First, Last, Last, layers);

    /// <summary>The smallest area over this and another area of the same page.</summary>
    public TerrainPageArea Union(in TerrainPageArea other) =>
        new(Key, Math.Min(X0, other.X0), Math.Min(Z0, other.Z0), Math.Max(X1, other.X1), Math.Max(Z1, other.Z1), Layers | other.Layers);
}

/// <summary>
/// What an edit changed: the world x and z box over every finest quad whose ground, weights, holes or densities changed,
/// and the changed area of every page of every level it rewrote. Normals and occlusion change beyond the box.
/// </summary>
public sealed record TerrainEdited(Double2 Min, Double2 Max, IReadOnlyList<TerrainPageArea> Areas)
{
    /// <summary>Whether the ground changed in its heights, not only in the normals, occlusion and cavity baked from them.</summary>
    public bool Heights { get; init; } = Areas.Any(area => (area.Layers & TerrainPageLayers.Ground) != 0);

    public IEnumerable<TerrainPageKey> Pages => Areas.Select(area => area.Key);

    /// <summary>Every layer the edit changed somewhere.</summary>
    public TerrainPageLayers Layers { get; } = Areas.Aggregate(TerrainPageLayers.None, (layers, area) => layers | area.Layers);
}

public sealed partial class TerrainData
{
    private readonly ConcurrentDictionary<TerrainPageKey, byte> _edited = new();
    private readonly object _editLock = new();

    // The source's page that each page changed here was made from or has since caught up with. What is still the same as
    // there has no edit of its own.
    private readonly ConcurrentDictionary<TerrainPageKey, TerrainPage> _followed = new();

    // The pages of a derived terrain whose ground is its own, each added once its bounds and page are in place, as queries
    // on other threads go by it for which terrain's bounds to read
    private readonly ConcurrentDictionary<TerrainPageKey, byte> _ownGround = new();

    /// <summary>Raised on the editing thread after each edit, for renderers, placement and physics to refresh.</summary>
    public event Action<TerrainEdited>? Edited;

    /// <summary>
    /// Whether an edit has changed the page, here or in the terrain this one is derived from, so it stays loaded and is
    /// no longer what the package holds.
    /// </summary>
    public bool IsEdited(TerrainPageKey key) => _edited.ContainsKey(key) || _source != null && _source.IsEdited(key);

    /// <summary>
    /// Changes the finest samples under a brush, then every level over them. Height brushes rebuild the heights, the
    /// normals, occlusion and cavity they reach and the quarter bounds, exactly as importing the edited heights would.
    /// Paint, Hole and Detail brushes change the splat weights, holes and detail densities, every level that keeps splat
    /// weights taking the finest sample it stands on, as the importer does. The same edits in the same order give the same bits. Pages are
    /// replaced rather than changed, so queries on other threads see the old page or the new one whole, and only where
    /// something in them changed, sharing the layers that did not.
    /// </summary>
    public TerrainEdited Apply(in TerrainEdit edit)
    {
        GuardInPlaceEdit();
        TerrainEdited result;
        lock (_editLock)
            result = Change(edit);
        return Raise(result);
    }

    /// <summary>
    /// Reads the finest samples of the box from i0, j0 to i1, j1, both ends included, row by row from j0. Samples past
    /// the world's edge read as the edge.
    /// </summary>
    public void ReadHeightRegion(int i0, int j0, int i1, int j1, Span<ushort> destination)
    {
        int width = i1 - i0 + 1, depth = j1 - j0 + 1;
        if (width <= 0 || depth <= 0)
            return;
        if (destination.Length < width * depth)
            throw new ArgumentException($"{width * depth} samples need {width * depth} heights, {destination.Length} were given.", nameof(destination));
        using TerrainGrid grid = new(i0, j0, width, depth);
        Fill(grid, 0);
        grid.Samples.AsSpan(0, width * depth).CopyTo(destination);
    }

    /// <summary>
    /// Replaces the finest samples of the box from i0, j0 to i1, j1, both ends included, given row by row from j0, then
    /// rebuilds every level over them as <see cref="Apply"/> does. Samples past the world's edge are left out. Without
    /// <paramref name="bakeOcclusion"/> the ambient occlusion is a quick estimate, for heights changing every frame, which
    /// <see cref="BakeRegion"/> replaces once they settle.
    /// </summary>
    public TerrainEdited ApplyHeightRegion(int i0, int j0, int i1, int j1, ReadOnlySpan<ushort> heights, bool bakeOcclusion)
    {
        GuardInPlaceEdit();
        Box box = InWorld(i0, j0, i1, j1);
        if (box.IsEmpty)
            return new TerrainEdited(Position.XZ, Position.XZ, []);
        using TerrainGrid grid = new(box.I0, box.J0, box.Width, box.Depth);
        for (int j = box.J0; j <= box.J1; j++)
            heights.Slice((j - j0) * (i1 - i0 + 1) + box.I0 - i0, box.Width).CopyTo(grid.Row(j));

        // The whole box counts as changed, as a derived terrain's coarser levels can be behind where its finest is not
        List<TerrainPageArea> areas = [];
        lock (_editLock)
            RebuildGround(grid, box, bakeOcclusion, areas);
        return Raise(Around(box, areas));
    }

    /// <summary>
    /// Bakes the full ambient occlusion over the box of finest samples from i0, j0 to i1, j1, both ends included, at every
    /// level. The heights stay as they are, and the edit says so.
    /// </summary>
    public TerrainEdited BakeRegion(int i0, int j0, int i1, int j1)
    {
        Box box = InWorld(i0, j0, i1, j1);
        if (box.IsEmpty)
            return new TerrainEdited(Position.XZ, Position.XZ, []);
        if (_virtual != null)
            return BakeVirtualRegion(box);
        List<TerrainPageArea> areas = [];
        lock (_editLock)
            for (int level = 0; level < Levels; level++)
                Rebuild(level, null, box, bakeOcclusion: true, areas);
        return Raise(Around(box, areas) with { Heights = false });
    }

    private TerrainEdited Raise(TerrainEdited edited)
    {
        if (edited.Areas.Count > 0)
            Edited?.Invoke(edited);
        return edited;
    }

    private TerrainEdited Change(in TerrainEdit edit)
    {
        double spacing = Header.Spacing;
        int lastX = Header.QuadsX, lastZ = Header.QuadsZ;
        double reach = edit.Radius * (edit.Brush == TerrainBrush.Crater ? 1.5 : 1.0);
        double cx = edit.Center.X - Position.X, cz = edit.Center.Y - Position.Z;
        Box box = new(
            Math.Max((int)Math.Floor((cx - reach) / spacing), 0), Math.Min((int)Math.Ceiling((cx + reach) / spacing), lastX),
            Math.Max((int)Math.Floor((cz - reach) / spacing), 0), Math.Min((int)Math.Ceiling((cz + reach) / spacing), lastZ));
        List<TerrainPageArea> areas = [];
        if (edit.Radius > 0 && !box.IsEmpty)
            box = edit.Brush >= TerrainBrush.Paint ? ChangeSurface(edit, box, cx, cz, areas) : ChangeGround(edit, box, cx, cz, areas);
        return areas.Count == 0 ? new TerrainEdited(edit.Center, edit.Center, []) : Around(box, areas);
    }

    // An edit over a box of finest samples, out to the quads around it
    private TerrainEdited Around(in Box box, List<TerrainPageArea> areas)
    {
        double spacing = Header.Spacing;
        int lastX = Header.QuadsX, lastZ = Header.QuadsZ;
        Double2 min = new(Position.X + Math.Max(box.I0 - 1, 0) * spacing, Position.Z + Math.Max(box.J0 - 1, 0) * spacing);
        Double2 max = new(Position.X + Math.Min(box.I1 + 1, lastX) * spacing, Position.Z + Math.Min(box.J1 + 1, lastZ) * spacing);
        return new TerrainEdited(min, max, areas);
    }

    // Samples from the first to the last along x and z, both included
    private readonly record struct Box(int I0, int I1, int J0, int J1)
    {
        public bool IsEmpty => I0 > I1 || J0 > J1;
        public int Width => I1 - I0 + 1;
        public int Depth => J1 - J0 + 1;
    }

    private Box InWorld(int i0, int j0, int i1, int j1) => new(Math.Max(i0, 0), Math.Min(i1, Header.QuadsX), Math.Max(j0, 0), Math.Min(j1, Header.QuadsZ));

    // The samples of a level standing on finest samples of a box, those past the world's edge standing on the edge
    private Box OnLevel(in Box box, int level)
    {
        (int pagesX, int pagesZ) = PagesAt(level);
        int round = (1 << level) - 1;
        return new Box(
            box.I0 == 0 ? -TerrainPage.Apron : (box.I0 + round) >> level, box.I1 == Header.QuadsX ? pagesX * TerrainPage.Quads + TerrainPage.Apron : box.I1 >> level,
            box.J0 == 0 ? -TerrainPage.Apron : (box.J0 + round) >> level, box.J1 == Header.QuadsZ ? pagesZ * TerrainPage.Quads + TerrainPage.Apron : box.J1 >> level);
    }

    private Box Halo(in Box on, int level, int reach)
    {
        (int pagesX, int pagesZ) = PagesAt(level);
        return new Box(
            Math.Max(on.I0 - reach, -TerrainPage.Apron), Math.Min(on.I1 + reach, pagesX * TerrainPage.Quads + TerrainPage.Apron),
            Math.Max(on.J0 - reach, -TerrainPage.Apron), Math.Min(on.J1 + reach, pagesZ * TerrainPage.Quads + TerrainPage.Apron));
    }

    // A level's pages holding any sample of a box, aprons included, each with the part of the box in it as the page's own samples
    private List<(TerrainPageKey Key, Box Part)> PagesUnder(Box box, int level)
    {
        const int Quads = TerrainPage.Quads, Apron = TerrainPage.Apron;
        (int pagesX, int pagesZ) = PagesAt(level);
        List<(TerrainPageKey, Box)> pages = [];
        for (int pz = Math.Max((box.J0 - Apron - 1) / Quads - 1, 0); pz < pagesZ && pz * Quads - Apron <= box.J1; pz++)
            for (int px = Math.Max((box.I0 - Apron - 1) / Quads - 1, 0); px < pagesX && px * Quads - Apron <= box.I1; px++)
            {
                Box part = new(Math.Max(box.I0 - px * Quads, -Apron), Math.Min(box.I1 - px * Quads, Quads + Apron), Math.Max(box.J0 - pz * Quads, -Apron), Math.Min(box.J1 - pz * Quads, Quads + Apron));
                TerrainPageKey key = new(level, px, pz);
                if (!part.IsEmpty && _entries.ContainsKey(key))
                    pages.Add((key, part));
            }
        return pages;
    }

    private void Publish(TerrainPage before, TerrainPage page)
    {
        if (_source != null && !_edited.ContainsKey(page.Key))
            _followed[page.Key] = before;
        _edited[page.Key] = 0;
        _pages[page.Key] = page;
    }

    // Puts a page's new ground in place with its quarter bounds. On a derived terrain the heights, what is baked from them
    // and the bounds become its own together, as following the source takes all of them or none.
    private void PublishGround(TerrainPage before, ushort[]? heights, byte[]? normalAo, ReadOnlySpan<ushort> bounds)
    {
        bool shared = SharesGround(before.Key);
        bounds.CopyTo(_entries[before.Key].Bounds);
        if (shared)
            heights ??= (ushort[])before.Heights.Clone();
        Publish(before, before.With(heights, normalAo));
        if (shared)
            _ownGround[before.Key] = 0;
    }

    // Applies a height brush, returning the box of finest samples it changed
    private Box ChangeGround(TerrainEdit edit, Box box, double cx, double cz, List<TerrainPageArea> areas)
    {
        double spacing = Header.Spacing, unit = Header.Range / 65535.0, bottom = Header.Bottom + Position.Y;
        using TerrainGrid old = new(box.I0 - 1, box.J0 - 1, box.Width + 2, box.Depth + 2);
        Fill(old, 0);
        using TerrainGrid after = new(box.I0, box.J0, box.Width, box.Depth);
        TerrainBake.Rows(box.Depth, box.Width, z =>
        {
            int j = box.J0 + z;
            Span<ushort> row = after.Row(j);
            ReadOnlySpan<ushort> above = old.Row(j - 1), here = old.Row(j), below = old.Row(j + 1);
            double dz = j * spacing - cz;
            for (int x = 0; x < row.Length; x++)
            {
                double metres = bottom + here[x + 1] * unit;
                double dx = (box.I0 + x) * spacing - cx;
                double d = Math.Sqrt(dx * dx + dz * dz) / edit.Radius;
                double around = 0;
                if (edit.Brush == TerrainBrush.Smooth)
                {
                    int sum = above[x] + above[x + 1] + above[x + 2] + here[x] + here[x + 1] + here[x + 2] + below[x] + below[x + 1] + below[x + 2];
                    around = bottom + sum / 9.0 * unit;
                }
                row[x] = (ushort)Math.Clamp(Math.Round((Brush(edit, metres, d, around) - bottom) / unit), 0, 65535);
            }
        });

        Box changed = new(int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        for (int j = box.J0; j <= box.J1; j++)
            if (Differing<ushort>(old.Row(j).Slice(1, box.Width), after.Row(j), out int first, out int last))
                changed = new Box(Math.Min(changed.I0, box.I0 + first), Math.Max(changed.I1, box.I0 + last), Math.Min(changed.J0, j), j);
        if (!changed.IsEmpty)
            RebuildGround(after, changed, bakeOcclusion: true, areas);
        return changed;
    }

    // Puts finest samples in place over a box, with every level and the quarter bounds over them
    private void RebuildGround(in TerrainGrid finest, in Box box, bool bakeOcclusion, List<TerrainPageArea> areas)
    {
        for (int level = 0; level < Levels; level++)
            Rebuild(level, finest, box, bakeOcclusion, areas);
        Bound(box);
    }

    // Where two rows first and last differ, false when they do not
    private static bool Differing<T>(ReadOnlySpan<T> a, ReadOnlySpan<T> b, out int first, out int last) where T : IEquatable<T>
    {
        first = a.CommonPrefixLength(b);
        last = a.Length - 1;
        if (first == a.Length)
            return false;
        while (a[last].Equals(b[last]))
            last--;
        return true;
    }

    private static double Brush(in TerrainEdit edit, double metres, double d, double around)
    {
        double fade = d < 1 ? (1 - d * d) * (1 - d * d) : 0;
        switch (edit.Brush)
        {
            case TerrainBrush.Raise:
                return metres + edit.Strength * fade;
            case TerrainBrush.Flatten:
                return metres + (edit.Height - metres) * Math.Clamp(edit.Strength, 0, 1) * fade;
            case TerrainBrush.Smooth:
                return metres + (around - metres) * Math.Clamp(edit.Strength, 0, 1) * fade;
            default:
                double bowl = d < 1 ? 1 - d * d : 0;
                double u = (d - 0.75) / 0.75;
                double rim = u > 0 && u < 1 ? u * (1 - u) : 0;
                return metres - edit.Strength * bowl + edit.Strength * rim;
        }
    }

    // Applies a surface brush to every level that keeps its layer, each sample taking what the finest one it stands on does
    private Box ChangeSurface(TerrainEdit edit, Box box, double cx, double cz, List<TerrainPageArea> areas)
    {
        if (edit.Brush == TerrainBrush.Paint && (Header.SplatMaps == 0 || (uint)edit.Layer >= (uint)Header.Layers) ||
            edit.Brush == TerrainBrush.Detail && (uint)edit.Layer >= (uint)Header.Details)
            return box;
        int levels = edit.Brush == TerrainBrush.Detail ? 1 : Math.Min(Header.SplatLevels, Levels);
        for (int level = 0; level < levels; level++)
        {
            Box on = OnLevel(box, level);
            if (on.IsEmpty)
                continue;
            List<(TerrainPageKey Key, Box Part)> pages = PagesUnder(on, level);
            TerrainPageArea?[] changed = new TerrainPageArea?[pages.Count];
            TerrainBake.Rows(pages.Count, on.Width * on.Depth / Math.Max(pages.Count, 1), i => changed[i] = PaintPage(pages[i].Key, pages[i].Part, edit, cx, cz));
            foreach (TerrainPageArea? area in changed)
                if (area != null)
                    areas.Add(area.Value);
        }
        return box;
    }

    // Applies a surface brush to a part of a page, returning the area it changed, null for none
    private TerrainPageArea? PaintPage(TerrainPageKey key, Box part, in TerrainEdit edit, double cx, double cz)
    {
        TerrainPage page = GetPage(key)!;
        TerrainPageLayers layers = edit.Brush switch
        {
            TerrainBrush.Paint => TerrainPageLayers.Splat,
            TerrainBrush.Hole => TerrainPageLayers.Holes,
            _ => TerrainPageLayers.Details,
        };
        byte[] old = ValuesOf(page, layers) ?? Copy(layers, null);
        double middle = edit.Brush == TerrainBrush.Hole ? 0.5 : 0.0, spacing = Header.Spacing;
        int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
        byte[]? values = null;
        Box changed = new(int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        for (int z = part.J0; z <= part.J1; z++)
        {
            double dz = (Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ) + middle) * spacing - cz;
            for (int x = part.I0; x <= part.I1; x++)
            {
                double dx = (Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX) + middle) * spacing - cx;
                double d = Math.Sqrt(dx * dx + dz * dz) / edit.Radius;
                if (d >= 1 || !Paint(old, ref values, TerrainPage.Index(x, z), edit, Soft(d) * edit.Strength))
                    continue;
                changed = new Box(Math.Min(changed.I0, x), Math.Max(changed.I1, x), Math.Min(changed.J0, z), z);
            }
        }
        if (values == null)
            return null;
        Publish(page, edit.Brush switch
        {
            TerrainBrush.Paint => page.With(splat: values),
            TerrainBrush.Hole => page.With(holes: values),
            _ => page.With(details: values),
        });
        return new TerrainPageArea(key, changed.I0, changed.J0, changed.I1, changed.J1, layers);
    }

    // The weights a page without any stands for
    private byte[] FirstLayerOnly()
    {
        byte[] weights = new byte[TerrainPage.Samples * 4 * Header.SplatMaps];
        for (int i = 0; i < TerrainPage.Samples; i++)
            weights[i * 4] = 255;
        return weights;
    }

    // Full inside seven tenths of the radius, easing to nothing at its edge
    private static double Soft(double d)
    {
        if (d >= 1)
            return 0;
        double t = Math.Clamp((1 - d) / 0.3, 0, 1);
        return t * t * (3 - 2 * t);
    }

    // Applies a surface brush to one sample of a page's old values, true when it changed, copying them for the first that
    // does. Paint mixes the layer in by the amount, every other layer giving way in proportion, so the weights still add to 1.
    private bool Paint(byte[] old, ref byte[]? values, int index, in TerrainEdit edit, double amount)
    {
        switch (edit.Brush)
        {
            case TerrainBrush.Hole:
                return edit.Strength != 0 && Set(old, ref values, index, edit.Strength > 0 ? (byte)1 : (byte)0);
            case TerrainBrush.Detail:
                int density = At(TerrainPageLayers.Details, edit.Layer, index);
                return Set(old, ref values, density, (byte)Math.Clamp((int)Math.Round(old[density] + amount * 255), 0, 255));
            default:
                double a = Math.Clamp(amount, 0, 1);
                bool differs = false;
                for (int layer = 0; a > 0 && layer < Header.Layers; layer++)
                {
                    int at = At(TerrainPageLayers.Splat, layer, index);
                    double weight = old[at] / 255.0 * (1 - a) + (layer == edit.Layer ? a : 0);
                    differs |= Set(old, ref values, at, (byte)Math.Round(weight * 255));
                }
                return differs;
        }
    }

    private static bool Set(byte[] old, ref byte[]? values, int index, byte value)
    {
        if (old[index] == value)
            return false;
        values ??= (byte[])old.Clone();
        values[index] = value;
        return true;
    }

    // Reads a box of a level's samples from its pages, held at the world's edge
    private void Fill(in TerrainGrid grid, int level)
    {
        const int Quads = TerrainPage.Quads;
        (int pagesX, int pagesZ) = PagesAt(level);
        int lastX = pagesX * Quads, lastZ = pagesZ * Quads;
        for (int px = Math.Clamp(grid.X / Quads, 0, pagesX - 1); px < pagesX && (px * Quads < grid.X + grid.Width || px == 0); px++)
        {
            // The columns the page fills: its own, and past the world's edge those its edge sample is held over
            int from = px == 0 ? grid.X : Math.Max(px * Quads, grid.X);
            int to = px == pagesX - 1 ? grid.X + grid.Width : Math.Min((px + 1) * Quads, grid.X + grid.Width);
            int inside = Math.Clamp(from, 0, lastX + 1), end = Math.Clamp(to, 0, lastX + 1);
            ushort[]? pageHeights = null;
            int heldZ = -1;
            for (int j = grid.Z; j < grid.Z + grid.Depth; j++)
            {
                int z = Math.Clamp(j, 0, lastZ), pz = Math.Min(z / Quads, pagesZ - 1);
                if (pageHeights == null || heldZ != pz)
                {
                    if (!TryGetLayers(new TerrainPageKey(level, px, pz), needSurface: false, needPage: false, out PageLayers pageLayers))
                        continue;
                    pageHeights = pageLayers.Heights;
                    heldZ = pz;
                }
                ReadOnlySpan<ushort> heights = pageHeights.AsSpan(TerrainPage.Index(0, z - pz * Quads), Quads + 1);
                Span<ushort> row = grid.Row(j)[(from - grid.X)..(to - grid.X)];
                if (inside > from)
                    row[..Math.Min(inside - from, row.Length)].Fill(heights[0]);
                if (end > inside)
                    heights[(inside - px * Quads)..(end - px * Quads)].CopyTo(row[(inside - from)..]);
                if (to > end)
                    row[Math.Max(end - from, 0)..].Fill(heights[Quads]);
            }
        }
    }

    // A level's samples over the changed finest box: heights taken from the finest samples they stand on, then every
    // sample whose normal, occlusion or cavity reads one of them baked again, aprons included. Without finest samples the
    // level keeps the heights it has.
    private void Rebuild(int level, TerrainGrid? finest, in Box changed, bool bakeOcclusion, List<TerrainPageArea> areas)
    {
        Box on = OnLevel(changed, level);
        if (on.IsEmpty)
            return;
        int reach = bakeOcclusion ? TerrainBake.Reach : TerrainBake.FastReach;
        Box baked = Halo(on, level, reach);
        using TerrainGrid grid = new(baked.I0 - reach, baked.J0 - reach, baked.Width + 2 * reach, baked.Depth + 2 * reach);
        Fill(grid, level);
        if (finest is { } samples)
        {
            int x0 = changed.I0 == 0 ? grid.X : on.I0, x1 = changed.I1 == Header.QuadsX ? grid.X + grid.Width - 1 : on.I1;
            int z0 = changed.J0 == 0 ? grid.Z : on.J0, z1 = changed.J1 == Header.QuadsZ ? grid.Z + grid.Depth - 1 : on.J1;
            for (int z = z0; z <= z1; z++)
            {
                Span<ushort> row = grid.Row(z);
                ReadOnlySpan<ushort> from = samples.Row(Math.Clamp(z << level, 0, Header.QuadsZ));
                for (int x = x0; x <= x1; x++)
                    row[x - grid.X] = from[Math.Clamp(x << level, 0, Header.QuadsX) - samples.X];
            }
        }

        byte[] normalAo = ArrayPool<byte>.Shared.Rent(baked.Width * baked.Depth * 4);
        if (bakeOcclusion)
            TerrainBake.Box(grid, baked.I0, baked.J0, baked.Width, baked.Depth, SpacingAt(level), Header.Range / 65535.0, normalAo);
        else
            TerrainBake.BoxFast(grid, baked.I0, baked.J0, baked.Width, baked.Depth, SpacingAt(level), Header.Range / 65535.0, normalAo);
        foreach ((TerrainPageKey key, Box part) in PagesUnder(baked, level))
            if (Replace(key, part, grid, baked, normalAo) is { } area)
                areas.Add(area);
        ArrayPool<byte>.Shared.Return(normalAo);
    }

    // Puts a part of a page's baked samples in place, returning the area that differs, null when the page stays as it was
    private TerrainPageArea? Replace(TerrainPageKey key, in Box part, in TerrainGrid grid, in Box baked, byte[] normalAo)
    {
        TerrainPage page = GetPage(key)!;
        int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
        ushort[]? heights = null;
        byte[]? normals = null;
        Box changed = new(int.MaxValue, int.MinValue, int.MaxValue, int.MinValue);
        for (int z = part.J0; z <= part.J1; z++)
        {
            int to = TerrainPage.Index(part.I0, z);
            ReadOnlySpan<ushort> height = grid.Row(oz + z).Slice(ox + part.I0 - grid.X, part.Width);
            ReadOnlySpan<byte> normal = normalAo.AsSpan(((oz + z - baked.J0) * baked.Width + ox + part.I0 - baked.I0) * 4, part.Width * 4);
            if (Differing(page.Heights.AsSpan(to, part.Width), height, out int first, out int last))
            {
                height.CopyTo((heights ??= (ushort[])page.Heights.Clone()).AsSpan(to));
                changed = new Box(Math.Min(changed.I0, part.I0 + first), Math.Max(changed.I1, part.I0 + last), Math.Min(changed.J0, z), z);
            }
            if (Differing(page.NormalAo.AsSpan(to * 4, part.Width * 4), normal, out first, out last))
            {
                normal.CopyTo((normals ??= (byte[])page.NormalAo.Clone()).AsSpan(to * 4));
                changed = new Box(Math.Min(changed.I0, part.I0 + first / 4), Math.Max(changed.I1, part.I0 + last / 4), Math.Min(changed.J0, z), z);
            }
        }
        if (changed.IsEmpty)
            return null;
        TryGetEntry(key, out TerrainPageEntry entry);
        PublishGround(page, heights, normals, entry.Bounds);
        return new TerrainPageArea(key, changed.I0, changed.J0, changed.I1, changed.J1, TerrainPageLayers.Ground);
    }

    // Rewrites the quarter bounds over a box of finest samples, the finest pages' from their samples and each coarser one's from the pages below
    private void Bound(in Box box)
    {
        const int Quads = TerrainPage.Quads;
        (int pagesX, int pagesZ) = PagesAt(0);
        int px0 = Math.Max((box.I0 + Quads - 1) / Quads - 1, 0), px1 = Math.Min(box.I1 / Quads, pagesX - 1);
        int pz0 = Math.Max((box.J0 + Quads - 1) / Quads - 1, 0), pz1 = Math.Min(box.J1 / Quads, pagesZ - 1);
        Span<ushort> bounds = stackalloc ushort[8];
        for (int level = 0; level < Levels; level++)
            for (int z = pz0 >> level; z <= pz1 >> level; z++)
                for (int x = px0 >> level; x <= px1 >> level; x++)
                {
                    TerrainPageKey key = new(level, x, z);
                    if (!TryGetEntry(key, out TerrainPageEntry current) || GetPage(key) is not { } page)
                        continue;
                    if (level == 0)
                        TerrainBake.FinestBounds(page, bounds);
                    else
                        TerrainBake.CoarseBounds(key, Header, (bx, bz) => TryGetEntry(new TerrainPageKey(key.Level - 1, bx, bz), out TerrainPageEntry below) ? below.Bounds : [], bounds);
                    if (bounds.SequenceEqual(current.Bounds))
                        continue;
                    // Bounds can change with finer samples than any the page holds
                    if (SharesGround(key))
                        PublishGround(page, null, null, bounds);
                    else
                        bounds.CopyTo(_entries[key].Bounds);
                }
    }
}
