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
    private sealed class MapPageSource : ITerrainPageSource
    {
        private readonly TerrainHeightmap _map;
        private readonly TerrainImportSettings _settings;
        private readonly byte[]? _splat;
        private readonly byte[]? _details;
        private readonly bool _reportQuarterBounds;
        private readonly bool _emitEmptySplat;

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
        public int SynthesizedPages => Volatile.Read(ref _synthesized);
        private int _synthesized;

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
            Interlocked.Increment(ref _synthesized);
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
        // Once all finest pages have synthesized, quarter bounds at every level match exact imported bounds
        foreach (TerrainPageKey key in expected.PageKeys)
            for (int q = 0; q < 4; q++)
            {
                Assert.True(expected.TryGetQuarterBounds(key, q, out double minA, out double maxA));
                Assert.True(actual.TryGetQuarterBounds(key, q, out double minB, out double maxB));
                Assert.Equal(minA, minB, 9);
                Assert.Equal(maxA, maxB, 9);
            }
    }

    [Fact]
    public void Synthesis_Save_AndExport_MatchTerrainImporterAcrossAllLevels()
    {
        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(300, 260, spireBoost: 0);
        using TerrainData imported = ImportReference(map, settings);
        MapPageSource source = new(map, settings, reportQuarterBounds: false, emitEmptySplat: true);
        using TerrainData virtualTerrain = TerrainData.Create(source);

        // Save streams directly from the page source without pinning pages into the CPU cache
        using MemoryStream saved = new();
        virtualTerrain.Save(saved);
        Assert.DoesNotContain(virtualTerrain.PageKeys, virtualTerrain.IsLoaded);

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
    public async Task GeometryFastPath_SkipsHorizonBake_UpgradesInPlace_AndEvictsViaLruAndInterest()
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

        // GetTriangles evaluates splat weights for triangle layers without paying 195x195 horizon AO
        List<TerrainTriangle> virtualTris = [], importedTris = [];
        Double3 triMin = new(41.0 * 1.5, -100.0, 94.0 * 1.5), triMax = new(44.0 * 1.5, 500.0, 97.0 * 1.5);
        virtualTerrain.GetTriangles(triMin, triMax, virtualTris);
        imported.GetTriangles(triMin, triMax, importedTris);
        Assert.Equal((3 * 3 - 1) * 2, virtualTris.Count);
        Assert.Equal(importedTris, virtualTris);
        Assert.Equal(TerrainPage.Size, source.MaxHeightFillWidth);
        Assert.Equal(1, source.SurfaceFills);

        // Upgrading that cached page via GetPage reuses cached heights, holes and surface while baking full NormalAo
        TerrainPage upgraded = RequirePage(virtualTerrain, new TerrainPageKey(0, 0, 0));
        TerrainPage referencePage = RequirePage(imported, new TerrainPageKey(0, 0, 0));
        Assert.Equal(referencePage.Heights, upgraded.Heights);
        Assert.Equal(referencePage.NormalAo, upgraded.NormalAo);
        Assert.Equal(referencePage.Holes, upgraded.Holes);
        Assert.Equal(TerrainPage.Size + 2 * TerrainBake.Reach, source.MaxHeightFillWidth);
        Assert.Equal(1, source.HoleFills);
        Assert.Equal(1, source.SurfaceFills);

        // Direct GetPage on another page still supplies splats and details for full-page callers
        TerrainPage detailPage = RequirePage(virtualTerrain, new TerrainPageKey(0, 1, 0));
        Assert.NotNull(detailPage.Details);
        Assert.True(detailPage.Density(0, TerrainPage.Index(20, 30)) > 0f);
        Assert.True(detailPage.Weight(2, TerrainPage.Index(20, 30)) > 0f);

        // ReadPage on a geometry-cached page reuses cached heights without retaining NormalAo/surface in the cache
        ProceduralLargeSource probeSource = new(256);
        using TerrainData probeTerrain = TerrainData.Create(probeSource, cacheCapacity: 4);
        Assert.True(probeTerrain.TryGetHeight(new Double2(20, 20), out _));
        Assert.Equal(1, probeSource.SynthesizedPages);
        Assert.NotNull(probeTerrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        // ReadPage baked NormalAo (1 grid fill), and a second ReadPage still synthesizes NormalAo because ReadPage did not bloat the geometry cache
        Assert.Equal(2, probeSource.SynthesizedPages);
        Assert.NotNull(probeTerrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(3, probeSource.SynthesizedPages);
        // Once GetPage caches the full page, subsequent ReadPage hits the cached full page with zero synthesis
        Assert.NotNull(probeTerrain.GetPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(4, probeSource.SynthesizedPages);
        Assert.NotNull(probeTerrain.ReadPage(new TerrainPageKey(0, 0, 0)));
        Assert.Equal(4, probeSource.SynthesizedPages);

        // Bounded LRU cache (capacity 3) evicts older pages instead of pinning the whole world
        ProceduralLargeSource hugeSource = new(4096);
        using TerrainData huge = TerrainData.Create(hugeSource, cacheCapacity: 3);
        Assert.Equal(0, hugeSource.SynthesizedPages);
        for (int p = 0; p < 8; p++)
            Assert.True(huge.TryGetHeight(new Double2(p * 128 + 10, 10), out _));
        Assert.Equal(3, huge.PageKeys.Count(huge.IsLoaded));
        Assert.False(huge.IsLoaded(new TerrainPageKey(0, 0, 0)));
        Assert.True(huge.IsLoaded(new TerrainPageKey(0, 7, 0)));

        // Streaming ReadPage across pages does not insert into the CPU cache
        for (int p = 10; p < 16; p++)
            Assert.NotNull(huge.ReadPage(new TerrainPageKey(0, p, 0)));
        Assert.Equal(3, huge.PageKeys.Count(huge.IsLoaded));

        // SetInterest unloads pages outside the interest radius and preloads pages inside
        await huge.SetInterest([new Double3(64, 0, 64)], 10);
        Assert.Equal([new TerrainPageKey(0, 0, 0)], huge.PageKeys.Where(huge.IsLoaded).ToArray());
        huge.Unload(new TerrainPageKey(0, 0, 0));
        Assert.DoesNotContain(huge.PageKeys, huge.IsLoaded);
    }

    [Fact]
    public void SetSource_AndInvalidateRegion_FastBakeThenUpgradeViaBakeRegion()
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

        // Warm page (0, 0) and neighbor page (1, 0) across the x = 128 seam, plus offscreen page (2, 1)
        TerrainPageKey leftKey = new(0, 0, 0), rightKey = new(0, 1, 0), farKey = new(0, 2, 1);
        Assert.NotNull(virtualTerrain.GetPage(leftKey));
        Assert.NotNull(virtualTerrain.GetPage(rightKey));
        TerrainPage farBefore = RequirePage(virtualTerrain, farKey);

        List<TerrainEdited> edits = [];
        int treeEvents = 0;
        virtualTerrain.Edited += edits.Add;
        virtualTerrain.TreesChanged += () => treeEvents++;

        using TerrainDetailInstances details = new(virtualTerrain, [new TerrainDetailPrototype()]);
        using TerrainTreeInstances trees = new(virtualTerrain);
        int detailCellEvents = 0, treeCellEvents = 0;
        details.Changed += (_, _) => detailCellEvents++;
        trees.Changed += (_, _) => treeCellEvents++;

        sourceB.ResetCounters();
        // Spire at x = 110..114 is 14..18 samples from page (1, 0): beyond FastReach (8), within full Reach (32)
        TerrainEdited fastEdit = virtualTerrain.SetSource(sourceB, 110, 62, 114, 66, TerrainPageLayers.Ground, bakeOcclusion: false, treesChanged: false);
        Assert.Single(edits);
        Assert.True(fastEdit.Heights);
        Assert.Equal(TerrainPageLayers.Ground, fastEdit.Layers);
        Assert.Contains(leftKey, fastEdit.Pages);
        Assert.DoesNotContain(rightKey, fastEdit.Pages);
        Assert.DoesNotContain(farKey, fastEdit.Pages);
        Assert.Equal(0, treeEvents);
        Assert.Equal(1, detailCellEvents);
        Assert.Equal(1, treeCellEvents);

        // Untouched offscreen page stays cached untouched; dirty page synthesizes with BoxFast (147x147)
        Assert.Same(farBefore, virtualTerrain.GetPage(farKey));
        Assert.Equal(0, sourceB.HeightFills);
        TerrainPage fastLeft = RequirePage(virtualTerrain, leftKey);
        TerrainPage expectedLeft = RequirePage(expectedSpire, leftKey);
        TerrainPage expectedRight = RequirePage(expectedSpire, rightKey);
        Assert.Equal(TerrainPage.Size + 2 * TerrainBake.FastReach, sourceB.MaxHeightFillWidth);
        Assert.Equal(expectedLeft.Heights, fastLeft.Heights);
        Assert.NotEqual(expectedLeft.NormalAo, fastLeft.NormalAo);

        // Settled BakeRegion upgrades both (0, 0) and seam-neighbor (1, 0) to full 32-sample horizon AO without height notifications
        sourceB.ResetCounters();
        TerrainEdited fullBake = virtualTerrain.BakeRegion(110, 62, 114, 66);
        Assert.Equal(2, edits.Count);
        Assert.False(fullBake.Heights);
        Assert.Equal(TerrainPageLayers.Ground, fullBake.Layers);
        Assert.Contains(leftKey, fullBake.Pages);
        Assert.Contains(rightKey, fullBake.Pages);
        Assert.DoesNotContain(farKey, fullBake.Pages);
        Assert.Equal(1, detailCellEvents);
        Assert.Equal(1, treeCellEvents);

        TerrainPage fullLeft = RequirePage(virtualTerrain, leftKey);
        TerrainPage fullRight = RequirePage(virtualTerrain, rightKey);
        Assert.Equal(TerrainPage.Size + 2 * TerrainBake.Reach, sourceB.MaxHeightFillWidth);
        Assert.Equal(expectedLeft.NormalAo, fullLeft.NormalAo);
        Assert.Equal(expectedRight.NormalAo, fullRight.NormalAo);

        // Repeat BakeRegion on an already-baked region is a no-op
        Assert.Empty(virtualTerrain.BakeRegion(110, 62, 114, 66).Areas);
        Assert.Equal(2, edits.Count);

        // Tree updates reload trees and notify TreesChanged
        virtualTerrain.SetSource(sourceB, treesChanged: true);
        Assert.Equal(1, treeEvents);
        Assert.Equal(3, virtualTerrain.Trees.Count);

        // Surface-only invalidation preserves cached heights so geometry queries pay zero height re-evaluations
        Assert.True(virtualTerrain.TryGetHeight(new Double2(20.0, 20.0), out _));
        sourceB.ResetCounters();
        virtualTerrain.InvalidateRegion(10, 10, 20, 20, TerrainPageLayers.Splat, bakeOcclusion: false);
        Assert.True(virtualTerrain.TryGetHeight(new Double2(20.0, 20.0), out _));
        Assert.Equal(0, sourceB.HeightFills);

        // Settled BakeRegion emits Whole page areas so GPU slices streamed while FastOcclusion was active refresh completely
        Assert.All(fullBake.Areas, area => Assert.Equal(TerrainPageArea.Whole(area.Key, TerrainPageLayers.Ground), area));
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

    [Fact]
    public void Validation_AndExceptionSafety_LeaveTerrainConsistent()
    {
        TerrainHeader valid = new() { Spacing = 1.0, Bottom = 0.0, Range = 100.0, QuadsX = 128, QuadsZ = 128, Levels = 1, SplatLevels = 1 };
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { SplatLevels = 0 }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Spacing = double.NaN }, false, false)));
        Assert.Throws<ArgumentException>(() => TerrainData.Create(new ThrowingSource(valid with { Details = -1 }, false, false)));

        (TerrainHeightmap map, TerrainImportSettings settings) = BuildSampleWorld(129, 129, spireBoost: 0);
        MapPageSource good = new(map, settings, reportQuarterBounds: true, emitEmptySplat: false);
        using TerrainData terrain = TerrainData.Create(good);
        Assert.False(terrain.TryGetQuarterBounds(new TerrainPageKey(0, 0, 0), -1, out _, out _));
        Assert.False(terrain.TryGetQuarterBounds(new TerrainPageKey(0, 0, 0), 4, out _, out _));

        // Failed SetSource leaves previous source, cached page and trees intact
        Assert.NotNull(terrain.GetPage(new TerrainPageKey(0, 0, 0)));
        int treesBefore = terrain.Trees.Count;
        Assert.Throws<InvalidOperationException>(() =>
            terrain.SetSource(new ThrowingSource(good.Header, throwBounds: true, throwTrees: false), 0, 0, 10, 10, TerrainPageLayers.Ground, false, false));
        Assert.Same(good, terrain.PageSource);
        Assert.True(terrain.IsLoaded(new TerrainPageKey(0, 0, 0)));
        Assert.Throws<InvalidOperationException>(() =>
            terrain.SetSource(new ThrowingSource(good.Header, throwBounds: false, throwTrees: true), treesChanged: true));
        Assert.Same(good, terrain.PageSource);
        Assert.Equal(treesBefore, terrain.Trees.Count);

        // Atomic multi-region SetSource emits a single merged Edited event and TryGetQuarterSamples returns raw 16-bit bounds independent of Position
        terrain.Position = new Double3(10, 500, -20);
        Assert.True(terrain.TryGetQuarterSamples(new TerrainPageKey(0, 0, 0), 0, out ushort rawMin, out ushort rawMax));
        Assert.True(rawMin <= rawMax);
        Assert.True(terrain.TryGetQuarterBounds(new TerrainPageKey(0, 0, 0), 0, out double worldMin, out double worldMax));
        Assert.Equal(terrain.Header.Bottom + 500 + rawMin / 65535.0 * terrain.Header.Range, worldMin, 9);
        Assert.Equal(terrain.Header.Bottom + 500 + rawMax / 65535.0 * terrain.Header.Range, worldMax, 9);

        List<TerrainEdited> multiEvents = [];
        terrain.Edited += multiEvents.Add;
        TerrainDirtyRegion[] regions =
        [
            new(5, 5, 15, 15, TerrainPageLayers.Ground),
            new(80, 80, 95, 95, TerrainPageLayers.Splat | TerrainPageLayers.Details),
        ];
        TerrainEdited merged = terrain.SetSource(good, regions, bakeOcclusion: false, treesChanged: false);
        Assert.Same(merged, Assert.Single(multiEvents));
        Assert.Equal(TerrainPageLayers.Ground | TerrainPageLayers.Splat | TerrainPageLayers.Details, merged.Layers);
    }
}
