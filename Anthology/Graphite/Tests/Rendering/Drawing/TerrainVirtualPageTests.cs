using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tests;

public sealed class TerrainVirtualPageTests
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    private sealed class MapPageSource : ITerrainPageSource
    {
        private readonly TerrainHeightmap _map;
        private readonly TerrainImportSettings _settings;
        private readonly byte[]? _splat;
        private readonly byte[]? _details;
        private readonly bool _reportQuarterBounds;
        private readonly bool _emitEmptySplat;

        public Action<int, int, int, int, int>? OnFillHeights;
        public Action<TerrainPageKey>? OnFillSurface;

        public int HeightFills => Volatile.Read(ref _heightFills);
        public int MaxHeightFillWidth => Volatile.Read(ref _maxHeightFillWidth);
        public int HoleFills => Volatile.Read(ref _holeFills);
        public int SurfaceFills => Volatile.Read(ref _surfaceFills);

        private int _heightFills;
        private int _maxHeightFillWidth;
        private int _holeFills;
        private int _surfaceFills;

        public MapPageSource(TerrainHeightmap map, TerrainImportSettings settings, bool reportQuarterBounds, bool emitEmptySplat)
        {
            _map = map;
            _settings = settings;
            _reportQuarterBounds = reportQuarterBounds;
            _emitEmptySplat = emitEmptySplat;

            int quadsX = map.Width - 1, quadsZ = map.Height - 1;
            int levels = TerrainHeader.LevelsFor(quadsX, quadsZ);
            int splatLevels = 1;
            while (splatLevels < levels && settings.Spacing * (1 << splatLevels) <= settings.SplatMaxSpacing)
                splatLevels++;

            Header = new TerrainHeader
            {
                Spacing = settings.Spacing,
                Bottom = settings.Bottom,
                Range = settings.Range,
                QuadsX = quadsX,
                QuadsZ = quadsZ,
                Levels = levels,
                SplatLevels = splatLevels,
                SplatMaps = settings.Layers.Count > 1 ? (settings.Layers.Count + 3) / 4 : 0,
                Details = settings.Details.Count,
                Seed = settings.Seed,
            };

            int samples = map.Width * map.Height;
            double du = 1.0 / Math.Max(quadsX, 1), dv = 1.0 / Math.Max(quadsZ, 1);
            if (Header.SplatMaps > 0)
            {
                byte[] splat = new byte[samples * Header.SplatMaps * 4];
                int layers = settings.Layers.Count;
                Span<double> weights = stackalloc double[layers];
                for (int z = 0; z < map.Height; z++)
                    for (int x = 0; x < map.Width; x++)
                    {
                        double total = 0;
                        for (int l = 0; l < layers; l++)
                            total += weights[l] = settings.Layers[l].At(x, z, map.Width, map.Height, x * du, z * dv);
                        int i = z * map.Width + x;
                        for (int l = 0; l < layers; l++)
                        {
                            double w = total > 0 ? weights[l] / total : l == 0 ? 1 : 0;
                            splat[((l >> 2) * samples + i) * 4 + (l & 3)] = (byte)Math.Round(w * 255);
                        }
                    }
                _splat = splat;
            }
            if (Header.Details > 0)
            {
                byte[] details = new byte[samples * Header.Details];
                for (int d = 0; d < Header.Details; d++)
                    for (int z = 0; z < map.Height; z++)
                        for (int x = 0; x < map.Width; x++)
                            details[d * samples + z * map.Width + x] = (byte)Math.Round(settings.Details[d].At(x, z, map.Width, map.Height, x * du, z * dv));
                _details = details;
            }
        }

        public TerrainHeader Header { get; }

        public void ResetCounters()
        {
            Interlocked.Exchange(ref _heightFills, 0);
            Interlocked.Exchange(ref _maxHeightFillWidth, 0);
            Interlocked.Exchange(ref _holeFills, 0);
            Interlocked.Exchange(ref _surfaceFills, 0);
        }

        public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max)
        {
            if (!_reportQuarterBounds)
            {
                min = 0;
                max = ushort.MaxValue;
                return false;
            }

            const int Half = TerrainPage.Quads / 2;
            int qx = quarter & 1, qz = quarter >> 1;
            int step = 1 << key.Level;
            int fx0 = Math.Clamp((key.X * TerrainPage.Quads + qx * Half) * step, 0, Header.QuadsX);
            int fx1 = Math.Clamp((key.X * TerrainPage.Quads + (qx + 1) * Half) * step, 0, Header.QuadsX);
            int fz0 = Math.Clamp((key.Z * TerrainPage.Quads + qz * Half) * step, 0, Header.QuadsZ);
            int fz1 = Math.Clamp((key.Z * TerrainPage.Quads + (qz + 1) * Half) * step, 0, Header.QuadsZ);
            ushort low = ushort.MaxValue, high = 0;
            for (int z = fz0; z <= fz1; z++)
                for (int x = fx0; x <= fx1; x++)
                {
                    ushort sample = _map.Samples[z * _map.Width + x];
                    low = Math.Min(low, sample);
                    high = Math.Max(high, sample);
                }
            // Add conservative slack to verify finest-page bound tightening still covers all queries
            min = (ushort)Math.Max(low - 200, 0);
            max = (ushort)Math.Min(high + 200, ushort.MaxValue);
            return true;
        }

        public void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination)
        {
            OnFillHeights?.Invoke(level, x0, z0, width, depth);
            Interlocked.Increment(ref _heightFills);
            int previous;
            while (width > (previous = Volatile.Read(ref _maxHeightFillWidth)))
                Interlocked.CompareExchange(ref _maxHeightFillWidth, width, previous);

            for (int z = 0; z < depth; z++)
            {
                int fz = Math.Clamp((z0 + z) << level, 0, Header.QuadsZ);
                int rowOffset = fz * _map.Width;
                Span<ushort> row = destination.Slice(z * width, width);
                for (int x = 0; x < width; x++)
                {
                    int fx = Math.Clamp((x0 + x) << level, 0, Header.QuadsX);
                    row[x] = _map.Samples[rowOffset + fx];
                }
            }
        }

        public bool FillHoles(TerrainPageKey key, Span<byte> holes)
        {
            Interlocked.Increment(ref _holeFills);
            if (_map.Holes == null)
                return false;
            bool any = false;
            int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
            for (int z = -TerrainPage.Apron; z <= TerrainPage.Quads + TerrainPage.Apron; z++)
                for (int x = -TerrainPage.Apron; x <= TerrainPage.Quads + TerrainPage.Apron; x++)
                {
                    int fx = Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX);
                    int fz = Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ);
                    if (_map.Holes[fz * _map.Width + fx])
                    {
                        holes[TerrainPage.Index(x, z)] = 1;
                        any = true;
                    }
                }
            return any;
        }

        public void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails)
        {
            OnFillSurface?.Invoke(key);
            Interlocked.Increment(ref _surfaceFills);
            hasSplat = false;
            hasDetails = false;
            int finest = _map.Width * _map.Height;
            int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;

            if (!splat.IsEmpty && _splat != null)
            {
                bool nonDefault = _emitEmptySplat;
                for (int z = -TerrainPage.Apron; z <= TerrainPage.Quads + TerrainPage.Apron; z++)
                    for (int x = -TerrainPage.Apron; x <= TerrainPage.Quads + TerrainPage.Apron; x++)
                    {
                        int fx = Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX);
                        int fz = Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ);
                        int from = fz * _map.Width + fx;
                        int index = TerrainPage.Index(x, z);
                        for (int m = 0; m < Header.SplatMaps; m++)
                            for (int c = 0; c < 4; c++)
                            {
                                byte value = _splat[(m * finest + from) * 4 + c];
                                splat[(m * TerrainPage.Samples + index) * 4 + c] = value;
                                nonDefault |= value != (m == 0 && c == 0 ? (byte)255 : (byte)0);
                            }
                    }
                hasSplat = nonDefault;
            }

            if (!details.IsEmpty && _details != null)
            {
                for (int z = -TerrainPage.Apron; z <= TerrainPage.Quads + TerrainPage.Apron; z++)
                    for (int x = -TerrainPage.Apron; x <= TerrainPage.Quads + TerrainPage.Apron; x++)
                    {
                        int fx = Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX);
                        int fz = Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ);
                        int from = fz * _map.Width + fx;
                        int index = TerrainPage.Index(x, z);
                        for (int d = 0; d < Header.Details; d++)
                        {
                            byte value = _details[d * finest + from];
                            details[TerrainPage.DetailIndex(d, index)] = value;
                            hasDetails |= value != 0;
                        }
                    }
            }
        }

        public IReadOnlyList<TerrainTree> GetTrees() => _settings.Trees;
    }

    private sealed class ProceduralLargeSource : ITerrainPageSource
    {
        public int HeightFills => Volatile.Read(ref _heightFills);
        public int PageSizeHeightFills => Volatile.Read(ref _pageSizeHeightFills);
        public int HoleFills => Volatile.Read(ref _holeFills);
        public int SurfaceFills => Volatile.Read(ref _surfaceFills);

        private int _heightFills;
        private int _pageSizeHeightFills;
        private int _holeFills;
        private int _surfaceFills;

        public ProceduralLargeSource(int quads)
        {
            int levels = TerrainHeader.LevelsFor(quads, quads);
            Header = new TerrainHeader
            {
                Spacing = 1.0,
                Bottom = -50.0,
                Range = 400.0,
                QuadsX = quads,
                QuadsZ = quads,
                Levels = levels,
                SplatLevels = 2,
                SplatMaps = 1,
                Details = 1,
            };
        }

        public TerrainHeader Header { get; }

        public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max)
        {
            min = 10000;
            max = 55000;
            return true;
        }

        public void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination)
        {
            Interlocked.Increment(ref _heightFills);
            if (width == TerrainPage.Size)
                Interlocked.Increment(ref _pageSizeHeightFills);
            for (int z = 0; z < depth; z++)
            {
                int fz = Math.Clamp((z0 + z) << level, 0, Header.QuadsZ);
                Span<ushort> row = destination.Slice(z * width, width);
                for (int x = 0; x < width; x++)
                {
                    int fx = Math.Clamp((x0 + x) << level, 0, Header.QuadsX);
                    row[x] = (ushort)(25000 + ((fx * 17 + fz * 31) % 8000));
                }
            }
        }

        public bool FillHoles(TerrainPageKey key, Span<byte> holes)
        {
            Interlocked.Increment(ref _holeFills);
            int ox = key.X * TerrainPage.Quads, oz = key.Z * TerrainPage.Quads;
            bool any = false;
            for (int z = -TerrainPage.Apron; z <= TerrainPage.Quads + TerrainPage.Apron; z++)
                for (int x = -TerrainPage.Apron; x <= TerrainPage.Quads + TerrainPage.Apron; x++)
                {
                    int fx = Math.Clamp((ox + x) << key.Level, 0, Header.QuadsX);
                    int fz = Math.Clamp((oz + z) << key.Level, 0, Header.QuadsZ);
                    if (fx == 260 && fz == 260)
                    {
                        holes[TerrainPage.Index(x, z)] = 1;
                        any = true;
                    }
                }
            return any;
        }

        public void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails)
        {
            Interlocked.Increment(ref _surfaceFills);
            hasSplat = false;
            hasDetails = false;
            if (!splat.IsEmpty && key.X == 2 && key.Z == 2 && key.Level == 0)
            {
                for (int i = 0; i < TerrainPage.Samples; i++)
                {
                    splat[TerrainPage.SplatIndex(0, i)] = 64;
                    splat[TerrainPage.SplatIndex(2, i)] = 191;
                }
                hasSplat = true;
            }
        }

        public IReadOnlyList<TerrainTree> GetTrees() => [];
    }

    private sealed class ConstantSource(TerrainHeader header, ushort height, byte layer1Weight, byte detail0) : ITerrainPageSource
    {
        public bool ReturnUnknownBounds;
        public Action<int, int, int, int, int>? OnFillHeights;

        public int HeightFills => Volatile.Read(ref _heightFills);
        public int SurfaceFills => Volatile.Read(ref _surfaceFills);

        private int _heightFills;
        private int _surfaceFills;

        public TerrainHeader Header { get; } = header;

        public void ResetCounters()
        {
            Interlocked.Exchange(ref _heightFills, 0);
            Interlocked.Exchange(ref _surfaceFills, 0);
        }

        public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max)
        {
            if (ReturnUnknownBounds)
            {
                min = max = 0;
                return false;
            }
            min = max = height;
            return true;
        }

        public void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination)
        {
            OnFillHeights?.Invoke(level, x0, z0, width, depth);
            Interlocked.Increment(ref _heightFills);
            destination.Fill(height);
        }

        public bool FillHoles(TerrainPageKey key, Span<byte> holes) => false;

        public void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails)
        {
            Interlocked.Increment(ref _surfaceFills);
            hasSplat = false;
            hasDetails = false;
            if (!splat.IsEmpty && layer1Weight > 0)
            {
                for (int i = 0; i < TerrainPage.Samples; i++)
                {
                    splat[TerrainPage.SplatIndex(0, i)] = (byte)(255 - layer1Weight);
                    splat[TerrainPage.SplatIndex(1, i)] = layer1Weight;
                }
                hasSplat = true;
            }
            if (!details.IsEmpty && detail0 > 0)
            {
                for (int i = 0; i < TerrainPage.Samples; i++)
                    details[TerrainPage.DetailIndex(0, i)] = detail0;
                hasDetails = true;
            }
        }

        public IReadOnlyList<TerrainTree> GetTrees() => [];
    }

    private sealed class ThrowingSource(TerrainHeader header, bool throwBounds, bool throwTrees) : ITerrainPageSource
    {
        public TerrainHeader Header { get; } = header;

        public bool TryGetQuarterBounds(TerrainPageKey key, int quarter, out ushort min, out ushort max)
        {
            if (throwBounds)
                throw new InvalidOperationException("Bounds failed.");
            min = 0;
            max = 1000;
            return true;
        }

        public void FillHeights(int level, int x0, int z0, int width, int depth, Span<ushort> destination) => destination.Clear();
        public bool FillHoles(TerrainPageKey key, Span<byte> holes) => false;
        public void FillSurface(TerrainPageKey key, Span<byte> splat, Span<byte> details, out bool hasSplat, out bool hasDetails) =>
            (hasSplat, hasDetails) = (false, false);

        public IReadOnlyList<TerrainTree> GetTrees() =>
            throwTrees ? throw new InvalidOperationException("Trees failed.") : [];
    }

    private sealed class GatedStream(MemoryStream inner) : Stream
    {
        public readonly ManualResetEventSlim EnteredRead = new(false);
        public readonly ManualResetEventSlim AllowRead = new(true);

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!AllowRead.IsSet)
            {
                EnteredRead.Set();
                Assert.True(AllowRead.Wait(GateTimeout), "Timed out waiting for stream read gate.");
            }
            return inner.Read(buffer, offset, count);
        }
    }

    private static (TerrainHeightmap Map, TerrainImportSettings Settings) BuildSampleWorld(int width, int height, double spireBoost)
    {
        ushort[] samples = new ushort[width * height];
        bool[] holes = new bool[width * height];
        byte[] l0 = new byte[width * height], l1 = new byte[width * height], l2 = new byte[width * height];
        byte[] l3 = new byte[width * height], l4 = new byte[width * height];
        byte[] d0 = new byte[width * height], d1 = new byte[width * height];

        for (int z = 0; z < height; z++)
            for (int x = 0; x < width; x++)
            {
                int i = z * width + x;
                double h = 40.0 + Math.Sin(x * 0.06) * 18.0 + Math.Cos(z * 0.08) * 14.0 + (x * 3 + z * 5) % 11 * 0.5;
                if (spireBoost > 0 && x >= 110 && x <= 114 && z >= 62 && z <= 66)
                    h += spireBoost;
                samples[i] = (ushort)Math.Clamp(Math.Round((h + 50.0) / 500.0 * 65535.0), 0, 65535);
                holes[i] = (x == 127 && z == 60) || (x == 42 && z == 95);

                // Page (0, 0) stays pure layer 0; other areas blend layers 0..4 across two splat maps summing to 255
                if (x >= 135 || z >= 135)
                {
                    l0[i] = (byte)(30 + (x + z) % 30);
                    l1[i] = (byte)(50 - (x % 20));
                    l2[i] = (byte)(40 + (z % 30));
                    l3[i] = 25;
                    l4[i] = (byte)(255 - l0[i] - l1[i] - l2[i] - l3[i]);
                }
                else
                    l0[i] = 255;

                // Detail 0 only on page (1, 0), Detail 1 empty everywhere
                if (x >= 140 && x <= 180 && z >= 20 && z <= 70)
                    d0[i] = (byte)(120 + (x * 7 + z * 3) % 100);
            }

        TerrainHeightmap map = new(width, height, samples) { Holes = holes };
        TerrainImportSettings settings = new()
        {
            Spacing = 1.5,
            Bottom = -50.0,
            Range = 500.0,
            SplatMaxSpacing = 4.0,
            Seed = 0x123456789ABCDEF0ul,
            Layers =
            [
                new TerrainWeightMap(width, height, l0),
                new TerrainWeightMap(width, height, l1),
                new TerrainWeightMap(width, height, l2),
                new TerrainWeightMap(width, height, l3),
                new TerrainWeightMap(width, height, l4),
            ],
            Details =
            [
                new TerrainWeightMap(width, height, d0),
                new TerrainWeightMap(width, height, d1),
            ],
            Trees =
            [
                new TerrainTree(0, new Double3(45.0, 0.0, 60.0), 0.75f, 1.1f, 1.3f, TerrainTree.White),
                new TerrainTree(2, new Double3(210.0, 0.0, 180.0), 1.5f, 0.9f, 1.0f, 0xFF80C0FFu),
            ],
        };
        return (map, settings);
    }

    private static TerrainData ImportReference(TerrainHeightmap map, TerrainImportSettings settings)
    {
        MemoryStream stream = new();
        TerrainImporter.Import(map, settings, stream);
        stream.Position = 0;
        return TerrainData.Load(stream);
    }

    private static TerrainPage RequirePage(TerrainData data, TerrainPageKey key) =>
        data.GetPage(key) ?? throw new InvalidOperationException($"Expected page {key}.");

    private static TerrainPage RequireReadPage(TerrainData data, TerrainPageKey key) =>
        data.ReadPage(key) ?? throw new InvalidOperationException($"Expected readable page {key}.");

    private static void AssertQuarterBoundsMatch(TerrainData expected, TerrainData actual)
    {
        foreach (TerrainPageKey key in expected.PageKeys)
            for (int q = 0; q < 4; q++)
            {
                Assert.True(expected.TryGetQuarterBounds(key, q, out double minA, out double maxA));
                Assert.True(actual.TryGetQuarterBounds(key, q, out double minB, out double maxB));
                Assert.Equal(minA, minB, 9);
                Assert.Equal(maxA, maxB, 9);
            }
    }

    private static void AssertMatchesImported(TerrainData expected, TerrainData actual)
    {
        Assert.Equal(expected.Header, actual.Header);
        Assert.Equal(expected.Trees, actual.Trees);
        foreach (TerrainPageKey key in expected.PageKeys)
        {
            TerrainPage a = RequirePage(expected, key);
            TerrainPage b = RequirePage(actual, key);
            Assert.Equal(a.Heights, b.Heights);
            Assert.Equal(a.NormalAo, b.NormalAo);
            Assert.Equal(a.Splat, b.Splat);
            Assert.Equal(a.Holes?.Any(h => h != 0) == true ? a.Holes : null, b.Holes?.Any(h => h != 0) == true ? b.Holes : null);
            Assert.Equal(a.Details?.Any(d => d != 0) == true ? a.Details : null, b.Details?.Any(d => d != 0) == true ? b.Details : null);
        }
        AssertQuarterBoundsMatch(expected, actual);
    }

    [Fact]
    public void Synthesis_Save_AndExport_MatchTerrainImporterAcrossAllLevels()
    {
        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(300, 260, spireBoost: 0);
        using TerrainData imported = ImportReference(map, settings);
        MapPageSource source = new(map, settings, reportQuarterBounds: false, emitEmptySplat: true);
        using TerrainData virtualTerrain = TerrainData.Create(source);

        // Save streams directly from the page source without pinning pages, and tightens bounds before any page read
        using MemoryStream saved = new();
        virtualTerrain.Save(saved);
        Assert.DoesNotContain(virtualTerrain.PageKeys, virtualTerrain.IsLoaded);
        AssertQuarterBoundsMatch(imported, virtualTerrain);

        saved.Position = 0;
        using TerrainData loaded = TerrainData.Load(saved);
        AssertMatchesImported(imported, loaded);
        AssertMatchesImported(imported, virtualTerrain);

        // Sparse page source omits splat, holes and details arrays where pages carry none
        MapPageSource sparseSource = new(map, settings, reportQuarterBounds: true, emitEmptySplat: false);
        using TerrainData sparseTerrain = TerrainData.Create(sparseSource);
        TerrainPage corner = RequireReadPage(sparseTerrain, new TerrainPageKey(0, 0, 0));
        Assert.Null(corner.Splat);
        Assert.Null(corner.Details);
        Assert.NotNull(corner.Holes);
        TerrainPage clearHoles = RequireReadPage(sparseTerrain, new TerrainPageKey(0, 1, 1));
        Assert.Null(clearHoles.Holes);
        Assert.Null(clearHoles.Details);
        Assert.NotNull(clearHoles.Splat);

        TerrainExport exported = sparseTerrain.Export();
        using TerrainData reimported = ImportReference(exported.Heights, exported.Settings);
        AssertMatchesImported(imported, reimported);
    }

    [Fact]
    public void GeometryFastPath_AndNormalAoQueries_SkipSurfaceSynthesis()
    {
        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(300, 260, spireBoost: 0);
        using TerrainData imported = ImportReference(map, settings);
        MapPageSource source = new(map, settings, reportQuarterBounds: true, emitEmptySplat: false);
        using TerrainData virtualTerrain = TerrainData.Create(source, cacheCapacity: 2);

        // Cold height, triangle-normal, hole and raycast queries only evaluate 131x131 heights + holes (zero 195x195 AO or surface)
        Double2 solidPoint = new(40.0 * 1.5, 50.0 * 1.5);
        Double2 holePoint = new(42.5 * 1.5, 95.5 * 1.5);
        Assert.True(virtualTerrain.TryGetHeight(solidPoint, out double vh));
        Assert.True(imported.TryGetHeight(solidPoint, out double ih));
        Assert.Equal(ih, vh, 9);
        Assert.True(virtualTerrain.TryGetNormal(solidPoint, out Float3 vNormal, smooth: false));
        Assert.True(imported.TryGetNormal(solidPoint, out Float3 iNormal, smooth: false));
        Assert.Equal(iNormal, vNormal);
        Assert.True(virtualTerrain.IsHole(holePoint));
        Assert.False(virtualTerrain.TryGetHeight(holePoint, out _));
        Assert.False(virtualTerrain.Raycast(new Double3(holePoint.X, 500.0, holePoint.Y), new Float3(0f, -1f, 0f), 1000.0, out _));
        Assert.True(virtualTerrain.Raycast(new Double3(solidPoint.X, 500.0, solidPoint.Y), new Float3(0f, -1f, 0f), 1000.0, out TerrainHit hit));
        Assert.Equal(ih, hit.Position.Y, 6);

        Assert.Equal(1, source.HeightFills);
        Assert.Equal(TerrainPage.Size, source.MaxHeightFillWidth);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(0, source.SurfaceFills);

        // Ambient occlusion and smooth normal bake NormalAo without synthesizing splats or details
        Assert.True(virtualTerrain.TryGetAmbientOcclusion(solidPoint, out float vAo));
        Assert.True(imported.TryGetAmbientOcclusion(solidPoint, out float iAo));
        Assert.Equal(iAo, vAo, 5);
        Assert.True(virtualTerrain.TryGetNormal(solidPoint, out Float3 vSmooth, smooth: true));
        Assert.True(imported.TryGetNormal(solidPoint, out Float3 iSmooth, smooth: true));
        Assert.Equal(iSmooth, vSmooth);
        Assert.Equal(TerrainPage.Size + 2 * TerrainBake.Reach, source.MaxHeightFillWidth);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(0, source.SurfaceFills);

        // GetTriangles evaluates surface layers and upgrades the cached entry without re-reading holes or re-baking NormalAo
        List<TerrainTriangle> virtualTris = [], importedTris = [];
        Double3 triMin = new(41.0 * 1.5, -100.0, 94.0 * 1.5), triMax = new(44.0 * 1.5, 500.0, 97.0 * 1.5);
        virtualTerrain.GetTriangles(triMin, triMax, virtualTris);
        imported.GetTriangles(triMin, triMax, importedTris);
        Assert.Equal((3 * 3 - 1) * 2, virtualTris.Count);
        Assert.Equal(importedTris, virtualTris);
        Assert.Equal(2, source.HeightFills);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(1, source.SurfaceFills);

        // Full GetPage reuses the cached layers directly with zero additional source calls
        TerrainPage upgraded = RequirePage(virtualTerrain, new TerrainPageKey(0, 0, 0));
        TerrainPage referencePage = RequirePage(imported, new TerrainPageKey(0, 0, 0));
        Assert.Equal(referencePage.Heights, upgraded.Heights);
        Assert.Equal(referencePage.NormalAo, upgraded.NormalAo);
        Assert.Equal(referencePage.Holes, upgraded.Holes);
        Assert.Equal(2, source.HeightFills);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(1, source.SurfaceFills);
    }

    [Fact]
    public void ReadPage_ReusesGeometryCacheWithoutPinningNormalAoOrSurface()
    {
        ProceduralLargeSource source = new(256);
        using TerrainData terrain = TerrainData.Create(source, cacheCapacity: 4);

        Assert.True(terrain.TryGetHeight(new Double2(20, 20), out _));
        Assert.Equal(1, source.PageSizeHeightFills);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(0, source.SurfaceFills);

        // ReadPage reuses cached heights/holes (zero extra 131x131 height or hole fills) without retaining NormalAo/surface
        Assert.NotNull(terrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(1, source.PageSizeHeightFills);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(2, source.HeightFills);
        Assert.Equal(1, source.SurfaceFills);

        Assert.NotNull(terrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(1, source.PageSizeHeightFills);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(3, source.HeightFills);
        Assert.Equal(2, source.SurfaceFills);

        // Once GetPage caches the full page, subsequent ReadPage hits the cache with zero source calls
        Assert.NotNull(terrain.GetPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(4, source.HeightFills);
        Assert.Equal(3, source.SurfaceFills);
        Assert.NotNull(terrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(4, source.HeightFills);
        Assert.Equal(3, source.SurfaceFills);
    }

    [Fact]
    public void LruEviction_RetainsRecentlyTouchedPage_AndReadPageBypassesCache()
    {
        ProceduralLargeSource source = new(4096);
        using TerrainData terrain = TerrainData.Create(source, cacheCapacity: 3);

        TerrainPageKey k0 = new(0, 0, 0), k1 = new(0, 1, 0), k2 = new(0, 2, 0), k3 = new(0, 3, 0);
        Assert.True(terrain.TryGetHeight(new Double2(10, 10), out _));
        Assert.True(terrain.TryGetHeight(new Double2(138, 10), out _));
        Assert.True(terrain.TryGetHeight(new Double2(266, 10), out _));

        // Touching k0 makes k1 the least recently used entry, so loading k3 must evict k1 rather than k0
        Assert.True(terrain.TryGetHeight(new Double2(10, 10), out _));
        Assert.True(terrain.TryGetHeight(new Double2(394, 10), out _));
        Assert.True(terrain.IsLoaded(k0));
        Assert.False(terrain.IsLoaded(k1));
        Assert.True(terrain.IsLoaded(k2));
        Assert.True(terrain.IsLoaded(k3));

        for (int p = 10; p < 16; p++)
            Assert.NotNull(terrain.ReadPage(new TerrainPageKey(0, p, 0)));
        Assert.Equal(3, terrain.PageKeys.Count(terrain.IsLoaded));
    }

    [Fact]
    public async Task SetInterest_ExpandsCapacityForWantedL0Pages_AndKeepsCoarsePages()
    {
        ProceduralLargeSource source = new(4096);
        using TerrainData terrain = TerrainData.Create(source, cacheCapacity: 3);

        TerrainPageKey keptL0 = new(0, 0, 0), evictedL0 = new(0, 7, 0), coarse = new(1, 0, 0);
        Assert.True(terrain.TryGetHeight(new Double2(10, 10), out _));
        Assert.True(terrain.TryGetHeight(new Double2(7 * 128 + 10, 10), out _));
        Assert.NotNull(terrain.GetPage(coarse));

        // A radius of 200 m around (128, 128) covers more than 3 L0 pages (capacity = 3), proving _interestCapacity expansion
        await terrain.SetInterest([new Double3(128, 0, 128)], 200);
        TerrainPageKey[] loadedL0 = terrain.PageKeys.Where(k => k.Level == 0 && terrain.IsLoaded(k)).ToArray();
        Assert.True(loadedL0.Length >= 4, $"Expected at least 4 wanted L0 pages, got {loadedL0.Length}.");
        Assert.True(terrain.IsLoaded(keptL0));
        Assert.False(terrain.IsLoaded(evictedL0));

        // When capacity fits, a smaller SetInterest evicts unwanted L0 pages while leaving coarse pages loaded
        Assert.NotNull(terrain.GetPage(coarse));
        await terrain.SetInterest([new Double3(10, 0, 10)], 10);
        Assert.True(terrain.IsLoaded(keptL0));
        Assert.True(terrain.IsLoaded(coarse));
        Assert.False(terrain.IsLoaded(new TerrainPageKey(0, 1, 1)));

        terrain.Unload(keptL0);
        Assert.False(terrain.IsLoaded(keptL0));
    }

    [Fact]
    public void InvalidateRegion_SurfaceChannels_RefreshWithoutRebakingHeightsOrNormalAo()
    {
        TerrainHeader header = new() { Spacing = 1, Bottom = 0, Range = 100, QuadsX = 256, QuadsZ = 256, Levels = 2, SplatLevels = 2, SplatMaps = 1, Details = 1 };
        ConstantSource sourceA = new(header, 32768, layer1Weight: 40, detail0: 20);
        ConstantSource sourceB = new(header, 32768, layer1Weight: 200, detail0: 180);
        using TerrainData terrain = TerrainData.Create(sourceA);

        TerrainPageKey key = new(0, 0, 0);
        TerrainPage initial = RequirePage(terrain, key);
        byte[] initialNormalAo = initial.NormalAo;

        sourceB.ResetCounters();
        terrain.SetSource(sourceB, 10, 10, 20, 20, TerrainPageLayers.Splat | TerrainPageLayers.Details, bakeOcclusion: false, treesChanged: false);
        Assert.True(terrain.TryGetLayerWeight(new Double2(15, 15), 1, out float updatedWeight));
        Assert.Equal(200f / 255f, updatedWeight, 3);
        Assert.True(terrain.TryGetDetailDensity(new Double2(15, 15), 0, out float updatedDetail));
        Assert.Equal(180f / 255f, updatedDetail, 3);
        Assert.Equal(0, sourceB.HeightFills);
        Assert.Equal(1, sourceB.SurfaceFills);

        // NormalAo survived surface-only invalidation without re-baking heights
        TerrainPage afterSurface = RequirePage(terrain, key);
        Assert.Same(initialNormalAo, afterSurface.NormalAo);
        Assert.Equal(0, sourceB.HeightFills);

        // Hole invalidation updates holes and refreshes IsHole
        (TerrainHeightmap baseMap, TerrainImportSettings baseSettings) = BuildSampleWorld(129, 129, spireBoost: 0);
        bool[] toggledHoles = (bool[])(baseMap.Holes ?? new bool[129 * 129]).Clone();
        toggledHoles[50 * 129 + 50] = true;
        TerrainHeightmap holeMap = new(129, 129, baseMap.Samples) { Holes = toggledHoles };
        MapPageSource holeBefore = new(baseMap, baseSettings, reportQuarterBounds: true, emitEmptySplat: true);
        MapPageSource holeAfter = new(holeMap, baseSettings, reportQuarterBounds: true, emitEmptySplat: true);
        using TerrainData holeTerrain = TerrainData.Create(holeBefore);
        Double2 cell = new(50.5 * 1.5, 50.5 * 1.5);
        Assert.False(holeTerrain.IsHole(cell));
        holeTerrain.SetSource(holeAfter, 50, 50, 50, 50, TerrainPageLayers.Holes, bakeOcclusion: false, treesChanged: false);
        Assert.True(holeTerrain.IsHole(cell));
        Assert.Equal(1, holeAfter.HoleFills);
    }

    [Fact]
    public void InvalidateRegion_FastOcclusion_OuterHaloDefersEviction_AndPartialFullBakeEmitsWhole()
    {
        (TerrainHeightmap baseMap, TerrainImportSettings baseSettings) = BuildSampleWorld(300, 260, spireBoost: 0);
        (TerrainHeightmap spireMap, TerrainImportSettings spireSettings) = BuildSampleWorld(300, 260, spireBoost: 180.0);
        TerrainImportSettings updatedSettings = new()
        {
            Spacing = spireSettings.Spacing,
            Bottom = spireSettings.Bottom,
            Range = spireSettings.Range,
            SplatMaxSpacing = spireSettings.SplatMaxSpacing,
            Seed = spireSettings.Seed,
            Layers = spireSettings.Layers,
            Details = spireSettings.Details,
            Trees = [.. spireSettings.Trees, new TerrainTree(1, new Double3(168.0, 0.0, 96.0), 0f, 1f, 1f, TerrainTree.White)],
        };

        MapPageSource sourceA = new(baseMap, baseSettings, reportQuarterBounds: true, emitEmptySplat: true);
        MapPageSource sourceB = new(spireMap, updatedSettings, reportQuarterBounds: true, emitEmptySplat: true);
        using TerrainData virtualTerrain = TerrainData.Create(sourceA);
        using TerrainData expectedSpire = ImportReference(spireMap, updatedSettings);

        TerrainPageKey leftKey = new(0, 0, 0), rightKey = new(0, 1, 0), farKey = new(0, 2, 1);
        Assert.NotNull(virtualTerrain.GetPage(leftKey));
        TerrainPage rightBefore = RequirePage(virtualTerrain, rightKey);
        TerrainPage farBefore = RequirePage(virtualTerrain, farKey);

        List<TerrainEdited> edits = [];
        int treeEvents = 0;
        virtualTerrain.Edited += edits.Add;
        virtualTerrain.TreesChanged += () => treeEvents++;

        sourceB.ResetCounters();
        // Spire at x = 110..114 is 14..18 samples from page (1, 0): beyond FastReach (8), within full Reach (32)
        TerrainEdited fastEdit = virtualTerrain.SetSource(sourceB, 110, 62, 114, 66, TerrainPageLayers.Ground, bakeOcclusion: false, treesChanged: false);
        Assert.Single(edits);
        Assert.True(fastEdit.Heights);
        Assert.Contains(leftKey, fastEdit.Pages);
        Assert.DoesNotContain(rightKey, fastEdit.Pages);
        Assert.DoesNotContain(farKey, fastEdit.Pages);
        Assert.Same(rightBefore, virtualTerrain.GetPage(rightKey));
        Assert.Same(farBefore, virtualTerrain.GetPage(farKey));

        // Partial bakeOcclusion: true on a slot that still holds fast AO must emit Whole so no fast-AO texels stay stale
        TerrainEdited partialFull = virtualTerrain.InvalidateRegion(10, 10, 20, 20, TerrainPageLayers.Ground, bakeOcclusion: true);
        Assert.Contains(TerrainPageArea.Whole(leftKey, TerrainPageLayers.Ground), partialFull.Areas);

        // Re-dirty with fast occlusion, verify BoxFast, then settle via BakeRegion
        sourceB.ResetCounters();
        virtualTerrain.InvalidateRegion(110, 62, 114, 66, TerrainPageLayers.Ground, bakeOcclusion: false);
        TerrainPage fastLeft = RequirePage(virtualTerrain, leftKey);
        TerrainPage expectedLeft = RequirePage(expectedSpire, leftKey);
        TerrainPage expectedRight = RequirePage(expectedSpire, rightKey);
        Assert.Equal(TerrainPage.Size + 2 * TerrainBake.FastReach, sourceB.MaxHeightFillWidth);
        Assert.Equal(expectedLeft.Heights, fastLeft.Heights);
        Assert.NotEqual(expectedLeft.NormalAo, fastLeft.NormalAo);

        sourceB.ResetCounters();
        TerrainEdited fullBake = virtualTerrain.BakeRegion(110, 62, 114, 66);
        Assert.False(fullBake.Heights);
        Assert.Contains(leftKey, fullBake.Pages);
        Assert.Contains(rightKey, fullBake.Pages);
        Assert.DoesNotContain(farKey, fullBake.Pages);
        Assert.All(fullBake.Areas, area => Assert.Equal(TerrainPageArea.Whole(area.Key, TerrainPageLayers.Ground), area));
        Assert.Equal(expectedLeft.NormalAo, RequirePage(virtualTerrain, leftKey).NormalAo);
        Assert.Equal(expectedRight.NormalAo, RequirePage(virtualTerrain, rightKey).NormalAo);
        Assert.Empty(virtualTerrain.BakeRegion(110, 62, 114, 66).Areas);

        virtualTerrain.SetSource(sourceB, ReadOnlySpan<TerrainDirtyRegion>.Empty, bakeOcclusion: false, treesChanged: true);
        Assert.Equal(1, treeEvents);
        Assert.Equal(3, virtualTerrain.Trees.Count);
    }

    [Fact]
    public void MultiRegionSetSource_Validation_ModeGuards_AndDispose()
    {
        TerrainHeader valid = new() { Spacing = 1.0, Bottom = 0.0, Range = 100.0, QuadsX = 128, QuadsZ = 128, Levels = 1, SplatLevels = 1 };
        Assert.Throws<ArgumentOutOfRangeException>(() => TerrainData.Create(new ThrowingSource(valid, false, false), cacheCapacity: 0));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { SplatLevels = 0 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Spacing = double.NaN }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Details = -1 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Levels = 2 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { SplatMaps = TerrainLayers.MaxLayers / 4 + 1 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Range = -1.0 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { QuadsX = 0 }, false, false)));

        // WriteQuarter preserves the empty-quarter sentinel (ushort.MaxValue, 0) used by CoarseBounds
        ushort[] sentinelBounds = new ushort[8];
        for (int q = 0; q < 4; q++)
            TerrainPageEntry.WriteQuarter(sentinelBounds, q, ushort.MaxValue, 0);
        TerrainPageEntry sentinelEntry = new() { Bounds = sentinelBounds, Offsets = [], Lengths = [] };
        sentinelEntry.ReadQuarter(0, out ushort sMin, out ushort sMax);
        Assert.Equal(ushort.MaxValue, sMin);
        Assert.Equal(0, sMax);
        Assert.Equal((ushort.MaxValue, (ushort)0), sentinelEntry.PageBounds());

        TerrainHeader world2x2 = new() { Spacing = 1.0, Bottom = 0.0, Range = 100.0, QuadsX = 256, QuadsZ = 256, Levels = 2, SplatLevels = 2, SplatMaps = 1, Details = 1 };
        ConstantSource sourceA = new(world2x2, 10000, layer1Weight: 20, detail0: 10);
        ConstantSource sourceB = new(world2x2, 40000, layer1Weight: 220, detail0: 200);
        using TerrainData terrain = TerrainData.Create(sourceA);
        Assert.Throws<ArgumentException>(() => terrain.SetSource(new ThrowingSource(valid, false, false), [], false, false));
        Assert.False(terrain.TryGetQuarterBounds(new TerrainPageKey(0, 0, 0), -1, out _, out _));
        Assert.False(terrain.TryGetQuarterBounds(new TerrainPageKey(0, 0, 0), 4, out _, out _));

        // Virtual terrain rejects in-place edit APIs
        Assert.Throws<InvalidOperationException>(() => terrain.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(10, 10), 5, 1)));
        Assert.Throws<InvalidOperationException>(() => terrain.ApplyHeightRegion(0, 0, 0, 0, [0], false));
        Assert.Throws<InvalidOperationException>(() => terrain.ApplySurfaceRegion(0, 0, 0, 0, [], [], []));
        Assert.Throws<InvalidOperationException>(() => terrain.Capture());

        // Package-backed terrain rejects virtual-only APIs
        (TerrainHeightmap pkgMap, TerrainImportSettings pkgSettings) = BuildSampleWorld(129, 129, spireBoost: 0);
        using TerrainData pkg = ImportReference(pkgMap, pkgSettings);
        Assert.Throws<InvalidOperationException>(() => pkg.SetSource(new MapPageSource(pkgMap, pkgSettings, true, false), [], false, false));
        Assert.Throws<InvalidOperationException>(() => pkg.InvalidateRegion(0, 0, 10, 10, TerrainPageLayers.Ground, false));

        // Failed SetSource leaves previous source, cached page and trees intact
        Assert.NotNull(terrain.GetPage(new TerrainPageKey(0, 0, 0)));
        Assert.Throws<InvalidOperationException>(() =>
            terrain.SetSource(new ThrowingSource(world2x2, throwBounds: true, throwTrees: false), 0, 0, 10, 10, TerrainPageLayers.Ground, false, false));
        Assert.Same(sourceA, terrain.PageSource);
        Assert.True(terrain.IsLoaded(new TerrainPageKey(0, 0, 0)));
        Assert.Throws<InvalidOperationException>(() =>
            terrain.SetSource(new ThrowingSource(world2x2, throwBounds: false, throwTrees: true), ReadOnlySpan<TerrainDirtyRegion>.Empty, false, true));
        Assert.Same(sourceA, terrain.PageSource);

        // Multi-region SetSource on 2x2 pages swaps to distinct sourceB and merges bounds/areas into one event
        List<TerrainEdited> multiEvents = [];
        terrain.Edited += multiEvents.Add;
        TerrainDirtyRegion[] regions =
        [
            new(5, 5, 15, 15, TerrainPageLayers.Ground),
            new(200, 200, 220, 220, TerrainPageLayers.Splat | TerrainPageLayers.Details),
        ];
        TerrainEdited merged = terrain.SetSource(sourceB, regions, bakeOcclusion: false, treesChanged: false);
        Assert.Same(merged, Assert.Single(multiEvents));
        Assert.Equal(TerrainPageLayers.Ground | TerrainPageLayers.Splat | TerrainPageLayers.Details, merged.Layers);
        Assert.Equal(merged.Areas.Count, merged.Areas.Select(a => a.Key).Distinct().Count());
        Assert.True(merged.Min.X <= 5 && merged.Max.X >= 220 && merged.Min.Y <= 5 && merged.Max.Y >= 220);
        Assert.True(terrain.TryGetHeight(new Double2(10, 10), out double h));
        Assert.Equal(40000 / 65535.0 * 100.0, h, 3);
        Assert.True(terrain.TryGetLayerWeight(new Double2(210, 210), 1, out float w));
        Assert.Equal(220f / 255f, w, 3);

        // Dispose stops reads and rejects mutating/export calls
        terrain.Dispose();
        sourceB.ResetCounters();
        Assert.Null(terrain.GetPage(new TerrainPageKey(0, 0, 0)));
        Assert.Null(terrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.False(terrain.TryGetHeight(new Double2(10, 10), out _));
        Assert.Equal(0, sourceB.HeightFills);
        Assert.Throws<ObjectDisposedException>(() => terrain.SetSource(sourceA, [], false, false));
        Assert.Throws<ObjectDisposedException>(() => terrain.InvalidateRegion(0, 0, 1, 1, TerrainPageLayers.Ground, false));
        using MemoryStream saved = new();
        Assert.Throws<ObjectDisposedException>(() => terrain.Save(saved));
        Assert.Throws<ObjectDisposedException>(() => terrain.Export());
    }

    [Fact]
    public async Task ConcurrentGetPageAndTryGetHeight_NeverStoresMismatchedArrays()
    {
        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(129, 129, spireBoost: 0);
        MapPageSource source = new(map, settings, reportQuarterBounds: true, emitEmptySplat: true);
        using TerrainData terrain = TerrainData.Create(source);
        TerrainPageKey key = new(0, 0, 0);

        using ManualResetEventSlim enteredSurface = new(false);
        using ManualResetEventSlim allowSurface = new(false);
        source.OnFillSurface = _ =>
        {
            if (enteredSurface.IsSet)
                return;
            enteredSurface.Set();
            Assert.True(allowSurface.Wait(GateTimeout), "Timed out waiting for surface gate.");
        };

        Task<TerrainPage?> pageTask = Task.Run(() => terrain.GetPage(key), TestContext.Current.CancellationToken);
        Assert.True(enteredSurface.Wait(GateTimeout, TestContext.Current.CancellationToken), "Worker A never entered FillSurface.");

        Assert.True(terrain.TryGetHeight(new Double2(20, 20), out _));
        allowSurface.Set();
        TerrainPage? built = await pageTask;
        Assert.NotNull(built);
        Assert.True(terrain.TryGetLayers(key, needSurface: true, needNormalAo: true, out TerrainData.PageLayers cached));
        Assert.Same(built.Heights, cached.Heights);
        Assert.Same(built.Holes, cached.Holes);
        Assert.Same(built.NormalAo, cached.NormalAo);
        Assert.Same(built.Splat, cached.Splat);
        Assert.Same(built.Details, cached.Details);
    }

    [Fact]
    public async Task ConcurrentReadDuringSetSource_NeverCachesStalePageOrBounds()
    {
        (TerrainHeightmap mapA, TerrainImportSettings settingsA) = BuildSampleWorld(129, 129, spireBoost: 0);
        (TerrainHeightmap mapB, TerrainImportSettings settingsB) = BuildSampleWorld(129, 129, spireBoost: 150.0);
        MapPageSource sourceA = new(mapA, settingsA, reportQuarterBounds: true, emitEmptySplat: true);
        MapPageSource sourceB = new(mapB, settingsB, reportQuarterBounds: true, emitEmptySplat: true);
        using TerrainData terrain = TerrainData.Create(sourceA);
        TerrainPageKey key = new(0, 0, 0);

        using ManualResetEventSlim enteredHeights = new(false);
        using ManualResetEventSlim allowHeights = new(false);
        sourceA.OnFillHeights = (_, _, _, _, _) =>
        {
            if (enteredHeights.IsSet)
                return;
            enteredHeights.Set();
            Assert.True(allowHeights.Wait(GateTimeout), "Timed out waiting for height gate.");
        };

        Task<TerrainPage?> staleTask = Task.Run(() => terrain.GetPage(key), TestContext.Current.CancellationToken);
        Assert.True(enteredHeights.Wait(GateTimeout, TestContext.Current.CancellationToken), "Worker A never entered FillHeights.");

        terrain.SetSource(sourceB, 0, 0, 128, 128, TerrainPageLayers.Ground, bakeOcclusion: true, treesChanged: false);
        Assert.True(terrain.TryGetQuarterBounds(key, 0, out double bMinBefore, out double bMaxBefore));

        allowHeights.Set();
        await staleTask;
        Assert.False(terrain.IsLoaded(key));
        Assert.True(terrain.TryGetQuarterBounds(key, 0, out double bMinAfter, out double bMaxAfter));
        Assert.Equal(bMinBefore, bMinAfter, 9);
        Assert.Equal(bMaxBefore, bMaxAfter, 9);
    }

    [Fact]
    public async Task SaveVirtual_ConcurrentInvalidation_OnlyTightensUnmodifiedPages()
    {
        TerrainHeader header = new() { Spacing = 1, Bottom = 0, Range = 100, QuadsX = 256, QuadsZ = 128, Levels = 2, SplatLevels = 1 };
        ConstantSource sourceA = new(header, 10000, layer1Weight: 0, detail0: 0);
        using TerrainData terrain = TerrainData.Create(sourceA);
        TerrainPageKey k0 = new(0, 0, 0), k1 = new(0, 1, 0);

        // Give k0 and k1 conservative wide bounds [0, 65535] while FillHeights still returns 10000
        sourceA.ReturnUnknownBounds = true;
        terrain.SetSource(sourceA, 0, 0, 256, 128, TerrainPageLayers.Ground, bakeOcclusion: true, treesChanged: false);

        using ManualResetEventSlim enteredSave = new(false);
        using ManualResetEventSlim allowSave = new(false);
        sourceA.OnFillHeights = (level, x0, _, _, _) =>
        {
            if (level == 0 && x0 < 64 && !enteredSave.IsSet)
            {
                enteredSave.Set();
                Assert.True(allowSave.Wait(GateTimeout), "Timed out waiting for SaveVirtual gate.");
            }
        };

        using MemoryStream saved = new();
        Task saveTask = Task.Run(() => terrain.Save(saved), TestContext.Current.CancellationToken);
        Assert.True(enteredSave.Wait(GateTimeout, TestContext.Current.CancellationToken), "SaveVirtual never entered page (0,0) FillHeights.");

        // Invalidate only k0 while SaveVirtual is in flight; k0 keeps unknown bounds [0, 65535] and its slot version bumps
        terrain.InvalidateRegion(0, 0, 80, 80, TerrainPageLayers.Ground, bakeOcclusion: true);
        allowSave.Set();
        await saveTask;

        // k1 was untouched during SaveVirtual so it tightened from [0, 65535] to exact [10000, 10000]
        Assert.True(terrain.TryGetQuarterSamples(k1, 0, out ushort k1Min, out ushort k1Max));
        Assert.Equal((ushort)10000, k1Min);
        Assert.Equal((ushort)10000, k1Max);
        // k0's version bumped during SaveVirtual so SaveVirtual must NOT overwrite k0 with its stale pre-invalidation snapshot
        Assert.True(terrain.TryGetQuarterSamples(k0, 0, out ushort k0Min, out ushort k0Max));
        Assert.Equal((ushort)0, k0Min);
        Assert.Equal((ushort)65535, k0Max);
    }

    [Fact]
    public async Task PackageBacked_DisposeDuringRead_ReturnsNullWithoutThrowing()
    {
        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(129, 129, spireBoost: 0);
        MemoryStream raw = new();
        TerrainImporter.Import(map, settings, raw);
        raw.Position = 0;
        GatedStream stream = new(raw);
        TerrainData terrain = TerrainData.Load(stream);

        stream.AllowRead.Reset();
        Task<TerrainPage?> readTask = Task.Run(() => terrain.ReadPage(new TerrainPageKey(0, 0, 0)), TestContext.Current.CancellationToken);
        Assert.True(stream.EnteredRead.Wait(GateTimeout, TestContext.Current.CancellationToken), "ReadPage never entered stream.Read.");

        Task disposeTask = Task.Run(terrain.Dispose, TestContext.Current.CancellationToken);
        stream.AllowRead.Set();
        TerrainPage? page = await readTask;
        await disposeTask;
        Assert.True(page == null || page.Key == new TerrainPageKey(0, 0, 0));
        Assert.Null(terrain.ReadPage(new TerrainPageKey(0, 0, 0)));
    }
}
