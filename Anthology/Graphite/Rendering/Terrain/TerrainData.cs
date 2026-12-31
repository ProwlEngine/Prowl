using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>Where a ray met the terrain.</summary>
public readonly record struct TerrainHit(Double3 Position, Float3 Normal, double Distance);

/// <summary>A collision triangle of the finest level in world space, its corners counter clockwise seen from above, and its quad's strongest layer.</summary>
public readonly record struct TerrainTriangle(Double3 A, Double3 B, Double3 C, int Layer);

/// <summary>
/// A terrain package's pages and the queries over them, with no GPU types so a server can use it. Pages load on first
/// use and stay until <see cref="Unload"/>. Heights between samples follow <see cref="TerrainTriangles"/>, so every
/// query agrees with what the renderer draws at the finest level. Safe to query from several threads.
/// </summary>
public sealed partial class TerrainData : IDisposable
{
    private readonly Stream? _stream;
    private readonly TerrainData? _source;
    private readonly object _streamLock = new();
    private readonly Dictionary<TerrainPageKey, TerrainPageEntry> _entries;
    private readonly ConcurrentDictionary<TerrainPageKey, TerrainPage?> _pages = new();
    private readonly List<TerrainTree> _trees;

    private TerrainData(Stream stream)
    {
        _stream = stream;
        (Header, _entries, _trees) = TerrainPackage.ReadDirectory(stream);
    }

    private TerrainData(TerrainData source)
    {
        _source = source;
        Header = source.Header;
        Position = source.Position;
        _entries = source._entries.ToDictionary(e => e.Key, e => new TerrainPageEntry
        {
            Bounds = (ushort[])e.Value.Bounds.Clone(),
            Offsets = e.Value.Offsets,
            Lengths = e.Value.Lengths,
        });
        _trees = [.. source.Trees];
    }

    /// <summary>
    /// A terrain showing another's pages until an edit here changes them, leaving the source as it is. Pages untouched
    /// here follow the source live, while its trees are taken as they stand. The source does not know of it, so pass its
    /// edits on through <see cref="NotifySourceEdited"/>.
    /// </summary>
    public static TerrainData CreateDerived(TerrainData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new TerrainData(source);
    }

    /// <summary>
    /// Follows an edit of the terrain this one is derived from, raising <see cref="Edited"/> for it, its box moved to where
    /// this one stands. A page changed here takes the source's splat weights, holes and details at every sample not changed
    /// here, and its heights where only its surface was. Over the edit's box, write again whatever this terrain makes of its
    /// source: heights with <see cref="ApplyHeightRegion"/>, the rest with <see cref="ApplySurfaceRegion"/>.
    /// </summary>
    public void NotifySourceEdited(TerrainEdited edited)
    {
        if (_source == null || edited.Areas.Count == 0)
            return;
        lock (_editLock)
            foreach (TerrainPageKey key in edited.Pages)
                Follow(key);
        Double2 shift = Position.XZ - _source.Position.XZ;
        Edited?.Invoke(shift == Double2.Zero ? edited : edited with { Min = edited.Min + shift, Max = edited.Max + shift });
    }

    // Catches a page changed here up with the source's. A page's arrays never change once it is in place, so both
    // terrains can hold the same ones.
    private void Follow(TerrainPageKey key)
    {
        if (!_edited.ContainsKey(key) || !_followed.TryGetValue(key, out TerrainPage? before) || GetPage(key) is not { } own || _source?.GetPage(key) is not { } now)
            return;
        bool heights = !SharesGround(key);
        _pages[key] = new TerrainPage(key, heights ? own.Heights : now.Heights, heights ? own.NormalAo : now.NormalAo,
            Follow(TerrainPageLayers.Splat, own, before, now), Follow(TerrainPageLayers.Holes, own, before, now), Follow(TerrainPageLayers.Details, own, before, now));
        _followed[key] = now;
    }

    // Whether the page's ground is that of the terrain this one is derived from, bounds included, whatever lies on it here
    private bool SharesGround(TerrainPageKey key) => _source != null && !_ownGround.ContainsKey(key);

    /// <summary>Opens a package file, keeping it open to read pages from.</summary>
    public static TerrainData Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess));

    /// <summary>Reads a package from a seekable stream positioned at its start, which the terrain then owns.</summary>
    public static TerrainData Load(Stream stream) => new(stream);

    public TerrainHeader Header { get; }

    /// <summary>The world position of the finest sample at x 0 and z 0, and the height every sample is lifted by.</summary>
    public Double3 Position { get; set; }

    public int Levels => Header.Levels;
    public double SizeX => Header.QuadsX * Header.Spacing;
    public double SizeZ => Header.QuadsZ * Header.Spacing;

    public double SpacingAt(int level) => Header.Spacing * (1 << level);
    public (int X, int Z) PagesAt(int level) => (Header.PagesX(level), Header.PagesZ(level));

    /// <summary>The trees the package holds and edits since, see <see cref="SetTrees"/>.</summary>
    public IReadOnlyList<TerrainTree> Trees
    {
        get
        {
            lock (_trees)
                return _trees.ToArray();
        }
    }

    /// <summary>Raised on the editing thread after the trees change.</summary>
    public event Action? TreesChanged;

    /// <summary>Replaces every tree.</summary>
    public void SetTrees(IEnumerable<TerrainTree> trees)
    {
        lock (_trees)
        {
            _trees.Clear();
            _trees.AddRange(trees);
        }
        TreesChanged?.Invoke();
    }

    public void AddTree(in TerrainTree tree)
    {
        lock (_trees)
            _trees.Add(tree);
        TreesChanged?.Invoke();
    }

    public void AddTrees(IEnumerable<TerrainTree> trees)
    {
        lock (_trees)
            _trees.AddRange(trees);
        TreesChanged?.Invoke();
    }

    /// <summary>Removes the trees whose base lies within a radius of a world x and z, returning how many.</summary>
    public int RemoveTrees(Double2 center, double radius)
    {
        int removed;
        lock (_trees)
            removed = _trees.RemoveAll(t =>
            {
                double dx = Position.X + t.Position.X - center.X, dz = Position.Z + t.Position.Z - center.Y;
                return dx * dx + dz * dz <= radius * radius;
            });
        if (removed > 0)
            TreesChanged?.Invoke();
        return removed;
    }

    /// <summary>The page, loading it if needed, or null where the package has none.</summary>
    public TerrainPage? GetPage(TerrainPageKey key)
    {
        if (_virtual != null)
            return GetVirtualPage(key, cache: true, forceFullOcclusion: false);
        if (_pages.TryGetValue(key, out TerrainPage? page))
            return page;
        return _source != null ? _source.GetPage(key) : _pages.GetOrAdd(key, Read);
    }

    /// <summary>Lets go of a loaded page, unless an edit changed it.</summary>
    public void Unload(TerrainPageKey key)
    {
        if (_virtual != null)
        {
            UnloadVirtual(key);
            return;
        }
        if (!_edited.ContainsKey(key))
            _pages.TryRemove(key, out _);
    }

    public bool IsLoaded(TerrainPageKey key)
    {
        if (_virtual != null)
            return IsVirtualLoaded(key);
        if (_pages.TryGetValue(key, out TerrainPage? page) && page != null)
            return true;
        return _source != null && _source.IsLoaded(key);
    }

    /// <summary>
    /// Keeps the finest pages within a radius of the points loaded, for physics and queries around players and vehicles,
    /// and lets go of the finest pages outside it. Loads in the background, the task finishing once every page is in.
    /// Pages a query needs outside the window still load on demand.
    /// </summary>
    public Task SetInterest(IReadOnlyList<Double3> points, double radius)
    {
        HashSet<TerrainPageKey> wanted = [];
        double size = TerrainPage.Quads * Header.Spacing;
        (int pagesX, int pagesZ) = PagesAt(0);
        foreach (Double3 point in points)
        {
            double x = point.X - Position.X, z = point.Z - Position.Z;
            int x0 = Math.Max((int)Math.Floor((x - radius) / size), 0), x1 = Math.Min((int)Math.Floor((x + radius) / size), pagesX - 1);
            int z0 = Math.Max((int)Math.Floor((z - radius) / size), 0), z1 = Math.Min((int)Math.Floor((z + radius) / size), pagesZ - 1);
            for (int pz = z0; pz <= z1; pz++)
                for (int px = x0; px <= x1; px++)
                {
                    double dx = Math.Max(Math.Max(px * size - x, x - (px + 1) * size), 0);
                    double dz = Math.Max(Math.Max(pz * size - z, z - (pz + 1) * size), 0);
                    if (dx * dx + dz * dz <= radius * radius && _entries.ContainsKey(new TerrainPageKey(0, px, pz)))
                        wanted.Add(new TerrainPageKey(0, px, pz));
                }
        }
        if (_virtual != null)
            return SetVirtualInterest(wanted);
        foreach (TerrainPageKey key in _pages.Keys)
        {
            if (key.Level == 0 && !wanted.Contains(key))
                Unload(key);
        }
        return Task.WhenAll(wanted.Where(key => !IsLoaded(key)).Select(key => Task.Run(() => GetPage(key))));
    }

    /// <summary>
    /// Adds the finest level's triangles of every quad whose square overlaps the box in x and z and whose corners reach
    /// into it in y, leaving out holes. They follow <see cref="TerrainTriangles"/>, so they are the ground the renderer
    /// draws up close and the queries answer for.
    /// </summary>
    public void GetTriangles(Double3 min, Double3 max, List<TerrainTriangle> triangles)
    {
        double spacing = Header.Spacing;
        int cx0 = Math.Max((int)Math.Floor((min.X - Position.X) / spacing), 0), cx1 = Math.Min((int)Math.Ceiling((max.X - Position.X) / spacing) - 1, Header.QuadsX - 1);
        int cz0 = Math.Max((int)Math.Floor((min.Z - Position.Z) / spacing), 0), cz1 = Math.Min((int)Math.Ceiling((max.Z - Position.Z) / spacing) - 1, Header.QuadsZ - 1);
        bool needSplat = Header.SplatMaps > 0;
        for (int cz = cz0; cz <= cz1; cz++)
        {
            for (int cx = cx0; cx <= cx1; cx++)
            {
                int px = cx / TerrainPage.Quads, pz = cz / TerrainPage.Quads;
                if (!TryGetGeometry(new TerrainPageKey(0, px, pz), needSplat, out ushort[] heights, out byte[]? holes, out byte[]? splat))
                    continue;
                int lx = cx - px * TerrainPage.Quads, lz = cz - pz * TerrainPage.Quads;
                int index = TerrainPage.Index(lx, lz);
                if (holes != null && holes[index] != 0)
                    continue;
                double h00 = Metres(heights[TerrainPage.Index(lx, lz)]), h10 = Metres(heights[TerrainPage.Index(lx + 1, lz)]);
                double h01 = Metres(heights[TerrainPage.Index(lx, lz + 1)]), h11 = Metres(heights[TerrainPage.Index(lx + 1, lz + 1)]);
                if (Math.Max(Math.Max(h00, h10), Math.Max(h01, h11)) < min.Y || Math.Min(Math.Min(h00, h10), Math.Min(h01, h11)) > max.Y)
                    continue;
                double x0 = Position.X + cx * spacing, z0 = Position.Z + cz * spacing;
                Double3 p00 = new(x0, h00, z0), p10 = new(x0 + spacing, h10, z0), p01 = new(x0, h01, z0 + spacing), p11 = new(x0 + spacing, h11, z0 + spacing);
                int layer = Strongest(splat, index);
                triangles.Add(new TerrainTriangle(p00, p11, p10, layer));
                triangles.Add(new TerrainTriangle(p00, p01, p11, layer));
            }
        }
    }

    /// <summary>Reads and decodes the page without keeping it, for streaming it elsewhere. Any thread.</summary>
    public TerrainPage? ReadPage(TerrainPageKey key)
    {
        if (_virtual != null)
            return GetVirtualPage(key, cache: false, forceFullOcclusion: false);
        if (_pages.TryGetValue(key, out TerrainPage? kept))
            return kept;
        return _source != null ? _source.ReadPage(key) : Read(key);
    }

    /// <summary>The keys of every page the package holds.</summary>
    public IEnumerable<TerrainPageKey> PageKeys => _entries.Keys;

    /// <summary>The lowest and highest height in metres under a quarter of the page, 0 to 3 for -x -z, +x -z, -x +z, +x +z.</summary>
    public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out double min, out double max)
    {
        min = max = 0;
        if (!TryGetEntry(key, out TerrainPageEntry entry))
            return false;
        min = Metres(entry.Bounds[quarter * 2]);
        max = Metres(entry.Bounds[quarter * 2 + 1]);
        return true;
    }

    /// <summary>The lowest and highest height in metres over the finest samples under the page.</summary>
    public bool TryGetPageBounds(TerrainPageKey key, out double min, out double max)
    {
        min = max = 0;
        if (!TryGetEntry(key, out TerrainPageEntry entry))
            return false;
        (ushort low, ushort high) = entry.PageBounds();
        min = Metres(low);
        max = Metres(high);
        return true;
    }

    /// <summary>The ground height at a world x and z, false outside the world or over a hole.</summary>
    public bool TryGetHeight(Double2 xz, out double height, int level = 0)
    {
        height = 0;
        if (!TryCell(xz, level, fullPage: false, needSurface: false, out Cell cell) || cell.Hole)
            return false;
        height = Metres(TerrainTriangles.Height(cell.H00, cell.H10, cell.H01, cell.H11, cell.Fx, cell.Fz));
        return true;
    }

    /// <summary>The ground's normal at a world x and z: the triangle's own, or with <paramref name="smooth"/> the baked smooth normal.</summary>
    public bool TryGetNormal(Double2 xz, out Float3 normal, bool smooth = false, int level = 0)
    {
        normal = new Float3(0f, 1f, 0f);
        if (!TryCell(xz, level, fullPage: smooth, needSurface: false, out Cell cell) || cell.Hole)
            return false;
        if (smooth)
        {
            double nx = Bilinear(cell, 0) / 127.5 - 1.0, nz = Bilinear(cell, 1) / 127.5 - 1.0;
            normal = Float3.Normalize(new Float3((float)nx, (float)Math.Sqrt(Math.Max(0.0, 1.0 - nx * nx - nz * nz)), (float)nz));
            return true;
        }
        normal = NormalOf(cell, level);
        return true;
    }

    /// <summary>The ground height at a world x and z with its triangle's normal, false outside the world or over a hole.</summary>
    internal bool TryGetGround(Double2 xz, out double height, out Float3 normal)
    {
        (height, normal) = (0, new Float3(0f, 1f, 0f));
        if (!TryCell(xz, 0, fullPage: false, needSurface: false, out Cell cell) || cell.Hole)
            return false;
        height = Metres(TerrainTriangles.Height(cell.H00, cell.H10, cell.H01, cell.H11, cell.Fx, cell.Fz));
        normal = NormalOf(cell, 0);
        return true;
    }

    private Float3 NormalOf(in Cell cell, int level)
    {
        double scale = Header.Range / 65535.0;
        (double x, double y, double z) = TerrainTriangles.Normal(cell.H00 * scale, cell.H10 * scale, cell.H01 * scale, cell.H11 * scale, cell.Fx, cell.Fz, SpacingAt(level));
        return new Float3((float)x, (float)y, (float)z);
    }

    /// <summary>The baked ambient occlusion at a world x and z, 1 for open sky.</summary>
    public bool TryGetAmbientOcclusion(Double2 xz, out float occlusion, int level = 0)
    {
        occlusion = 1f;
        if (!TryCell(xz, level, fullPage: true, needSurface: false, out Cell cell))
            return false;
        occlusion = (float)(Bilinear(cell, 2) / 255.0);
        return true;
    }

    /// <summary>How much of a material layer covers the ground at a world x and z, 0 to 1, blended across the quad. A page without splat weights is all layer 0.</summary>
    public bool TryGetLayerWeight(Double2 xz, int layer, out float weight)
    {
        weight = 0f;
        if (!TryCell(xz, 0, fullPage: false, needSurface: Header.SplatMaps > 0, out Cell cell))
            return false;
        byte[]? splat = cell.Splat;
        int maps = Header.SplatMaps;
        weight = Blend(cell, (x, z) => WeightOf(splat, maps, layer, TerrainPage.Index(x, z)));
        return true;
    }

    /// <summary>A detail prototype's density at a world x and z, 0 to 1, blended across the quad.</summary>
    public bool TryGetDetailDensity(Double2 xz, int prototype, out float density)
    {
        density = 0f;
        if (!TryCell(xz, 0, fullPage: false, needSurface: Header.Details > 0, out Cell cell))
            return false;
        byte[]? details = cell.Details;
        int count = Header.Details;
        density = Blend(cell, (x, z) => DensityOf(details, count, prototype, TerrainPage.Index(x, z)));
        return true;
    }

    /// <summary>The layer with the most weight at a sample of a page, the earliest on ties.</summary>
    public int Strongest(TerrainPage page, int index) => Strongest(page.Splat, index);

    private int Strongest(byte[]? splat, int index)
    {
        if (splat == null)
            return 0;
        int best = 0, maps = splat.Length / (TerrainPage.Samples * 4);
        float weight = -1f;
        for (int layer = 0; layer < Header.Layers; layer++)
        {
            float w = WeightOf(splat, maps, layer, index);
            if (w > weight)
                (best, weight) = (layer, w);
        }
        return best;
    }

    private static float WeightOf(byte[]? splat, int splatMaps, int layer, int index)
    {
        if (splat == null)
            return layer == 0 ? 1f : 0f;
        int map = layer >> 2;
        return (uint)map < (uint)splatMaps && layer >= 0 ? splat[TerrainPage.SplatIndex(layer, index)] / 255f : 0f;
    }

    private static float DensityOf(byte[]? details, int detailCount, int prototype, int index) =>
        details != null && (uint)prototype < (uint)detailCount ? details[TerrainPage.DetailIndex(prototype, index)] / 255f : 0f;

    /// <summary>Whether the finest quad under a world x and z is cut out.</summary>
    public bool IsHole(Double2 xz) => TryCell(xz, 0, fullPage: false, needSurface: false, out Cell cell) && cell.Hole;

    /// <summary>The first point a ray meets the finest level's triangles within a distance, skipping holes.</summary>
    public bool Raycast(Double3 origin, Float3 direction, double maxDistance, out TerrainHit hit)
    {
        hit = default;
        Double3 d = Double3.Normalize(new Double3(direction.X, direction.Y, direction.Z));
        Double3 o = origin - Position;
        double t0 = 0, t1 = maxDistance;
        if (!Clip(o.X, d.X, 0, SizeX, ref t0, ref t1) || !Clip(o.Z, d.Z, 0, SizeZ, ref t0, ref t1))
            return false;
        // Rounding can put a ray on either side of level ground, so only a ray a height step clear of it is ruled out
        double step = Header.Range / 65535.0 + 1e-6;
        double yStart = o.Y + d.Y * t0, yEnd = o.Y + d.Y * t1;
        if (!(Math.Max(yStart, yEnd) >= Header.Bottom - step && Math.Min(yStart, yEnd) <= Header.Bottom + Header.Range + step))
            return false;

        double spacing = Header.Spacing;
        double pageSize = TerrainPage.Quads * spacing;
        (int pagesX, int pagesZ) = PagesAt(0);
        foreach ((int px, int pz, double pageEnter, double pageExit) in Walk(o, d, pageSize, pagesX, pagesZ, t0, t1))
        {
            TerrainPageKey key = new(0, px, pz);
            if (!TryGetPageBounds(key, out double min, out double max))
                continue;
            double y0 = o.Y + d.Y * pageEnter, y1 = o.Y + d.Y * pageExit;
            if (Math.Max(y0, y1) < min - Position.Y - step || Math.Min(y0, y1) > max - Position.Y + step)
                continue;
            if (!TryGetGeometry(key, needSplat: false, out ushort[] heights, out byte[]? holes, out _))
                continue;

            int px0 = px * TerrainPage.Quads, pz0 = pz * TerrainPage.Quads;
            Double3 inPage = new(o.X - px * pageSize, o.Y, o.Z - pz * pageSize);
            foreach ((int lx, int lz, double _, double _) in Walk(inPage, d, spacing, Math.Min(TerrainPage.Quads, Header.QuadsX - px0), Math.Min(TerrainPage.Quads, Header.QuadsZ - pz0), pageEnter, pageExit))
            {
                int cx = px0 + lx, cz = pz0 + lz;
                int index = TerrainPage.Index(lx, lz);
                if (holes != null && holes[index] != 0)
                    continue;
                double h00 = Metres(heights[index]) - Position.Y, h10 = Metres(heights[TerrainPage.Index(lx + 1, lz)]) - Position.Y;
                double h01 = Metres(heights[TerrainPage.Index(lx, lz + 1)]) - Position.Y, h11 = Metres(heights[TerrainPage.Index(lx + 1, lz + 1)]) - Position.Y;
                Double3 p00 = new(cx * spacing, h00, cz * spacing), p10 = new((cx + 1) * spacing, h10, cz * spacing);
                Double3 p01 = new(cx * spacing, h01, (cz + 1) * spacing), p11 = new((cx + 1) * spacing, h11, (cz + 1) * spacing);
                double best = double.MaxValue;
                if (Triangle(o, d, p00, p10, p11, out double ta) && ta <= maxDistance)
                    best = ta;
                if (Triangle(o, d, p00, p11, p01, out double tb) && tb <= maxDistance && tb < best)
                    best = tb;
                if (best == double.MaxValue)
                    continue;

                Double3 local = o + d * best;
                double fx = Math.Clamp(local.X / spacing - cx, 0, 1), fz = Math.Clamp(local.Z / spacing - cz, 0, 1);
                (double nx, double ny, double nz) = TerrainTriangles.Normal(h00, h10, h01, h11, fx, fz, spacing);
                hit = new TerrainHit(local + Position, new Float3((float)nx, (float)ny, (float)nz), best);
                return true;
            }
        }
        return false;
    }

    public void Dispose()
    {
        if (_virtual != null)
        {
            DisposeVirtual();
            return;
        }
        if (_stream == null)
            return;
        lock (_streamLock)
            _stream.Dispose();
    }

    // The page's entry, the source's own where the ground is
    private bool TryGetEntry(TerrainPageKey key, out TerrainPageEntry entry) =>
        _source != null && SharesGround(key) ? _source.TryGetEntry(key, out entry) : _entries.TryGetValue(key, out entry);

    private TerrainPage? Read(TerrainPageKey key)
    {
        if (_stream == null || !_entries.TryGetValue(key, out TerrainPageEntry entry))
            return null;
        return TerrainPackage.DecodePage(key, Header, ReadBytes, entry);
    }

    private byte[] ReadBytes(long offset, int length)
    {
        byte[] bytes = new byte[length];
        if (_stream == null)
            return bytes;
        lock (_streamLock)
        {
            _stream.Position = offset;
            _stream.ReadExactly(bytes);
        }
        return bytes;
    }

    private double Metres(double sample) => Header.Bottom + Position.Y + sample / 65535.0 * Header.Range;

    private struct Cell
    {
        public byte[]? NormalAo;
        public byte[]? Splat;
        public byte[]? Details;
        public int Lx, Lz;
        public double H00, H10, H01, H11, Fx, Fz;
        public bool Hole;
    }

    private bool TryCell(Double2 xz, int level, bool fullPage, bool needSurface, out Cell cell)
    {
        cell = default;
        if (level < 0 || level >= Levels)
            return false;
        double spacing = SpacingAt(level);
        double u = (xz.X - Position.X) / spacing, v = (xz.Y - Position.Z) / spacing;
        double maxU = SizeX / spacing, maxV = SizeZ / spacing;
        if (!(u >= 0 && v >= 0 && u <= maxU && v <= maxV))
            return false;

        int cx = Math.Clamp((int)Math.Floor(u), 0, Math.Max(0, (int)Math.Ceiling(maxU) - 1));
        int cz = Math.Clamp((int)Math.Floor(v), 0, Math.Max(0, (int)Math.Ceiling(maxV) - 1));
        (int pagesX, int pagesZ) = PagesAt(level);
        int px = Math.Min(cx / TerrainPage.Quads, pagesX - 1), pz = Math.Min(cz / TerrainPage.Quads, pagesZ - 1);
        TerrainPageKey key = new(level, px, pz);
        ushort[] heights;
        byte[]? holes;
        byte[]? normalAo = null;
        byte[]? splat = null;
        byte[]? details = null;
        if (fullPage)
        {
            if (GetPage(key) is not { } page)
                return false;
            heights = page.Heights;
            holes = page.Holes;
            normalAo = page.NormalAo;
            splat = page.Splat;
            details = page.Details;
        }
        else if (needSurface)
        {
            if (!TryGetSurface(key, out heights, out holes, out splat, out details))
                return false;
        }
        else if (!TryGetGeometry(key, needSplat: false, out heights, out holes, out _))
            return false;

        int lx = cx - px * TerrainPage.Quads, lz = cz - pz * TerrainPage.Quads;
        int index = TerrainPage.Index(lx, lz);
        cell = new Cell
        {
            NormalAo = normalAo,
            Splat = splat,
            Details = details,
            Lx = lx,
            Lz = lz,
            H00 = heights[index],
            H10 = heights[TerrainPage.Index(lx + 1, lz)],
            H01 = heights[TerrainPage.Index(lx, lz + 1)],
            H11 = heights[TerrainPage.Index(lx + 1, lz + 1)],
            Fx = u - cx,
            Fz = v - cz,
            Hole = holes != null && holes[index] != 0,
        };
        return true;
    }

    private static float Blend(in Cell cell, Func<int, int, float> value)
    {
        float a = value(cell.Lx, cell.Lz), b = value(cell.Lx + 1, cell.Lz), c = value(cell.Lx, cell.Lz + 1), e = value(cell.Lx + 1, cell.Lz + 1);
        float fx = (float)cell.Fx, fz = (float)cell.Fz;
        return (a + (b - a) * fx) * (1 - fz) + (c + (e - c) * fx) * fz;
    }

    private static double Bilinear(in Cell cell, int channel)
    {
        if (cell.NormalAo is not { } values)
            return 0;
        double a = values[TerrainPage.Index(cell.Lx, cell.Lz) * 4 + channel], b = values[TerrainPage.Index(cell.Lx + 1, cell.Lz) * 4 + channel];
        double c = values[TerrainPage.Index(cell.Lx, cell.Lz + 1) * 4 + channel], e = values[TerrainPage.Index(cell.Lx + 1, cell.Lz + 1) * 4 + channel];
        return (a + (b - a) * cell.Fx) * (1 - cell.Fz) + (c + (e - c) * cell.Fx) * cell.Fz;
    }

    // Narrows t0 and t1 to where the ray's coordinate lies between low and high
    private static bool Clip(double origin, double direction, double low, double high, ref double t0, ref double t1)
    {
        if (Math.Abs(direction) < 1e-12)
            return origin >= low && origin <= high && t0 <= t1;
        double a = (low - origin) / direction, b = (high - origin) / direction;
        if (a > b)
            (a, b) = (b, a);
        t0 = Math.Max(t0, a);
        t1 = Math.Min(t1, b);
        return t0 <= t1;
    }

    // The grid cells of the given size the ray crosses in x and z between t0 and t1, in order, with the t it enters and leaves each
    private static IEnumerable<(int X, int Z, double Enter, double Exit)> Walk(Double3 o, Double3 d, double size, int countX, int countZ, double t0, double t1)
    {
        double px = o.X + d.X * t0, pz = o.Z + d.Z * t0;
        int x = Math.Clamp((int)Math.Floor(px / size), 0, countX - 1), z = Math.Clamp((int)Math.Floor(pz / size), 0, countZ - 1);
        int stepX = Math.Sign(d.X), stepZ = Math.Sign(d.Z);
        double nextX = stepX == 0 ? double.PositiveInfinity : t0 + ((x + (stepX > 0 ? 1 : 0)) * size - px) / d.X;
        double nextZ = stepZ == 0 ? double.PositiveInfinity : t0 + ((z + (stepZ > 0 ? 1 : 0)) * size - pz) / d.Z;
        double deltaX = stepX == 0 ? double.PositiveInfinity : size / Math.Abs(d.X), deltaZ = stepZ == 0 ? double.PositiveInfinity : size / Math.Abs(d.Z);
        double enter = t0;
        while (true)
        {
            double exit = Math.Min(Math.Min(nextX, nextZ), t1);
            yield return (x, z, enter, exit);
            if (exit >= t1)
                yield break;
            if (nextX < nextZ)
            {
                x += stepX;
                nextX += deltaX;
            }
            else
            {
                z += stepZ;
                nextZ += deltaZ;
            }
            if (x < 0 || z < 0 || x >= countX || z >= countZ)
                yield break;
            enter = exit;
        }
    }

    // Moller and Trumbore, both faces
    private static bool Triangle(Double3 o, Double3 d, Double3 a, Double3 b, Double3 c, out double t)
    {
        t = 0;
        Double3 e1 = b - a, e2 = c - a;
        Double3 p = Double3.Cross(d, e2);
        double det = Double3.Dot(e1, p);
        if (Math.Abs(det) < 1e-14)
            return false;
        double inv = 1.0 / det;
        Double3 s = o - a;
        double u = Double3.Dot(s, p) * inv;
        if (u < -1e-9 || u > 1 + 1e-9)
            return false;
        Double3 q = Double3.Cross(s, e1);
        double v = Double3.Dot(d, q) * inv;
        if (v < -1e-9 || u + v > 1 + 1e-9)
            return false;
        t = Double3.Dot(e2, q) * inv;
        return t >= 0;
    }
}
