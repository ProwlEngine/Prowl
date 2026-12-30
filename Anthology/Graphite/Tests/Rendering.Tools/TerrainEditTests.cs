using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tools.Tests;

public sealed class TerrainEditTests
{
    private const int Size = 300;

    private static readonly TerrainHeightmap s_rolling = Rolling();

    // Layer 0 below 25 m and layer 1 above, two more layers left empty, and one detail prototype grown nowhere
    private static readonly TerrainImportSettings s_settings = new()
    {
        Spacing = 1.0,
        Bottom = -100.0,
        Range = 655.35,
        Layers = [Weights((x, z) => Low(x, z) ? (byte)255 : (byte)0), Weights((x, z) => Low(x, z) ? (byte)0 : (byte)255), Weights((x, z) => 0), Weights((x, z) => 0)],
        Details = [Weights((x, z) => 0)],
    };

    private static bool Low(int x, int z) => s_rolling.Samples[z * Size + x] * 0.01 - 100.0 < 25.0;

    private static TerrainWeightMap Weights(Func<int, int, byte> value)
    {
        byte[] values = new byte[Size * Size];
        for (int z = 0; z < Size; z++)
            for (int x = 0; x < Size; x++)
                values[z * Size + x] = value(x, z);
        return new TerrainWeightMap(Size, Size, values);
    }

    private static TerrainHeightmap Map(Func<int, int, ushort> sample)
    {
        ushort[] samples = new ushort[Size * Size];
        for (int z = 0; z < Size; z++)
            for (int x = 0; x < Size; x++)
                samples[z * Size + x] = sample(x, z);
        return new TerrainHeightmap(Size, Size, samples);
    }

    private static TerrainHeightmap Rolling() => Map(RollingSample);

    private static ushort RollingSample(int x, int z) =>
        (ushort)Math.Round((20.0 + Math.Sin(x * 0.05) * 6.0 + Math.Cos(z * 0.07) * 4.0 + 100.0) / 655.35 * 65535.0);

    private static TerrainData Load(TerrainHeightmap map)
    {
        MemoryStream stream = new();
        TerrainImporter.Import(map, s_settings, stream);
        stream.Position = 0;
        return TerrainData.Load(stream);
    }

    private static TerrainEdit[] Edits =>
    [
        new(TerrainBrush.Raise, new Double2(140, 150), 18, 6),
        new(TerrainBrush.Crater, new Double2(150, 140), 12, 5),
        new(TerrainBrush.Flatten, new Double2(120, 130), 10, 0.8, 18),
        new(TerrainBrush.Smooth, new Double2(150, 140), 15, 0.7),
        new(TerrainBrush.Raise, new Double2(298, 2), 9, -4),
    ];

    // The finest samples of a terrain as a heightmap, read back from its level 0 pages
    private static TerrainHeightmap Finest(TerrainData data)
    {
        return Map((x, z) =>
        {
            int px = Math.Min(x / TerrainPage.Quads, data.PagesAt(0).X - 1), pz = Math.Min(z / TerrainPage.Quads, data.PagesAt(0).Z - 1);
            TerrainPage page = data.GetPage(new TerrainPageKey(0, px, pz))!;
            return page.Heights[TerrainPage.Index(x - px * TerrainPage.Quads, z - pz * TerrainPage.Quads)];
        });
    }

    [Fact]
    public void Edits_AreTheSameEveryTime()
    {
        using TerrainData a = Load(Rolling()), b = Load(Rolling());
        foreach (TerrainEdit edit in Edits.Concat(SurfaceEdits))
        {
            a.Apply(edit);
            b.Apply(edit);
        }
        foreach (TerrainPageKey key in a.PageKeys)
        {
            Assert.Equal(a.GetPage(key)!.Heights, b.GetPage(key)!.Heights);
            Assert.Equal(a.GetPage(key)!.NormalAo, b.GetPage(key)!.NormalAo);
            Assert.Equal(a.GetPage(key)!.Splat, b.GetPage(key)!.Splat);
            Assert.Equal(a.GetPage(key)!.Holes, b.GetPage(key)!.Holes);
            Assert.Equal(a.GetPage(key)!.Details, b.GetPage(key)!.Details);
        }
    }

    // Every level, normal, occlusion and bound after the edits is what importing the edited heights gives
    [Fact]
    public void Edits_MatchImportingTheEditedHeights()
    {
        using TerrainData edited = Load(Rolling());
        foreach (TerrainEdit edit in Edits)
            edited.Apply(edit);
        using TerrainData fresh = Load(Finest(edited));
        foreach (TerrainPageKey key in fresh.PageKeys)
        {
            Assert.True(fresh.GetPage(key)!.Heights.AsSpan().SequenceEqual(edited.GetPage(key)!.Heights), $"heights {key}");
            Assert.True(fresh.GetPage(key)!.NormalAo.AsSpan().SequenceEqual(edited.GetPage(key)!.NormalAo), $"normals {key}");
            for (int q = 0; q < 4; q++)
            {
                Assert.True(fresh.TryGetQuarterBounds(key, q, out double freshMin, out double freshMax));
                Assert.True(edited.TryGetQuarterBounds(key, q, out double min, out double max));
                Assert.Equal(freshMin, min, 9);
                Assert.Equal(freshMax, max, 9);
            }
        }
    }

    // The edited pages stay when the terrain lets go of pages, so the edit is not lost to a reload from the package
    [Fact]
    public void EditedPages_SurviveUnloading()
    {
        using TerrainData data = Load(Rolling());
        data.Apply(new TerrainEdit(TerrainBrush.Crater, new Double2(60, 60), 10, 6));
        Assert.True(data.TryGetHeight(new Double2(60, 60), out double crater));
        data.Unload(new TerrainPageKey(0, 0, 0));
        data.SetInterest([new Double3(1000, 0, 1000)], 1).Wait(TestContext.Current.CancellationToken);
        Assert.True(data.TryGetHeight(new Double2(60, 60), out double again));
        Assert.Equal(crater, again);
    }

    private static TerrainEdit[] SurfaceEdits =>
    [
        new(TerrainBrush.Raise, new Double2(140, 150), 18, 6),
        new(TerrainBrush.Paint, new Double2(145, 150), 9, 0.8, Layer: 3),
        new(TerrainBrush.Hole, new Double2(290, 290), 6, 1),
        new(TerrainBrush.Detail, new Double2(150, 140), 12, 0.4),
    ];

    private static void AssertSamePages(TerrainData a, TerrainData b)
    {
        Assert.Equal(a.Header, b.Header);
        foreach (TerrainPageKey key in a.PageKeys)
        {
            TerrainPage x = a.GetPage(key)!, y = b.GetPage(key)!;
            Assert.Equal(x.Heights, y.Heights);
            Assert.Equal(x.NormalAo, y.NormalAo);
            Assert.Equal(x.Splat, y.Splat);
            Assert.Equal(x.Holes?.Any(h => h != 0) == true ? x.Holes : null, y.Holes?.Any(h => h != 0) == true ? y.Holes : null);
            Assert.Equal(x.Details?.Any(d => d != 0) == true ? x.Details : null, y.Details?.Any(d => d != 0) == true ? y.Details : null);
            for (int q = 0; q < 4; q++)
            {
                a.TryGetQuarterBounds(key, q, out double minA, out double maxA);
                b.TryGetQuarterBounds(key, q, out double minB, out double maxB);
                Assert.Equal((minA, maxA), (minB, maxB));
            }
        }
    }

    // Brushes over the world's edges leave every level as importing the edited terrain gives it, aprons past the edge included
    [Fact]
    public void EditsAtTheEdges_MatchImportingThem()
    {
        using TerrainData data = Load(Rolling());
        foreach (Double2 at in (Double2[])[new(0, 0), new(299, 299), new(0, 200), new(128, 299)])
        {
            data.Apply(new TerrainEdit(TerrainBrush.Raise, at, 14, 5));
            data.Apply(new TerrainEdit(TerrainBrush.Paint, at, 11, 0.7, Layer: 2));
            data.Apply(new TerrainEdit(TerrainBrush.Hole, at, 6, 1));
            data.Apply(new TerrainEdit(TerrainBrush.Detail, at, 9, 0.6));
        }
        TerrainExport export = data.Export();
        MemoryStream stream = new();
        TerrainImporter.Import(export.Heights, export.Settings, stream);
        stream.Position = 0;
        using TerrainData fresh = TerrainData.Load(stream);
        AssertSamePages(data, fresh);
    }

    [Fact]
    public void Edit_ReportsOnlyWhatItChanged()
    {
        using TerrainData data = Load(Rolling());
        TerrainPage before = data.GetPage(new TerrainPageKey(0, 0, 0))!;
        TerrainEdited painted = data.Apply(new TerrainEdit(TerrainBrush.Paint, new Double2(60, 60), 5, 1, Layer: 2));
        TerrainPageArea area = painted.Areas.Single(a => a.Key.Level == 0);
        Assert.Equal(TerrainPageLayers.Splat, painted.Layers);
        Assert.InRange(area.X0, 54, 60);
        Assert.InRange(area.X1, 60, 66);
        Assert.Same(before.Heights, data.GetPage(new TerrainPageKey(0, 0, 0))!.Heights);

        Assert.Empty(data.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(60, 60), 5, 0)).Areas);
    }

    [Fact]
    public void Save_KeepsEditsAndTrees()
    {
        using TerrainData data = Load(Rolling());
        foreach (TerrainEdit edit in SurfaceEdits)
            data.Apply(edit);
        data.AddTree(new TerrainTree(1, new Double3(10, 20, 30), 0.5f, 1.2f, 0.9f, TerrainTree.White));
        MemoryStream stream = new();
        data.Save(stream);
        stream.Position = 0;
        using TerrainData saved = TerrainData.Load(stream);
        AssertSamePages(data, saved);
        Assert.Equal(data.Trees, saved.Trees);

        TerrainExport export = data.Export();
        MemoryStream rebuiltStream = new();
        TerrainImporter.Import(export.Heights, export.Settings, rebuiltStream);
        rebuiltStream.Position = 0;
        using TerrainData rebuilt = TerrainData.Load(rebuiltStream);
        AssertSamePages(data, rebuilt);
    }

    [Fact]
    public void Restore_PutsBackWhatWasCaptured_AndSaysWhichPagesChanged()
    {
        using TerrainData data = Load(Rolling()), untouched = Load(Rolling());
        TerrainState before = data.Capture();
        Assert.True(data.TryGetHeight(new Double2(140, 150), out double ground));
        TerrainEdited lifted = data.Apply(SurfaceEdits[0]);
        foreach (TerrainEdit edit in SurfaceEdits.Skip(1))
            data.Apply(edit);
        Assert.True(data.TryGetHeight(new Double2(140, 150), out double raisedHeight));
        Assert.Equal(ground + 6, raisedHeight, 2);
        Assert.Contains(lifted.Pages, k => k.Level == data.Levels - 1);
        data.AddTree(new TerrainTree(0, new Double3(5, 0, 5), 0, 1, 1, TerrainTree.White));
        TerrainState after = data.Capture();
        using TerrainData edited = Load(Rolling());
        foreach (TerrainEdit edit in SurfaceEdits)
            edited.Apply(edit);

        List<TerrainEdited> raised = new();
        data.Edited += raised.Add;
        data.Restore(before);
        AssertSamePages(untouched, data);
        Assert.Empty(data.Trees);
        Assert.Contains(new TerrainPageKey(0, 1, 1), raised.Single().Pages);

        data.Restore(after);
        AssertSamePages(edited, data);
        Assert.Single(data.Trees);
    }

    // The finest samples of a box, both ends included, each lifted by an amount
    private static ushort[] Lifted(TerrainData data, int i0, int j0, int i1, int j1, int amount)
    {
        ushort[] region = new ushort[(i1 - i0 + 1) * (j1 - j0 + 1)];
        data.ReadHeightRegion(i0, j0, i1, j1, region);
        return Array.ConvertAll(region, h => (ushort)Math.Clamp(h + amount, 0, 65535));
    }

    /// <summary>A box over a page border reads each sample once, and past the world's edge it repeats the edge.</summary>
    [Fact]
    public void ReadHeightRegion_CrossesPages_AndHoldsTheEdge()
    {
        using TerrainData data = Load(Rolling());
        ushort[] region = Lifted(data, 120, 122, 140, 138, 0);
        for (int z = 122; z <= 138; z++)
            for (int x = 120; x <= 140; x++)
                Assert.Equal(RollingSample(x, z), region[(z - 122) * 21 + x - 120]);

        ushort[] corner = Lifted(data, -2, 298, 1, 301, 0);
        for (int z = 298; z <= 301; z++)
            for (int x = -2; x <= 1; x++)
                Assert.Equal(RollingSample(Math.Max(x, 0), Math.Min(z, Size - 1)), corner[(z - 298) * 4 + x + 2]);

        Assert.All(Lifted(data, 900, 900, 903, 903, 0), height => Assert.Equal(RollingSample(Size - 1, Size - 1), height));
        Assert.All(Lifted(data, -903, -903, -900, -900, 0), height => Assert.Equal(RollingSample(0, 0), height));
    }

    /// <summary>Writing heights gives the same pages as importing them, over page borders and past the world's edge.</summary>
    [Theory]
    [InlineData(110, 115, 160, 165)]
    [InlineData(-6, 270, 20, 310)]
    public void ApplyHeightRegion_MatchesImportingTheEditedHeights(int i0, int j0, int i1, int j1)
    {
        using TerrainData edited = Load(Rolling());
        edited.ApplyHeightRegion(i0, j0, i1, j1, Lifted(edited, i0, j0, i1, j1, 800), bakeOcclusion: true);
        Assert.True(edited.TryGetHeight(new Double2((Math.Max(i0, 0) + i1) / 2, j0 + 10), out double height));
        Assert.Equal((RollingSample((Math.Max(i0, 0) + i1) / 2, j0 + 10) + 800) * 0.01 - 100.0, height, 6);
        using TerrainData fresh = Load(Finest(edited));
        AssertSamePages(fresh, edited);
    }

    /// <summary>The quick occlusion is all that is left to bake, so baking the box afterwards gives what importing would.</summary>
    [Fact]
    public void BakeRegion_AfterAQuickEdit_MatchesImportingTheEditedHeights()
    {
        using TerrainData edited = Load(Rolling());
        edited.ApplyHeightRegion(120, 120, 148, 148, Lifted(edited, 120, 120, 148, 148, 1200), bakeOcclusion: false);
        using TerrainDetailInstances grass = new(edited, [new TerrainDetailPrototype()]);
        using TerrainTreeInstances trees = new(edited);
        int placed = 0;
        grass.Changed += (_, _) => placed++;
        trees.Changed += (_, _) => placed++;
        // Shading alone, so nothing that follows the heights does any work for it
        TerrainEdited baked = edited.BakeRegion(120, 120, 148, 148);
        Assert.False(baked.Heights);
        Assert.Equal(TerrainPageLayers.Ground, baked.Layers);
        Assert.Equal(0, placed);
        using TerrainData fresh = Load(Finest(edited));
        AssertSamePages(fresh, edited);
    }

    /// <summary>Edits of a derived terrain never reach its source, whose own edits show wherever the derived one is untouched.</summary>
    [Fact]
    public void DerivedTerrain_LeavesItsSourceAlone_AndFollowsItWhereUntouched()
    {
        using TerrainData source = Load(Rolling()), untouched = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        AssertSamePages(source, derived);
        derived.ApplyHeightRegion(130, 130, 150, 150, Lifted(derived, 130, 130, 150, 150, 2000), bakeOcclusion: true);
        AssertSamePages(untouched, source);

        List<TerrainEdited> raised = [];
        derived.Edited += raised.Add;
        Double2 at = new(280, 20);
        Assert.True(source.TryGetHeight(at, out double before));
        derived.NotifySourceEdited(source.Apply(new TerrainEdit(TerrainBrush.Raise, at, 6, 5)));
        Assert.True(derived.TryGetHeight(at, out double after));
        Assert.Equal(before + 5, after, 2);
        Assert.Contains(new TerrainPageKey(0, 2, 0), raised.Single().Pages);
        Assert.True(derived.IsEdited(new TerrainPageKey(0, 2, 0)));
    }

    /// <summary>An edit of the source under a page the derived terrain changed leaves every level right once its heights are written again.</summary>
    [Fact]
    public void DerivedTerrain_WritingTheSourcesNewHeights_MatchesImportingThem()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        derived.ApplyHeightRegion(130, 130, 150, 150, Lifted(derived, 130, 130, 150, 150, 2000), bakeOcclusion: true);
        foreach (Double2 at in new[] { new Double2(20, 20), new Double2(280, 20) })
        {
            derived.NotifySourceEdited(source.Apply(new TerrainEdit(TerrainBrush.Raise, at, 6, 5)));
            int i0 = (int)at.X - 6, j0 = (int)at.Y - 6, i1 = (int)at.X + 6, j1 = (int)at.Y + 6;
            derived.ApplyHeightRegion(i0, j0, i1, j1, Lifted(source, i0, j0, i1, j1, 0), bakeOcclusion: true);
        }
        using TerrainData fresh = Load(Finest(derived));
        AssertSamePages(fresh, derived);

        MemoryStream stream = new();
        derived.Save(stream);
        stream.Position = 0;
        using TerrainData saved = TerrainData.Load(stream);
        AssertSamePages(derived, saved);
    }

    /// <summary>Writing the heights there are, or baking over them, changes nothing, so the source still shows there afterwards.</summary>
    [Fact]
    public void DerivedTerrain_WrittenWithoutAChange_KeepsFollowingItsSource()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        TerrainEdit raise = new(TerrainBrush.Raise, new Double2(60, 60), 6, 5);
        // Leaves the bounds the derived terrain was made with behind the source's
        source.Apply(raise);

        derived.ApplyHeightRegion(40, 40, 80, 80, Lifted(derived, 40, 40, 80, 80, 0), bakeOcclusion: true);
        Assert.All(source.PageKeys, key => Assert.Same(source.GetPage(key), derived.GetPage(key)));
        Assert.Empty(derived.BakeRegion(40, 40, 80, 80).Areas);
        Assert.All(source.PageKeys, key => Assert.Same(source.GetPage(key), derived.GetPage(key)));

        source.Apply(raise);
        AssertSamePages(source, derived);
    }

    /// <summary>A coarse page the derived terrain changed is behind the source's edit under it, and baking the shading there leaves its heights so.</summary>
    [Fact]
    public void BakeRegion_OnADerivedTerrain_LeavesCoarserHeightsAsTheyAre()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        derived.ApplyHeightRegion(130, 130, 150, 150, Lifted(derived, 130, 130, 150, 150, 2000), bakeOcclusion: true);
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(280, 20), 6, 5));
        Assert.Equal(Lifted(source, 274, 14, 286, 26, 0), Lifted(derived, 274, 14, 286, 26, 0));

        ushort[]?[] before = [.. derived.PageKeys.Select(key => derived.GetPage(key)?.Heights)];
        derived.BakeRegion(274, 14, 286, 26);
        Assert.Equal(before, derived.PageKeys.Select(key => derived.GetPage(key)?.Heights));
    }

    /// <summary>The box of a source's edit is where the derived terrain stands, which can be elsewhere.</summary>
    [Fact]
    public void NotifySourceEdited_MovesTheBoxToWhereTheDerivedTerrainStands()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Position = new Double3(10, 0, 20);
        derived.Position = new Double3(110, 5, -30);
        List<TerrainEdited> raised = [];
        derived.Edited += raised.Add;
        TerrainEdited edited = source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(70, 80), 6, 5));
        derived.NotifySourceEdited(edited);
        Double2 shift = new(100, -50);
        Assert.Equal((edited.Min + shift, edited.Max + shift), (raised[0].Min, raised[0].Max));
        Assert.Equal((edited.Heights, edited.Layers), (raised[0].Heights, raised[0].Layers));

        derived.Position = source.Position;
        derived.NotifySourceEdited(edited);
        Assert.Same(edited, raised[1]);
    }

    /// <summary>
    /// One sample no coarser level stands on still raises their bounds, and heights beside a page border shade the page
    /// next to it, both of which outlast an edit of the source elsewhere on those pages.
    /// </summary>
    [Theory]
    [InlineData(131, 131, 131, 131, 230, 230)]
    [InlineData(125, 60, 127, 63, 230, 60)]
    public void DerivedTerrain_KeepsGroundItOnlyBoundsOrShades(int i0, int j0, int i1, int j1, int x, int z)
    {
        using TerrainData source = Load(Rolling()), untouched = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        derived.ApplyHeightRegion(i0, j0, i1, j1, Lifted(derived, i0, j0, i1, j1, 9000), bakeOcclusion: true);
        using (TerrainData fresh = Load(Finest(derived)))
            AssertSamePages(fresh, derived);
        AssertSamePages(untouched, source);

        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(x, z), 6, 5));
        derived.ApplyHeightRegion(x - 6, z - 6, x + 6, z + 6, Lifted(source, x - 6, z - 6, x + 6, z + 6, 0), bakeOcclusion: true);
        using TerrainData again = Load(Finest(derived));
        AssertSamePages(again, derived);
    }

    /// <summary>Paint, holes and details of the source show through a page the derived terrain changed, over its own heights.</summary>
    [Fact]
    public void DerivedTerrain_TakesItsSourcesSurface_AndKeepsItsOwnHeights()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        ushort[] lifted = Lifted(derived, 130, 130, 170, 170, 2000);
        derived.ApplyHeightRegion(130, 130, 170, 170, lifted, bakeOcclusion: true);
        using TerrainData expected = Load(Finest(derived));
        Double2 painted = new(145, 150), cut = new(155.5, 140.5), grown = new(140, 140);
        Assert.True(derived.IsEdited(new TerrainPageKey(0, 1, 1)));

        TerrainState before = source.Capture();
        TerrainEdit[] edits =
        [
            new(TerrainBrush.Paint, painted, 9, 0.8, Layer: 3),
            new(TerrainBrush.Hole, cut, 3, 1),
            new(TerrainBrush.Detail, grown, 6, 0.4),
        ];
        foreach (TerrainEdit edit in edits)
        {
            source.Apply(edit);
            expected.Apply(edit);
        }
        Assert.True(derived.TryGetLayerWeight(painted, 3, out float weight));
        Assert.Equal(0.8f, weight, 2);
        Assert.True(derived.IsHole(cut));
        Assert.True(derived.TryGetDetailDensity(grown, 0, out float density));
        Assert.Equal(0.4f, density, 2);
        AssertSamePages(expected, derived);

        // Undoing on the source reports heights, though only its surface changed
        source.Restore(before);
        Assert.True(derived.TryGetLayerWeight(painted, 3, out weight));
        Assert.Equal(0f, weight);
        Assert.False(derived.IsHole(cut));
        Assert.Equal(lifted, Lifted(derived, 130, 130, 170, 170, 0));
    }

    // A box of surface samples, each on one layer or split between two, some cut out, with patchy details
    private sealed class Surface(int i0, int j0, int i1, int j1, int seed)
    {
        public readonly byte[] Splats = Samples(i0, j0, i1, j1, 4, (x, z, layer) =>
        {
            int first = (x / 3 + z / 5 + seed) % 4, share = (x + z) % 2 == 0 ? 255 : 100;
            return (byte)(layer == first ? share : layer == (first + 1) % 4 ? 255 - share : 0);
        });

        public readonly byte[] Holes = Samples(i0, j0, i1, j1, 1, (x, z, _) => (byte)((x + 2 * z + seed) % 7 == 0 ? 1 : 0));
        public readonly byte[] Details = Samples(i0, j0, i1, j1, 1, (x, z, _) => (byte)((x * 7 + z * 13 + seed) % 256));

        public TerrainEdited ApplyTo(TerrainData data) => data.ApplySurfaceRegion(i0, j0, i1, j1, Splats, Holes, Details);

        public void AssertHeldBy(TerrainData data)
        {
            byte[] splats = new byte[Splats.Length], holes = new byte[Holes.Length], details = new byte[Details.Length];
            data.ReadSplatRegion(i0, j0, i1, j1, splats);
            data.ReadHoleRegion(i0, j0, i1, j1, holes);
            data.ReadDetailRegion(i0, j0, i1, j1, details);
            Assert.Equal(Splats, splats);
            Assert.Equal(Holes, holes);
            Assert.Equal(Details, details);
        }

        private static byte[] Samples(int i0, int j0, int i1, int j1, int layers, Func<int, int, int, byte> value)
        {
            List<byte> values = [];
            for (int z = j0; z <= j1; z++)
                for (int x = i0; x <= i1; x++)
                    for (int layer = 0; layer < layers; layer++)
                        values.Add(value(x, z, layer));
            return [.. values];
        }
    }

    // Every page of every level is what importing the terrain's own finest samples gives, and saving it keeps them
    private static void AssertWhole(TerrainData data)
    {
        TerrainExport export = data.Export();
        MemoryStream imported = new(), saved = new();
        TerrainImporter.Import(export.Heights, export.Settings, imported);
        data.Save(saved);
        imported.Position = saved.Position = 0;
        using TerrainData fresh = TerrainData.Load(imported), loaded = TerrainData.Load(saved);
        AssertSamePages(fresh, data);
        AssertSamePages(data, loaded);
    }

    /// <summary>A box over a page border reads each sample once, past the world's edge it repeats the edge, and layers a page does not keep read as blank.</summary>
    [Fact]
    public void ReadSurfaceRegions_CrossPages_AndReadWhatIsNotKeptAsBlank()
    {
        using TerrainData data = Load(Rolling());
        Assert.Null(data.GetPage(new TerrainPageKey(0, 1, 1))?.Holes);
        Assert.Null(data.GetPage(new TerrainPageKey(0, 1, 1))?.Details);
        byte[] none = new byte[21 * 17];
        Array.Fill(none, (byte)9);
        data.ReadHoleRegion(120, 122, 140, 138, none);
        Assert.All(none, hole => Assert.Equal(0, hole));
        Array.Fill(none, (byte)9);
        data.ReadDetailRegion(120, 122, 140, 138, none);
        Assert.All(none, density => Assert.Equal(0, density));

        byte[] corner = new byte[4 * 4 * 4];
        data.ReadSplatRegion(-2, 298, 1, 301, corner);
        for (int z = 298; z <= 301; z++)
            for (int x = -2; x <= 1; x++)
                Assert.Equal(Low(Math.Max(x, 0), Math.Min(z, Size - 1)) ? 255 : 0, corner[((z - 298) * 4 + x + 2) * 4]);

        MemoryStream stream = new();
        TerrainImporter.Import(Rolling(), new TerrainImportSettings { Range = 655.35 }, stream);
        stream.Position = 0;
        using TerrainData plain = TerrainData.Load(stream);
        Assert.Null(plain.GetPage(new TerrainPageKey(0, 1, 1))?.Splat);
        byte[] weights = new byte[21 * 17];
        plain.ReadSplatRegion(120, 122, 140, 138, weights);
        Assert.All(weights, weight => Assert.Equal(255, weight));
        Assert.Empty(plain.ApplySurfaceRegion(120, 122, 140, 138, new byte[21 * 17], [], []).Pages);
        Assert.Throws<ArgumentException>(() => data.ReadSplatRegion(0, 0, 1, 1, new byte[15]));
    }

    /// <summary>Writing the surface gives the same pages as importing it, over page borders and at every edge of the world.</summary>
    [Theory]
    [InlineData(110, 115, 160, 165)]
    [InlineData(-6, 270, 20, 310)]
    [InlineData(0, 0, Size - 1, Size - 1)]
    public void ApplySurfaceRegion_MatchesImportingTheEditedSurface(int i0, int j0, int i1, int j1)
    {
        using TerrainData edited = Load(Rolling());
        List<TerrainEdited> raised = [];
        edited.Edited += raised.Add;
        Surface surface = new(i0, j0, i1, j1, 3);
        TerrainEdited result = surface.ApplyTo(edited);
        Assert.Same(result, Assert.Single(raised));
        Assert.False(result.Heights);
        Assert.Equal(TerrainPageLayers.Splat | TerrainPageLayers.Holes | TerrainPageLayers.Details, result.Layers);
        Assert.Contains(result.Pages, key => key.Level == 2);
        if (i0 >= 0 && j1 < Size)
            surface.AssertHeldBy(edited);
        AssertWhole(edited);

        // The same again is no edit
        Assert.Empty(surface.ApplyTo(edited).Pages);
        Assert.Single(raised);
    }

    /// <summary>Weights, holes and densities each stay as they are when none are given.</summary>
    [Fact]
    public void ApplySurfaceRegion_LeavesChannelsNotGivenAlone()
    {
        using TerrainData data = Load(Rolling());
        Surface first = new(110, 115, 160, 165, 0), second = new(110, 115, 160, 165, 1);
        first.ApplyTo(data);
        data.ApplySurfaceRegion(110, 115, 160, 165, [], second.Holes, []);
        byte[] splats = new byte[first.Splats.Length], holes = new byte[first.Holes.Length], details = new byte[first.Details.Length];
        data.ReadSplatRegion(110, 115, 160, 165, splats);
        data.ReadHoleRegion(110, 115, 160, 165, holes);
        data.ReadDetailRegion(110, 115, 160, 165, details);
        Assert.Equal(first.Splats, splats);
        Assert.Equal(second.Holes, holes);
        Assert.Equal(first.Details, details);
        TerrainEdited grown = data.ApplySurfaceRegion(110, 115, 160, 165, [], [], second.Details);
        Assert.Equal(TerrainPageLayers.Details, grown.Layers);
        Assert.All(grown.Pages, key => Assert.Equal(0, key.Level));
        AssertWhole(data);
    }

    /// <summary>A brush reaching the world's edge fills what the pages keep past it, as importing would.</summary>
    [Fact]
    public void SurfaceBrushes_AtTheWorldsEdge_MatchImporting()
    {
        using TerrainData data = Load(Rolling());
        data.Apply(new TerrainEdit(TerrainBrush.Paint, new Double2(297, 298), 9, 1, Layer: 2));
        data.Apply(new TerrainEdit(TerrainBrush.Hole, new Double2(1, 150), 5, 1));
        data.Apply(new TerrainEdit(TerrainBrush.Detail, new Double2(150, 0), 6, 0.5));
        AssertWhole(data);
    }

    /// <summary>
    /// Surface edits of a derived terrain stay its own, while its source's edits show at every sample it never changed:
    /// on the same page, on a page only the coarser levels share, in another channel, and as they are undone.
    /// </summary>
    [Fact]
    public void DerivedTerrain_KeepsItsOwnSurface_AndFollowsItsSourceEverywhereElse()
    {
        using TerrainData source = Load(Rolling()), untouched = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        Surface own = new(118, 118, 140, 140, 2);
        own.ApplyTo(derived);
        AssertSamePages(untouched, source);
        AssertWhole(derived);

        TerrainState before = source.Capture();
        Double2 samePage = new(160, 200), coarserOnly = new(40, 280);
        foreach (Double2 at in new[] { samePage, coarserOnly })
        {
            source.Apply(new TerrainEdit(TerrainBrush.Paint, at, 9, 1, Layer: 3));
            source.Apply(new TerrainEdit(TerrainBrush.Hole, at, 3, 1));
            source.Apply(new TerrainEdit(TerrainBrush.Detail, at, 6, 0.4));
            Assert.True(derived.TryGetLayerWeight(at, 3, out float weight));
            Assert.Equal(1f, weight, 2);
            Assert.True(derived.IsHole(at));
            Assert.True(derived.TryGetDetailDensity(at, 0, out float density));
            Assert.Equal(0.4f, density, 2);
            own.AssertHeldBy(derived);
            AssertWhole(derived);
        }

        // Heights beneath a page only the surface of was changed here
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(130, 130), 12, 8));
        Assert.Equal(Lifted(source, 100, 100, 160, 160, 0), Lifted(derived, 100, 100, 160, 160, 0));
        own.AssertHeldBy(derived);
        AssertWhole(derived);

        source.Restore(before);
        Assert.True(derived.TryGetLayerWeight(samePage, 3, out float undone));
        Assert.Equal(0f, undone);
        Assert.False(derived.IsHole(coarserOnly));
        own.AssertHeldBy(derived);
        AssertWhole(derived);
    }

    /// <summary>Holes cut in the source show through weights changed here, and writing a channel back to the source's hands it over again.</summary>
    [Fact]
    public void DerivedTerrain_ChannelsAreItsOwnApart()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        Surface own = new(118, 118, 140, 140, 1);
        byte[] original = new byte[own.Splats.Length];
        source.ReadSplatRegion(118, 118, 140, 140, original);
        derived.ApplySurfaceRegion(118, 118, 140, 140, own.Splats, [], []);

        source.ApplySurfaceRegion(118, 118, 140, 140, [], own.Holes, own.Details);
        own.AssertHeldBy(derived);
        AssertWhole(derived);

        derived.ApplySurfaceRegion(118, 118, 140, 140, original, [], []);
        source.Apply(new TerrainEdit(TerrainBrush.Paint, new Double2(130, 130), 6, 1, Layer: 2));
        Assert.True(derived.TryGetLayerWeight(new Double2(130, 130), 2, out float weight));
        Assert.Equal(1f, weight, 2);
        AssertSamePages(source, derived);
    }

    /// <summary>Restoring a derived terrain brings its own edits back over the source as it stands now.</summary>
    [Fact]
    public void DerivedTerrain_Restored_KeepsFollowingItsSource()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        Surface own = new(118, 118, 140, 140, 2);
        own.ApplyTo(derived);
        TerrainState state = derived.Capture();
        new Surface(118, 118, 140, 140, 3).ApplyTo(derived);
        source.Apply(new TerrainEdit(TerrainBrush.Hole, new Double2(160, 200), 4, 1));
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(170, 190), 12, 8));

        derived.Restore(state);
        own.AssertHeldBy(derived);
        Assert.True(derived.IsHole(new Double2(160, 200)));
        AssertWhole(derived);

        // Ground of its own comes and goes with the capture too, bounds included
        ushort[] lifted = Lifted(derived, 130, 130, 170, 170, 9000);
        derived.ApplyHeightRegion(130, 130, 170, 170, lifted, bakeOcclusion: true);
        TerrainState raised = derived.Capture();
        derived.Restore(state);
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(150, 150), 12, 80));
        AssertWhole(derived);
        derived.Restore(raised);
        Assert.Equal(lifted, Lifted(derived, 130, 130, 170, 170, 0));
        AssertWhole(derived);
    }

    /// <summary>
    /// A coarser page brought back with ground of its own is bound by the pages below as they stand, among them one that shows
    /// a hill the source got since the capture. Nothing is left behind of pages that are the source's again.
    /// </summary>
    [Fact]
    public void DerivedTerrain_Restored_BoundsItsCoarserPagesByTheSourceAsItStands()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        TerrainState untouched = derived.Capture();
        derived.ApplyHeightRegion(40, 40, 70, 70, Lifted(derived, 40, 40, 70, 70, 3000), bakeOcclusion: true);
        TerrainState raised = derived.Capture();
        Assert.NotEmpty(FollowedBy(raised));

        derived.Restore(untouched);
        Assert.Empty(FollowedBy(derived.Capture()));
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(190, 60), 20, 100));
        derived.Restore(raised);
        Assert.True(derived.TryGetPageBounds(new TerrainPageKey(0, 1, 0), out _, out double hill) && hill > 100);
        foreach (TerrainPageKey key in derived.PageKeys.Where(key => key.Level > 0))
        {
            (int pagesX, int pagesZ) = derived.PagesAt(key.Level - 1);
            for (int q = 0; q < 4; q++)
            {
                TerrainPageKey below = new(key.Level - 1, Math.Min(key.X * 2 + (q & 1), pagesX - 1), Math.Min(key.Z * 2 + (q >> 1), pagesZ - 1));
                Assert.True(derived.TryGetPageBounds(below, out double min, out double max));
                Assert.True(derived.TryGetQuarterBounds(key, q, out double low, out double high));
                Assert.Equal((min, max), (low, high));
            }
        }

        // Which of the source's pages a capture has caught up with is not for callers to see
        static Dictionary<TerrainPageKey, TerrainPage> FollowedBy(TerrainState state) =>
            Assert.IsType<Dictionary<TerrainPageKey, TerrainPage>>(typeof(TerrainState).GetProperty("Followed", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(state));
    }

    /// <summary>
    /// Rays keep meeting ground raised in the source, on a page with only its surface edited here, as that page catches
    /// up with one edit after another. They run level above the ground of the package, so bounds of the page's own
    /// would have them pass over the hill.
    /// </summary>
    [Fact]
    public async Task DerivedTerrain_RaycastWhileFollowingItsSource_NeverMissesItsGround()
    {
        using TerrainData source = Load(Rolling()), derived = TerrainData.CreateDerived(source);
        source.Edited += derived.NotifySourceEdited;
        derived.Apply(new TerrainEdit(TerrainBrush.Paint, new Double2(230, 230), 6, 1, Layer: 2));
        source.Apply(new TerrainEdit(TerrainBrush.Raise, new Double2(190, 190), 20, 100));

        int casts = 0, misses = 0;
        using CancellationTokenSource stop = new();
        Task[] readers = [.. Enumerable.Range(0, 3).Select(reader => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                Interlocked.Increment(ref casts);
                if (!derived.Raycast(new Double3(170, 70, 190.3), new Float3(1f, 0f, 0f), 100, out _))
                    Interlocked.Increment(ref misses);
            }
        }))];
        // A sample away from the hill goes up and down a step, which leaves the ground the rays meet as it is
        ushort[] low = Lifted(source, 230, 200, 230, 200, 0), high = Lifted(source, 230, 200, 230, 200, 1);
        for (int i = 0; i < 2000; i++)
            source.ApplyHeightRegion(230, 200, 230, 200, i % 2 == 0 ? high : low, bakeOcclusion: false);
        stop.Cancel();
        await Task.WhenAll(readers);
        Assert.True(casts > 0);
        Assert.Equal(0, misses);
    }
}
