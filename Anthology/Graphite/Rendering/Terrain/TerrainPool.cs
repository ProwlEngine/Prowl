using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>What the terrain's page streaming is doing, as of the last frame.</summary>
public readonly record struct TerrainStreamingStats(int Resident, int Capacity, int Wanted, int Loading, int Uploaded, int[] ResidentByLevel);

/// <summary>
/// The GPU page pools and which pages fill them. Each frame the main thread picks the pages near the viewers, coarse
/// before fine and near before far, starts loading the missing ones on worker threads, and assigns the decoded ones a
/// slice, evicting the least recently wanted. The top levels stay resident. A frame feature uploads the assigned pages
/// at the start of the frame, so the frame's draws already see them, see Graphite/Docs/TerrainResearch.md part 2.4.
/// Once <see cref="EnableDetails"/> is called, resident finest pages also take a slot of the detail pool for their
/// densities, which the grass grows from.
/// </summary>
internal sealed class TerrainPool : IDisposable
{
    public const int PinnedLevels = 3;
    private const int MaxLoading = 32;

    private sealed class Slot
    {
        public int Slice;
        public long LastWanted;
        public bool Pinned;
        public bool Holes;
        public int Detail = -1;
    }

    /// <summary>An area of a page to upload into its slice, its densities into the detail slot, -1 for none.</summary>
    public readonly record struct PageUpload(int Slice, TerrainPage Page, int Detail, TerrainPageArea Area);

    public sealed class Snapshot
    {
        public readonly Dictionary<TerrainPageKey, int> Pages = [];
        public readonly HashSet<TerrainPageKey> Holes = [];
        public readonly List<PageUpload> Uploads = [];

        /// <summary>The areas of pages that came in or changed.</summary>
        public readonly List<TerrainPageArea> Arrived = [];
        public float[]? Table;
        public float[]? DetailTable;
        public volatile bool Uploaded;
    }

    private readonly TerrainData _data;
    private readonly Dictionary<TerrainPageKey, Slot> _resident = [];
    private readonly Stack<int> _free = new();
    private readonly HashSet<TerrainPageKey> _loading = [];
    private readonly HashSet<TerrainPageKey> _staleLoading = [];
    private readonly ConcurrentQueue<(TerrainPageKey Key, TerrainPage? Page)> _ready = new();
    private readonly List<(TerrainPageKey Key, double Priority)> _wanted = [];
    private readonly HashSet<TerrainPageKey> _wantedSet = [];
    private readonly Dictionary<TerrainPageKey, TerrainPageArea> _refresh = [];
    private readonly Stack<int> _freeDetails = new();
    private readonly GraphicsDevice _device;
    private readonly byte[] _noSplat, _noHoles = new byte[TerrainPage.Samples];
    private long _frame;
    private bool _tableChanged = true;
    private bool _detailsChanged;
    private Snapshot _current = new();

    public TerrainPool(GraphicsDevice device, TerrainData data, int capacity)
    {
        _data = data;
        _device = device;
        SplatMaps = Math.Max(data.Header.SplatMaps, 1);
        DetailMaps = (data.Header.Details + 3) / 4;
        _noSplat = new byte[TerrainPage.Samples * 4 * SplatMaps];
        for (int i = 0; i < TerrainPage.Samples; i++)
            _noSplat[i * 4] = 255;
        int pinned = 0;
        foreach (TerrainPageKey key in data.PageKeys)
            pinned += key.Level >= data.Levels - PinnedLevels ? 1 : 0;
        Capacity = Math.Max(capacity, pinned + 16);

        ResourceFactory factory = device.ResourceFactory;
        uint slices = (uint)Capacity;
        Heights = factory.CreateTexture(TextureDescription.Texture2D(TerrainPage.Size, TerrainPage.Size, 1, slices, PixelFormat.R16_UNorm, TextureUsage.Sampled));
        Normals = factory.CreateTexture(TextureDescription.Texture2D(TerrainPage.Size, TerrainPage.Size, 1, slices, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
        Splat = factory.CreateTexture(TextureDescription.Texture2D(TerrainPage.Size, TerrainPage.Size, 1, slices * (uint)SplatMaps, PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
        Holes = factory.CreateTexture(TextureDescription.Texture2D(TerrainPage.Size, TerrainPage.Size, 1, slices, PixelFormat.R8_UNorm, TextureUsage.Sampled));
        DetailTable = factory.CreateTexture(TextureDescription.Texture2D((uint)Capacity, 1, 1, 1, PixelFormat.R32_Float, TextureUsage.Sampled));
        Heights.Name = "Graphite Terrain Heights";
        Normals.Name = "Graphite Terrain Normals";
        Splat.Name = "Graphite Terrain Splat";
        Holes.Name = "Graphite Terrain Holes";
        DetailTable.Name = "Graphite Terrain Detail Table";
        (TableX, TableZ) = data.PagesAt(0);
        PageTable = factory.CreateTexture(TextureDescription.Texture2D((uint)TableX, (uint)TableZ, 1, (uint)data.Levels, PixelFormat.R32_Float, TextureUsage.Sampled));
        PageTable.Name = "Graphite Terrain Page Table";
        PageTableArray = factory.CreateTextureView(new TextureViewDescription(PageTable) { Arrayed = true });
        for (int slice = Capacity - 1; slice >= 0; slice--)
            _free.Push(slice);

        // The pinned levels load before the first frame, so the world is never missing, only coarse
        foreach (TerrainPageKey key in data.PageKeys)
        {
            if (key.Level < data.Levels - PinnedLevels || data.ReadPage(key) is not { } page)
                continue;
            int slice = _free.Pop();
            device.UpdateTexture<ushort>(Heights, page.Heights, TextureRegion.Whole(Heights, 0, (uint)slice));
            device.UpdateTexture<byte>(Normals, page.NormalAo, TextureRegion.Whole(Normals, 0, (uint)slice));
            for (int m = 0; m < SplatMaps; m++)
                device.UpdateTexture<byte>(Splat, SplatMap(page, m), TextureRegion.Whole(Splat, 0, (uint)(slice * SplatMaps + m)));
            device.UpdateTexture<byte>(Holes, page.Holes ?? _noHoles, TextureRegion.Whole(Holes, 0, (uint)slice));
            _resident[key] = new Slot { Slice = slice, Pinned = true, Holes = HasHoles(page) };
        }
        float[] noDetails = new float[Capacity];
        Array.Fill(noDetails, -1f);
        device.UpdateTexture<float>(DetailTable, noDetails, TextureRegion.Whole(DetailTable, 0, 0));
        Publish();
        Stats = new TerrainStreamingStats(_resident.Count, Capacity, 0, 0, 0, Count());
    }

    public int Capacity { get; }
    public Texture Heights { get; }
    public Texture Normals { get; }

    /// <summary>Per page <see cref="SplatMaps"/> slices from its slice times that, four layers' weights each.</summary>
    public Texture Splat { get; }
    public int SplatMaps { get; }

    /// <summary>The page table as an array even when the terrain has one level.</summary>
    public TextureView PageTableArray { get; }

    /// <summary>Per page a slice, above 0 where the quad whose lowest corner the texel is is cut out.</summary>
    public Texture Holes { get; }

    /// <summary>Per page slice the finest page's slot of <see cref="Details"/>, -1 for none.</summary>
    public Texture DetailTable { get; }

    /// <summary>Per detail slot <see cref="DetailMaps"/> slices from its slot times that, four prototypes' densities each, once enabled.</summary>
    public Texture? Details { get; private set; }
    public int DetailMaps { get; }

    /// <summary>Makes the detail pool of so many finest pages, filled for the resident ones on the next update. Main thread.</summary>
    public void EnableDetails(int pages)
    {
        if (Details != null || DetailMaps == 0)
            return;
        Details = _device.ResourceFactory.CreateTexture(TextureDescription.Texture2D(TerrainPage.Size, TerrainPage.Size, 1, (uint)(pages * DetailMaps), PixelFormat.R8_G8_B8_A8_UNorm, TextureUsage.Sampled));
        Details.Name = "Graphite Terrain Details";
        for (int slot = pages - 1; slot >= 0; slot--)
            _freeDetails.Push(slot);
        Refresh(_resident.Keys.Where(key => key.Level == 0).Select(key => TerrainPageArea.Whole(key, TerrainPageLayers.Details)));
    }

    /// <summary>Per level a slice of the finest level's page grid, holding each resident page's pool slice, -1 for none.</summary>
    public Texture PageTable { get; }
    public int TableX { get; }
    public int TableZ { get; }

    /// <summary>The pages each frame may assign and upload.</summary>
    public int UploadsPerFrame { get; set; } = 8;

    public TerrainStreamingStats Stats { get; private set; }

    /// <summary>The frame's pages, read by the walk on the render thread.</summary>
    public Snapshot Current => _current;

    /// <summary>Uploads the areas an edit changed of resident pages again on the next update, as arrivals so caches refill over them. Main thread.</summary>
    public void Refresh(IEnumerable<TerrainPageArea> areas)
    {
        foreach (TerrainPageArea area in areas)
        {
            if (_resident.ContainsKey(area.Key))
                _refresh[area.Key] = _refresh.TryGetValue(area.Key, out TerrainPageArea waiting) ? waiting.Union(area) : area;
            else if (_loading.Contains(area.Key))
                _staleLoading.Add(area.Key);
        }
    }

    /// <summary>Picks, loads and assigns pages for the viewers. Main thread.</summary>
    public void Update(IReadOnlyList<Double3> viewers, Func<int, double> range)
    {
        _frame++;
        Want(viewers, range);

        foreach ((TerrainPageKey key, double _) in _wanted)
        {
            if (_resident.TryGetValue(key, out Slot? slot))
                slot.LastWanted = _frame;
        }

        // Start loads for the most wanted missing pages
        foreach ((TerrainPageKey key, double _) in _wanted)
        {
            if (_loading.Count >= MaxLoading)
                break;
            if (_resident.ContainsKey(key) || !_loading.Add(key))
                continue;
            StartLoad(key);
        }

        // Pages a skipped frame never uploaded go again
        Snapshot previous = _current;
        List<PageUpload> carried = previous.Uploaded ? [] : previous.Uploads;

        int assigned = 0;
        List<PageUpload> uploads = [with(carried)];
        List<TerrainPageArea> arrived = [];
        while (assigned < UploadsPerFrame && _ready.TryDequeue(out (TerrainPageKey Key, TerrainPage? Page) item))
        {
            _loading.Remove(item.Key);
            if (_staleLoading.Remove(item.Key))
            {
                if (!_resident.ContainsKey(item.Key) && _wantedSet.Contains(item.Key) && _loading.Add(item.Key))
                    StartLoad(item.Key);
                continue;
            }
            if (item.Page != null && _data.IsEdited(item.Key))
                item.Page = _data.GetPage(item.Key);
            if (item.Page == null || _resident.ContainsKey(item.Key) || !_wantedSet.Contains(item.Key) || !TryTakeSlice(out int slice))
                continue;
            Slot added = new() { Slice = slice, LastWanted = _frame, Holes = HasHoles(item.Page) };
            _resident[item.Key] = added;
            TerrainPageArea whole = TerrainPageArea.Whole(item.Key);
            uploads.Add(new PageUpload(slice, item.Page, TakeDetail(item.Key, added), whole));
            arrived.Add(whole);
            _refresh.Remove(item.Key);
            _tableChanged = true;
            assigned++;
        }

        if (_refresh.Count > 0)
        {
            List<(TerrainPageKey Key, Slot Slot, TerrainPageArea Area)> targets = [with(_refresh.Count)];
            foreach ((TerrainPageKey key, TerrainPageArea changed) in _refresh)
                if (_resident.TryGetValue(key, out Slot? slot))
                    targets.Add((key, slot, changed));
            _refresh.Clear();

            TerrainPage?[] refreshed = new TerrainPage?[targets.Count];
            if (targets.Count > 1)
                Parallel.For(0, targets.Count, i => refreshed[i] = _data.ReadPage(targets[i].Key));
            else if (targets.Count == 1)
                refreshed[0] = _data.ReadPage(targets[0].Key);

            for (int i = 0; i < targets.Count; i++)
            {
                if (refreshed[i] is not { } page)
                    continue;
                (TerrainPageKey key, Slot slot, TerrainPageArea changed) = targets[i];
                if ((changed.Layers & TerrainPageLayers.Holes) != 0)
                    slot.Holes = HasHoles(page);
                int before = slot.Detail, detail = TakeDetail(key, slot);
                TerrainPageArea area = detail == before ? changed : TerrainPageArea.Whole(key, changed.Layers | TerrainPageLayers.Details);
                uploads.Add(new PageUpload(slot.Slice, page, detail, area));
                arrived.Add(area);
            }
        }

        Publish();
        _current.Uploads.AddRange(uploads);
        _current.Arrived.AddRange(arrived);

        Stats = new TerrainStreamingStats(_resident.Count, Capacity, _wanted.Count, _loading.Count, assigned, Count());
    }

    private void StartLoad(TerrainPageKey key)
    {
        TerrainData data = _data;
        Task.Run(() =>
        {
            TerrainPage? page = null;
            try
            {
                page = data.ReadPage(key);
            }
            finally
            {
                _ready.Enqueue((key, page));
            }
        });
    }

    private static bool HasHoles(TerrainPage page) => page.Holes != null && Array.Exists(page.Holes, h => h != 0);

    // The finest page's detail slot, given one while the pool has room, -1 for pages without one
    private int TakeDetail(TerrainPageKey key, Slot slot)
    {
        if (Details == null || key.Level != 0)
            return -1;
        if (slot.Detail < 0 && _freeDetails.TryPop(out int free))
        {
            slot.Detail = free;
            _detailsChanged = true;
        }
        return slot.Detail;
    }

    private void FreeDetail(Slot slot)
    {
        if (slot.Detail < 0)
            return;
        _freeDetails.Push(slot.Detail);
        slot.Detail = -1;
        _detailsChanged = true;
    }

    private int[] Count()
    {
        int[] byLevel = new int[_data.Levels];
        foreach (TerrainPageKey key in _resident.Keys)
            byLevel[key.Level]++;
        return byLevel;
    }

    // The pages whose box lies within its level's range of a viewer, a quarter beyond for prefetch, coarse first then near
    private void Want(IReadOnlyList<Double3> viewers, Func<int, double> range)
    {
        _wanted.Clear();
        _wantedSet.Clear();
        Double3 origin = _data.Position;
        for (int level = _data.Levels - 1; level >= 0; level--)
        {
            double size = TerrainPage.Quads * _data.SpacingAt(level);
            double reach = range(level) * 1.25;
            (int pagesX, int pagesZ) = _data.PagesAt(level);
            foreach (Double3 viewer in viewers)
            {
                int x0 = Math.Max((int)Math.Floor((viewer.X - reach - origin.X) / size), 0), x1 = Math.Min((int)Math.Floor((viewer.X + reach - origin.X) / size), pagesX - 1);
                int z0 = Math.Max((int)Math.Floor((viewer.Z - reach - origin.Z) / size), 0), z1 = Math.Min((int)Math.Floor((viewer.Z + reach - origin.Z) / size), pagesZ - 1);
                for (int z = z0; z <= z1; z++)
                    for (int x = x0; x <= x1; x++)
                    {
                        TerrainPageKey key = new(level, x, z);
                        if (!_data.TryGetPageBounds(key, out double low, out double high))
                            continue;
                        double dx = Math.Max(Math.Max(origin.X + x * size - viewer.X, viewer.X - origin.X - (x + 1) * size), 0);
                        double dz = Math.Max(Math.Max(origin.Z + z * size - viewer.Z, viewer.Z - origin.Z - (z + 1) * size), 0);
                        double dy = Math.Max(Math.Max(low - viewer.Y, viewer.Y - high), 0);
                        double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                        if (distance < reach && _wantedSet.Add(key))
                            _wanted.Add((key, (_data.Levels - level) * 1e9 + distance));
                    }
            }
        }
        _wanted.Sort((a, b) => a.Priority.CompareTo(b.Priority));
    }

    // A free slice, or the one of the resident page wanted longest ago, never a pinned one or one wanted this frame
    private bool TryTakeSlice(out int slice)
    {
        if (_free.TryPop(out slice))
            return true;
        TerrainPageKey oldest = default;
        long when = long.MaxValue;
        foreach ((TerrainPageKey key, Slot candidate) in _resident)
        {
            if (!candidate.Pinned && candidate.LastWanted < _frame && candidate.LastWanted < when)
            {
                oldest = key;
                when = candidate.LastWanted;
            }
        }
        if (when == long.MaxValue)
            return false;
        slice = _resident[oldest].Slice;
        FreeDetail(_resident[oldest]);
        _resident.Remove(oldest);
        _tableChanged = true;
        return true;
    }

    private void Publish()
    {
        Snapshot snapshot = new();
        foreach ((TerrainPageKey key, Slot slot) in _resident)
        {
            snapshot.Pages[key] = slot.Slice;
            if (slot.Holes)
                snapshot.Holes.Add(key);
        }
        if (_tableChanged || !_current.Uploaded)
        {
            float[] table = new float[TableX * TableZ * _data.Levels];
            Array.Fill(table, -1f);
            foreach ((TerrainPageKey key, Slot slot) in _resident)
                table[(key.Level * TableZ + key.Z) * TableX + key.X] = slot.Slice;
            snapshot.Table = table;
            _tableChanged = false;
        }
        if (_detailsChanged || !_current.Uploaded && _current.DetailTable != null)
        {
            float[] details = new float[Capacity];
            Array.Fill(details, -1f);
            foreach (Slot slot in _resident.Values)
                if (slot.Detail >= 0)
                    details[slot.Slice] = slot.Detail;
            snapshot.DetailTable = details;
            _detailsChanged = false;
        }
        _current = snapshot;
    }

    /// <summary>Uploads the frame's assigned pages into their slices. Render thread, at the start of the frame.</summary>
    public void Upload(CommandBuffer cmd, Snapshot snapshot)
    {
        foreach ((int slice, TerrainPage page, int detail, TerrainPageArea area) in snapshot.Uploads)
        {
            if ((area.Layers & TerrainPageLayers.Ground) != 0)
            {
                UploadArea<ushort>(cmd, Heights, slice, page.Heights, 1, area);
                UploadArea<byte>(cmd, Normals, slice, page.NormalAo, 4, area);
            }
            if ((area.Layers & TerrainPageLayers.Splat) != 0)
                for (int m = 0; m < SplatMaps; m++)
                    UploadArea(cmd, Splat, slice * SplatMaps + m, SplatMap(page, m), 4, area);
            if ((area.Layers & TerrainPageLayers.Holes) != 0)
                UploadArea<byte>(cmd, Holes, slice, page.Holes ?? _noHoles, 1, area);
            if ((area.Layers & TerrainPageLayers.Details) != 0 && detail >= 0 && Details != null)
            {
                byte[] packed = ArrayPool<byte>.Shared.Rent(TerrainPage.Samples * 4);
                for (int m = 0; m < DetailMaps; m++)
                {
                    PackDetails(page, m, packed);
                    UploadArea(cmd, Details, detail * DetailMaps + m, packed.AsSpan(0, TerrainPage.Samples * 4), 4, area);
                }
                ArrayPool<byte>.Shared.Return(packed);
            }
        }
        if (snapshot.DetailTable != null)
            cmd.UpdateTexture<float>(DetailTable, snapshot.DetailTable, TextureRegion.Whole(DetailTable, 0, 0));
        if (snapshot.Table != null)
        {
            int layer = TableX * TableZ;
            for (int level = 0; level < _data.Levels; level++)
                cmd.UpdateTexture<float>(PageTable, snapshot.Table.AsSpan(level * layer, layer), TextureRegion.Whole(PageTable, 0, (uint)level));
        }
        snapshot.Uploaded = true;
    }

    // Uploads an area of a page's layer, given whole with so many values a sample, into a slice
    private static void UploadArea<T>(CommandBuffer cmd, Texture texture, int slice, ReadOnlySpan<T> layer, int values, in TerrainPageArea area) where T : unmanaged
    {
        int width = (area.X1 - area.X0 + 1) * values, depth = area.Z1 - area.Z0 + 1;
        TextureRegion region = new((uint)(area.X0 + TerrainPage.Apron), (uint)(area.Z0 + TerrainPage.Apron), 0, (uint)(width / values), (uint)depth, 1, 0, (uint)slice);
        if (width * depth == layer.Length)
        {
            cmd.UpdateTexture(texture, layer, region);
            return;
        }
        T[] rows = ArrayPool<T>.Shared.Rent(width * depth);
        for (int z = 0; z < depth; z++)
            layer.Slice(TerrainPage.Index(area.X0, area.Z0 + z) * values, width).CopyTo(rows.AsSpan(z * width));
        cmd.UpdateTexture<T>(texture, rows.AsSpan(0, width * depth), region);
        ArrayPool<T>.Shared.Return(rows);
    }

    // One of a page's splat maps, all layer 0 where it keeps none
    private ReadOnlySpan<byte> SplatMap(TerrainPage page, int map) => (page.Splat ?? _noSplat).AsSpan(map * TerrainPage.Samples * 4, TerrainPage.Samples * 4);

    // Four prototypes' planar densities as the RGBA of one map
    private static void PackDetails(TerrainPage page, int map, byte[] packed)
    {
        for (int channel = 0; channel < 4; channel++)
        {
            int d = map * 4 + channel;
            for (int i = 0; i < TerrainPage.Samples; i++)
                packed[i * 4 + channel] = d < page.DetailCount ? page.Details![d * TerrainPage.Samples + i] : (byte)0;
        }
    }

    public void Dispose()
    {
        Heights.Dispose();
        Normals.Dispose();
        Splat.Dispose();
        Holes.Dispose();
        DetailTable.Dispose();
        Details?.Dispose();
        PageTableArray.Dispose();
        PageTable.Dispose();
    }
}
