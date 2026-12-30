// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Inspector;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Tests for the editor's terrain stamp edits, above all that undoing a bake never leaves the ground stamped twice.</summary>
public class TerrainStampCommandsTests : EditorTestHarness
{
    private readonly TerrainComponent _terrain;
    private readonly TerrainData _data;

    public TerrainStampCommandsTests()
    {
        _data = new TerrainData { Size = 64f, Height = 100f };
        _data.ResizeHeightmap(65);
        Assets.CreateAsset(_data, "Ground.terraindata");

        GameObject go = new("Terrain");
        _terrain = go.AddComponent<TerrainComponent>();
        _terrain.Data = _data;
        Scene.Main.Add(go);
        Undo.ClearAll();
    }

    private TerrainHeightStamp AddPlateau(string name, Float3 position, float height)
    {
        TerrainHeightStamp stamp = Assert.IsType<TerrainHeightStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Shapes[0], name, position));
        stamp.BlendMode = TerrainStampBlendMode.Add;
        stamp.FalloffShape = TerrainStampFalloff.None;
        stamp.Size = new Float2(16f, 16f);
        stamp.Height = height;
        return stamp;
    }

    private TerrainHeightStamp AddShape(string preset, Float3 position) =>
        Assert.IsType<TerrainHeightStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Shapes.Concat(TerrainStampPreset.Heights).Single(p => p.Name == preset), position));

    // A box of a mesh whose middle is at a position
    private TerrainMeshStamp AddMesh(string name, Float3 position, Float3 size)
    {
        TerrainMeshStamp stamp = Assert.IsType<TerrainMeshStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Mesh, name, position));
        stamp.Mesh = Mesh.CreateCube(size);
        return stamp;
    }

    private static void EndStep()
    {
        Undo.FlushUndoRecordObjects();
        Undo.IncrementCurrentGroup();
    }

    private float GroundAt(int x, int z)
    {
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        return _terrain.GetHeight(x, z);
    }

    private string[] Order()
    {
        List<TerrainStampBase> stamps = [];
        _terrain.GetStamps(stamps);
        return [.. stamps.Select(stamp => stamp.GameObject.Name)];
    }

    // A stamp as it is in the scene now, as undoing its removal brings it back as another object
    private static T? Find<T>(T stamp) where T : TerrainStampBase => Scene.Main.FindObject<T>(stamp.Identifier);

    // The one way to be neither on nor off is to be gone
    private static bool? IsOn(TerrainStampBase stamp) => Find(stamp) is { } found && found.IsValid() ? found.Enabled : null;

    private static GameObject ObjectOf(Guid stamp)
    {
        TerrainStampBase? found = Scene.Main.FindObject<TerrainStampBase>(stamp);
        Assert.NotNull(found);
        Assert.True(found.IsValid());
        return found.GameObject;
    }

    [Fact]
    public void BakeAll_IsOneStep_ThatRestoresTheGroundAndTheStamps()
    {
        TerrainHeightStamp on = AddPlateau("On", new Float3(32f, 0f, 32f), 10f);
        TerrainHeightStamp off = AddPlateau("Off", new Float3(32f, 0f, 32f), 5f);
        TerrainHeightStamp away = AddPlateau("Away", new Float3(500f, 0f, 500f), 5f);
        off.Enabled = false;
        EndStep();
        int steps = Undo.UndoSteps.Count;

        Assert.True(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        Assert.True(EditorUtility.IsDirty(_data));
        AssertBaked();

        for (int i = 0; i < 2; i++)
        {
            Undo.PerformUndo();
            Assert.Equal(["On", "Off", "Away"], Order());
            Assert.Equal((true, false, true), (IsOn(on), IsOn(off), IsOn(away)));
            Assert.Equal(0f, _data.GetHeight(32, 32), 1);
            Assert.Equal(10f, GroundAt(32, 32), 1);

            Undo.PerformRedo();
            AssertBaked();
        }

        // Turning on what is left never applies what was baked again
        void AssertBaked()
        {
            Assert.Equal(["Off", "Away"], Order());
            Assert.Equal((false, true), (IsOn(off), IsOn(away)));
            Assert.Equal(10f, _data.GetHeight(32, 32), 1);
            Assert.Equal(10f, GroundAt(32, 32), 1);
        }
    }

    /// <summary>An object stays where it holds more than the stamps baked, and every stamp comes back to the object it was on.</summary>
    [Fact]
    public void BakeAll_KeepsObjectsThatHoldMore_AndUndoPutsEveryStampBack()
    {
        TerrainHeightStamp group = AddPlateau("Group", new Float3(32f, 0f, 32f), 10f);
        TerrainHoleStamp second = group.GameObject.AddComponent<TerrainHoleStamp>();
        second.Size = new Float2(8f, 8f);
        TerrainHeightStamp child = AddPlateau("Child", new Float3(32f, 0f, 32f), 4f);
        child.GameObject.SetParent(group.GameObject, worldPositionStays: true);
        TerrainHeightStamp onTerrain = _terrain.GameObject.AddComponent<TerrainHeightStamp>();
        (onTerrain.Shape, onTerrain.Height, onTerrain.FalloffShape, onTerrain.Size) = (TerrainStampShape.Plateau, 2f, TerrainStampFalloff.None, new Float2(300f, 300f));
        EndStep();
        Assert.Equal(16f, GroundAt(32, 32), 1);

        Assert.True(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();
        Assert.True(_terrain.IsValid());
        Assert.Empty(Order());
        Assert.Equal(16f, _data.GetHeight(32, 32), 1);

        Undo.PerformUndo();
        Assert.Equal((true, true, true, true), (IsOn(group), IsOn(second), IsOn(child), IsOn(onTerrain)));
        Assert.Same(ObjectOf(group.Identifier), ObjectOf(second.Identifier));
        Assert.Same(ObjectOf(group.Identifier), ObjectOf(child.Identifier).Parent);
        Assert.Equal(0f, _data.GetHeight(32, 32), 1);
        Assert.Equal(16f, GroundAt(32, 32), 1);
        Undo.PerformRedo();
        Assert.Empty(Order());
        Assert.Equal(16f, GroundAt(32, 32), 1);
        // With no stamp left the terrain is its own ground again, at no further cost
        Assert.Same(_data.Terrain, _terrain.EffectiveTerrain);
    }

    [Fact]
    public void Bake_WritesOneStamp_RemovesIt_AndUndoBringsItBack()
    {
        TerrainHeightStamp baked = AddPlateau("Baked", new Float3(32f, 0f, 32f), 10f);
        TerrainHeightStamp kept = AddPlateau("Kept", new Float3(32f, 0f, 32f), 5f);
        Guid id = baked.Identifier;
        EndStep();

        Assert.True(TerrainStampCommands.Bake(_terrain, baked));
        EndStep();
        Assert.True(kept.Enabled);
        Assert.Equal(10f, _data.GetHeight(32, 32), 1);
        Assert.Equal(15f, GroundAt(32, 32), 1);

        Assert.Equal(["Kept"], Order());

        // Undoing changes the data as much as baking did, so it is there to save again
        EditorUtility.ClearAssetDirty(_data.AssetID);
        Undo.PerformUndo();
        Assert.True(EditorUtility.IsDirty(_data));
        Assert.Equal(["Baked", "Kept"], Order());
        TerrainHeightStamp? restored = Scene.Main.FindObject<TerrainHeightStamp>(id);
        Assert.NotNull(restored);
        Assert.True(restored.Enabled);
        Assert.Equal(0f, _data.GetHeight(32, 32), 1);
        Assert.Equal(15f, GroundAt(32, 32), 1);
    }

    /// <summary>Only stamps that are on count as left behind, not those turned off themselves or by the object they are under.</summary>
    [Fact]
    public void BakeAll_CountsTheStampsThatStayLive()
    {
        AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        TerrainHeightStamp blank = AddPlateau("Blank", new Float3(32f, 0f, 32f), 5f);
        blank.Source = TerrainStampSource.Texture;
        AddPlateau("Off", new Float3(32f, 0f, 32f), 5f).Enabled = false;
        AddPlateau("Hidden", new Float3(32f, 0f, 32f), 5f).GameObject.Enabled = false;

        Assert.True(TerrainStampCommands.BakeAll(_terrain, out int skipped));
        Assert.Equal(1, skipped);
        Assert.Equal(["Blank", "Off", "Hidden"], Order());
        Assert.NotNull(TerrainStampCommands.WhyNoEffect(blank));
        Assert.Equal(10f, _data.GetHeight(32, 32), 1);

        Assert.False(TerrainStampCommands.BakeAll(_terrain, out skipped));
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void Bake_IntoDataOfTheSceneItself_WarnsOfNothing()
    {
        TerrainData own = new() { Size = 64f, Height = 100f };
        own.ResizeHeightmap(65);
        _terrain.Data = own;
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        List<string> logged = [];
        void Capture(LogEvent e) { if (e.Severity is LogSeverity.Warning or LogSeverity.Error or LogSeverity.Exception) logged.Add(e.Message); }
        Debug.OnLog += Capture;
        try { Assert.True(TerrainStampCommands.Bake(_terrain, hill)); }
        finally { Debug.OnLog -= Capture; }
        Assert.Empty(logged);
        Assert.Equal(10f, own.GetHeight(32, 32), 1);
    }

    [Fact]
    public void UndoOfABake_AfterTheTerrainWasRebuilt_LeavesTheStampsOff()
    {
        TerrainHeightStamp stamp = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        EndStep();
        Assert.True(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();

        _data.ResizeHeightmap(129);
        Undo.PerformUndo();
        Assert.False(IsOn(stamp));
        Assert.Equal(10f, GroundAt(64, 64), 1);
    }

    /// <summary>Saving loads the data anew from what was written, over which the captures still apply.</summary>
    [Fact]
    public void BakeAll_ThenSaved_UndoesAndRedoes()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        EndStep();
        Assert.True(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();

        for (int i = 0; i < 2; i++)
        {
            Assert.True(EditorUtility.SaveAsset(_data));
            Undo.PerformUndo();
            Assert.True(EditorUtility.IsDirty(_data));
            Assert.True(IsOn(hill));
            Assert.Equal((0f, 10f), (MathF.Round(_data.GetHeight(32, 32), 1), MathF.Round(GroundAt(32, 32), 1)));

            Assert.True(EditorUtility.SaveAsset(_data));
            Undo.PerformRedo();
            Assert.Empty(Order());
            Assert.Equal((10f, 10f), (MathF.Round(_data.GetHeight(32, 32), 1), MathF.Round(GroundAt(32, 32), 1)));
        }
    }

    /// <summary>A refresh puts back whatever an instance has not recorded as its own, so every kind of stamp edit has to be.</summary>
    [Fact]
    public void EditsOfStampsOnAPrefabInstance_SurviveARefresh()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        TerrainHeightStamp off = AddPlateau("Off", new Float3(32f, 0f, 32f), 10f);
        TerrainSplatStamp paint = Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Splat, new Float3(32f, 0f, 32f)));
        paint.LayerIndex = 2;
        CreatePrefabAsset(_terrain.GameObject, "Ground.prefab");
        Assert.True(hill.GameObject.IsPrefabInstance);

        TerrainStampCommands.Edit(hill, "Height", () => hill.Height = 25f);
        TerrainStampCommands.SetTransform(hill, new Float3(20f, 3f, 12f), Quaternion.Identity, new Float3(2f, 1f, 1f), "Move Stamp");
        TerrainStampCommands.SetEnabled([off], false);
        Assert.True(TerrainStampCommands.RemoveLayer(_terrain, 1));

        PrefabUtility.RefreshOneInstance(_terrain.GameObject);
        Assert.Equal((25f, new Float3(20f, 3f, 12f), new Float3(2f, 1f, 1f), false, 1),
            (hill.Height, hill.Transform.Position, hill.Transform.LocalScale, off.Enabled, paint.LayerIndex));
    }

    [Fact]
    public void NeedsBreakingToDelete_DistinguishesPlainRootAndPrefabChildren()
    {
        TerrainHeightStamp plain = AddPlateau("Plain", new Float3(16f, 0f, 16f), 4f);
        Assert.False(TerrainStampCommands.NeedsBreakingToDelete(plain));

        TerrainHeightStamp rootAlone = AddPlateau("RootAlone", new Float3(24f, 0f, 16f), 4f);
        CreatePrefabAsset(rootAlone.GameObject, "RootAlone.prefab");
        Assert.False(TerrainStampCommands.NeedsBreakingToDelete(rootAlone));

        TerrainHeightStamp rootShared = AddPlateau("RootShared", new Float3(32f, 0f, 16f), 4f);
        rootShared.GameObject.AddComponent<TerrainSplatStamp>();
        CreatePrefabAsset(rootShared.GameObject, "RootShared.prefab");
        Assert.True(TerrainStampCommands.NeedsBreakingToDelete(rootShared));

        TerrainHeightStamp childAlone = AddPlateau("ChildAlone", new Float3(24f, 0f, 24f), 4f);
        TerrainHeightStamp childShared = AddPlateau("ChildShared", new Float3(32f, 0f, 24f), 4f);
        childShared.GameObject.AddComponent<TerrainSplatStamp>();
        CreatePrefabAsset(_terrain.GameObject, "TerrainWithStamps.prefab");
        Assert.True(TerrainStampCommands.NeedsBreakingToDelete(childAlone));
        Assert.True(TerrainStampCommands.NeedsBreakingToDelete(childShared));
    }

    [Fact]
    public void HeightmapImportWarning_AndSetAsHeightmap_ReimportsAsR16Linear()
    {
        ushort[] pixels = [0, 16384, 32768, 65535];
        byte[] bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray();
        using Aperture.Image img = Aperture.Image.FromPixels(bytes, 2, 2, Aperture.PixelFormat.L16);
        string abs = AssetAbsolutePath("Height.png");
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        File.WriteAllBytes(abs, img.Encode(new Aperture.EncodeOptions { Format = Aperture.ImageFormat.Png }));

        Guid guid = Assets.ImportFile("Height.png");
        Texture2D tex = Assert.IsType<Texture2D>(AssetDatabase.Load<Texture2D>(guid));
        tex.Load();

        Assert.NotNull(TerrainStampCommands.HeightmapImportWarning(tex, out bool canFix));
        Assert.True(canFix);

        Assert.True(TerrainStampCommands.SetAsHeightmap(tex));
        tex.Load();

        Assert.Null(TerrainStampCommands.HeightmapImportWarning(tex, out _));
        Assert.False(tex.Srgb);
        Assert.Equal(1u, tex.MipCount);
        Assert.Equal(WrapMode.Clamp, tex.WrapU);
        Assert.Equal(TextureFormat.R16, tex.Format);
    }

    /// <summary>Edits that build the package again bring the one from before back when undone, so the steps from before them still apply.</summary>
    [Fact]
    public void EditBuild_AfterEarlierSteps_KeepsTheirUndo()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        EndStep();
        (Action Do, (int Layers, int Resolution, float Size, bool Baked) After)[] steps =
        [
            (() => Assert.True(TerrainStampCommands.BakeAll(_terrain, out _)), (4, 65, 64f, true)),
            (() => Assert.True(TerrainStampCommands.RemoveLayer(_terrain, 1)), (3, 65, 64f, true)),
            (() => TerrainStampCommands.EditBuild(_terrain, _data, "Resample Terrain", () => _data.ResizeHeightmap(129)), (3, 129, 64f, true)),
            (() => TerrainStampCommands.EditBuild(_terrain, _data, "Add Layer", () => _data.AddLayer(new TerrainLayer())), (4, 129, 64f, true)),
            (() => TerrainStampCommands.EditBuild(_terrain, _data, "Terrain Size", () => _data.Size = 128f), (4, 129, 128f, true)),
        ];
        (int, int, float, bool) start = (4, 65, 64f, false);
        Assert.Equal(start, State());
        int recorded = Undo.UndoSteps.Count;
        foreach (var (make, after) in steps)
        {
            make();
            EndStep();
            Assert.Equal(++recorded, Undo.UndoSteps.Count);
            Assert.Equal(after, State());
        }

        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = steps.Length - 1; i >= 0; i--)
            {
                Undo.PerformUndo();
                Assert.Equal(i > 0 ? steps[i - 1].After : start, State());
            }
            Assert.True(IsOn(hill));
            Assert.Equal(10f, GroundAt(32, 32), 1);
            foreach (var (_, after) in steps)
            {
                Undo.PerformRedo();
                Assert.Equal(after, State());
            }
        }

        // The hill's middle stays the terrain's middle whatever its size and samples
        (int, int, float, bool) State()
        {
            int middle = _data.HeightmapResolution / 2;
            return (_data.LayerCount, _data.HeightmapResolution, _data.Size, _data.GetHeight(middle, middle) > 5f);
        }
    }

    /// <summary>A brush stroke is recorded as the scene tool records one: from the capture before it to the one after.</summary>
    [Fact]
    public void BrushStroke_BeneathAStamp_UndoesAndRedoes()
    {
        AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        EndStep();

        TerrainSnapshot before = _data.Capture();
        _data.Edit(Prowl.Graphite.Rendering.TerrainBrush.Raise, new Float2(32f, 32f), 6f, 5f, 0f);
        TerrainSnapshot after = _data.Capture();
        TerrainDataUndo.Register("Terrain Height", _terrain, _data, d => d.Restore(before), d => d.Restore(after));
        EndStep();
        AssertHeights(5f);

        Undo.PerformUndo();
        AssertHeights(0f);

        Undo.PerformRedo();
        AssertHeights(5f);

        void AssertHeights(float sculpted)
        {
            Assert.Equal(sculpted, _data.GetHeight(32, 32), 1);
            Assert.Equal(sculpted + 10f, GroundAt(32, 32), 1);
        }
    }

    [Fact]
    public void Bake_ThatChangesNothing_RecordsNothing()
    {
        TerrainHeightStamp away = AddPlateau("Away", new Float3(500f, 0f, 500f), 5f);
        EndStep();
        int steps = Undo.UndoSteps.Count;

        Assert.False(TerrainStampCommands.Bake(_terrain, away));
        Assert.False(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();
        Assert.Equal(steps, Undo.UndoSteps.Count);
        Assert.True(away.Enabled);
    }

    [Fact]
    public void Add_KeepsThePresetsValues_ThroughUndoAndRedo()
    {
        Selection.Select(_terrain.GameObject);
        TerrainStampCommands.Add(_terrain, TerrainStampPreset.Shapes[2], "Peak", new Float3(10f, 2f, 12f));
        EndStep();
        Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));

        Undo.PerformUndo();
        Assert.Empty(Order());

        Undo.PerformRedo();
        List<TerrainHeightStamp> stamps = [];
        _terrain.GetStamps(stamps);
        TerrainHeightStamp stamp = Assert.Single(stamps);
        Assert.Equal((TerrainStampSource.Shape, TerrainStampShape.Cone), (stamp.Source, stamp.Shape));
        Assert.Equal(TerrainStampBlendMode.Max, stamp.BlendMode);
        Assert.Equal((35f, new Float2(64f, 64f)), (stamp.Height, stamp.Size));
        Assert.Equal(new Float3(10f, 2f, 12f), stamp.Transform.Position);
    }

    [Fact]
    public void HeightPresets_KeepBuiltInShapesApartFromOtherSources()
    {
        Assert.Equal(["Plateau", "Dome", "Peak", "Crater", "Pyramid", "Ridge", "Slope"], TerrainStampPreset.Shapes.Select(preset => preset.Name));
        Assert.Equal(["Noise", "Texture", "Mesh"], TerrainStampPreset.Heights.Select(preset => preset.Name));

        Float3 middle = new(32f, 0f, 32f);
        Assert.Equal(
            [
                TerrainStampShape.Plateau, TerrainStampShape.Dome, TerrainStampShape.Cone, TerrainStampShape.Crater,
                TerrainStampShape.Pyramid, TerrainStampShape.Ridge, TerrainStampShape.Slope,
            ],
            TerrainStampPreset.Shapes.Select(preset => Assert.IsType<TerrainHeightStamp>(TerrainStampCommands.Add(_terrain, preset, middle)).Shape));
        Assert.Equal([typeof(TerrainHeightStamp), typeof(TerrainHeightStamp), typeof(TerrainMeshStamp)],
            TerrainStampPreset.Heights.Select(preset => TerrainStampCommands.Add(_terrain, preset, middle).GetType()));

        List<TerrainStampBase> stamps = [];
        _terrain.GetStamps(stamps);
        Assert.Equal(10, stamps.Count);
        Assert.Equal([.. Enumerable.Repeat(TerrainStampSource.Shape, 7), TerrainStampSource.Noise, TerrainStampSource.Texture],
            stamps.OfType<TerrainHeightStamp>().Select(stamp => stamp.Source));
        Assert.All(stamps, stamp => Assert.True(stamp.IsValid()));
    }

    [Theory]
    [InlineData("Pyramid", TerrainStampBlendMode.Max, TerrainStampFalloff.Box, 35f, 64f)]
    [InlineData("Ridge", TerrainStampBlendMode.Add, TerrainStampFalloff.Circular, 25f, 64f)]
    [InlineData("Slope", TerrainStampBlendMode.Add, TerrainStampFalloff.Box, 15f, 48f)]
    public void Add_StraightSidedShape_HasAnEffectWithEveryBlendMode(string name, TerrainStampBlendMode blendMode, TerrainStampFalloff falloff, float height, float size)
    {
        TerrainHeightStamp stamp = AddShape(name, new Float3(32f, 0f, 32f));
        Assert.Equal((blendMode, falloff, height, new Float2(size, size)), (stamp.BlendMode, stamp.FalloffShape, stamp.Height, stamp.Size));
        Assert.True(GroundAt(32, 32) > 1f);

        foreach (TerrainStampBlendMode mode in Enum.GetValues<TerrainStampBlendMode>())
            foreach (bool invert in new[] { false, true })
            {
                (stamp.BlendMode, stamp.Invert) = (mode, invert);
                Assert.Null(TerrainStampCommands.WhyNoEffect(stamp));
            }
    }

    [Fact]
    public void Add_SurfacePresets_AreOneStepEach_AndKeepTheirValues()
    {
        Selection.Select(_terrain.GameObject);
        foreach (TerrainStampPreset preset in TerrainStampPreset.Surfaces)
        {
            int steps = Undo.UndoSteps.Count;
            TerrainStampCommands.Add(_terrain, preset, new Float3(32f, 1f, 32f));
            EndStep();
            Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        }
        string[] names = [.. TerrainStampPreset.Surfaces.Select(preset => preset.Name)];
        Assert.Equal(names, Order());
        Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));

        foreach (TerrainStampPreset _ in TerrainStampPreset.Surfaces)
            Undo.PerformUndo();
        Assert.Empty(Order());
        foreach (TerrainStampPreset _ in TerrainStampPreset.Surfaces)
            Undo.PerformRedo();
        Assert.Equal(names, Order());

        List<TerrainStampBase> stamps = [];
        _terrain.GetStamps(stamps);
        TerrainSplatStamp cliff = Assert.IsType<TerrainSplatStamp>(stamps[1]);
        Assert.Equal((true, 1, true, 30f, 90f, 8f),
            (cliff.CoverWholeTerrain, cliff.LayerIndex, cliff.Mask.UseSlopeFilter, cliff.Mask.MinSlope, cliff.Mask.MaxSlope, cliff.Mask.SlopeFalloff));
        TerrainSplatStamp snow = Assert.IsType<TerrainSplatStamp>(stamps[2]);
        // Level ground has no top, so it goes by how high the terrain can get
        Assert.Equal((true, 2, true, 70f, 100f, 10f),
            (snow.CoverWholeTerrain, snow.LayerIndex, snow.Mask.UseHeightFilter, snow.Mask.MinHeight, snow.Mask.MaxHeight, snow.Mask.HeightFalloff));
        Assert.True(Assert.IsType<TerrainHoleStamp>(stamps[3]).CutHole);
        Assert.Equal(TerrainDetailStampMode.ClearAll, Assert.IsType<TerrainDetailStamp>(stamps[5]).Mode);
        Assert.Equal(new Float3(32f, 1f, 32f), stamps[5].Transform.Position);
    }

    [Fact]
    public void Add_RulesOnATerrainOfTwoLayers_KeepToTheLayersThereAre()
    {
        while (_data.LayerCount > 2)
            _data.RemoveLayer(2);
        Assert.Equal(1, Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, Float3.Zero)).LayerIndex);
        Assert.Equal(0, Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.AlpineSnow, Float3.Zero)).LayerIndex);
    }

    // A plateau, and a stamp of each surface kind over it
    private List<TerrainStampBase> AddOneOfEach()
    {
        List<TerrainStampBase> stamps = [AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f)];
        foreach (TerrainStampPreset preset in new[] { TerrainStampPreset.Splat, TerrainStampPreset.SlopeCliff, TerrainStampPreset.Hole, TerrainStampPreset.ClearGrass })
            stamps.Add(TerrainStampCommands.Add(_terrain, preset, new Float3(32f, 0f, 32f)));
        stamps.Add(AddMesh("Rock", new Float3(32f, 0f, 32f), new Float3(6f, 4f, 6f)));
        return stamps;
    }

    [Fact]
    public void BakeAll_OfEveryKindTogether_UndoesAndRedoesAsOne()
    {
        _data.SetDetailDensities([Enumerable.Repeat(1f, 65 * 65).ToArray()]);
        List<TerrainStampBase> stamps = AddOneOfEach();
        EndStep();
        int steps = Undo.UndoSteps.Count;
        AssertGround(baked: false);

        Assert.True(TerrainStampCommands.BakeAll(_terrain, out _));
        EndStep();
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        AssertGround(baked: true);
        Undo.PerformUndo();
        AssertGround(baked: false);
        Undo.PerformRedo();
        AssertGround(baked: true);
        Undo.PerformUndo();
        AssertGround(baked: false);

        void AssertGround(bool baked)
        {
            Assert.All(stamps, stamp => Assert.Equal(baked ? null : true, IsOn(stamp)));
            Assert.Equal(baked ? 10f : 0f, _data.GetHeight(32, 32), 1);
            Assert.Equal(baked ? 1f : 0f, _data.GetSplat(32, 32, 1), 2);
            Assert.Equal(baked ? 1f : 0f, _data.GetSplat(40, 32, 1), 2);
            Assert.Equal(baked, _data.IsCellHole(32, 32));
            Assert.Equal(baked ? 0f : 1f, _data.GetDetailDensity(0, 32, 32), 2);

            Assert.Equal(10f, GroundAt(32, 32), 1);
            Assert.Equal(1f, _terrain.GetSplat(32, 32, 1), 2);
            Assert.Equal(1f, _terrain.GetSplat(40, 32, 1), 2);
            Assert.True(_terrain.IsCellHole(32, 32));
            Assert.Equal(0f, _terrain.GetDetailDensity(0, 32, 32), 2);
            Assert.Equal(1f, _terrain.GetDetailDensity(0, 5, 5), 2);
        }
    }

    [Fact]
    public void ToggleReorderAndDuplicate_WorkAcrossKinds()
    {
        List<TerrainStampBase> stamps = AddOneOfEach();
        EndStep();
        TerrainStampCommands.SetEnabled(stamps, false);
        EndStep();
        Assert.Equal(0f, GroundAt(32, 32), 1);
        Assert.False(_terrain.IsCellHole(32, 32));
        Undo.PerformUndo();
        Assert.All(stamps, stamp => Assert.True(stamp.Enabled));
        Assert.Equal(10f, GroundAt(32, 32), 1);
        Assert.True(_terrain.IsCellHole(32, 32));

        TerrainStampCommands.MovePast(stamps[0], stamps[1].GameObject);
        EndStep();
        Assert.Equal(["Paint", "Hill", "Cliff Rule", "Hole", "Clear Grass", "Rock"], Order());
        Undo.PerformUndo();

        // The copy of the second stamp on an object is that stamp's, not the first's
        TerrainSplatStamp second = stamps[0].GameObject.AddComponent<TerrainSplatStamp>();
        second.LayerIndex = 3;
        TerrainSplatStamp? copy = TerrainStampCommands.Duplicate(second);
        Assert.NotNull(copy);
        Assert.NotSame(second, copy);
        Assert.Equal(3, copy.LayerIndex);
    }

    /// <summary>The scene tool is registered for the stamps' shared base, so it has to be found for each kind.</summary>
    [Fact]
    public void SceneTool_AndInspectors_AreFoundForEveryKind()
    {
        EditorRegistries.Reinitialize();
        SceneToolEntry tool = Assert.Single(SceneToolManager.All, entry => entry.Tool is TerrainStampSceneEditor);
        Assert.NotNull(tool.ComponentType);
        foreach (TerrainStampBase stamp in AddOneOfEach().Append(AddPath(TerrainStampPreset.Road)))
        {
            Assert.Same(stamp, stamp.GameObject.GetComponent(tool.ComponentType));
            Assert.IsType<TerrainStampEditor>(EditorRegistries.GetCustomEditor(stamp.GetType()));
        }
    }

    /// <summary>Every control of every kind draws, in each state that shows other ones. An element id used twice throws.</summary>
    [Fact]
    public void Inspectors_DrawEveryKindOfStamp_InEveryState()
    {
        using IDisposable font = UseFont(), grid = UsePropertyGrid();
        TerrainTab tab = TerrainEditor.ActiveTab;
        Guid picked = TerrainEditor.SelectedStamp;
        using IDisposable theme = EditorTheme.PushOrigami();
        try
        {
            Paper paper = new(new NullRenderer(), 500, 2000, new FontAtlasSettings());
            List<TerrainStampBase> stamps = AddOneOfEach();
            stamps.Add(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Detail, Float3.Zero));
            stamps.AddRange(TerrainStampPreset.Paths.Select(AddPath));
            TerrainEditor.ActiveTab = TerrainTab.Stamps;
            foreach (TerrainStampBase stamp in stamps)
            {
                foreach (Action change in StatesOf(stamp))
                {
                    change();
                    TerrainEditor.SelectedStamp = stamp.Identifier;
                    Draw(paper, new TerrainEditor(), _terrain);
                    Draw(paper, new TerrainStampEditor(), stamp);
                }
                // Away from any terrain
                stamp.GameObject.SetParent(null, worldPositionStays: true);
                Draw(paper, new TerrainStampEditor(), stamp);
                stamp.GameObject.SetParent(_terrain.GameObject, worldPositionStays: true);
            }
            foreach (TerrainTab other in new[] { TerrainTab.Height, TerrainTab.Paint, TerrainTab.Holes, TerrainTab.Details })
            {
                TerrainEditor.ActiveTab = other;
                Draw(paper, new TerrainEditor(), _terrain);
            }
        }
        finally
        {
            TerrainEditor.ActiveTab = tab;
            TerrainEditor.SelectedStamp = picked;
        }
    }

    // The font the running editor has, without which no text draws and the theme is made anew each time it is asked for
    private static IDisposable UseFont()
    {
        using Stream? file = typeof(EditorTheme).Assembly.GetManifestResourceStream("Prowl.Editor.Resources.Geist-Regular.ttf");
        Assert.NotNull(file);
        Scribe.FontFile? before = EditorTheme.DefaultFont;
        EditorTheme.DefaultFont = new Scribe.FontFile(file);
        return new Scope(() => EditorTheme.DefaultFont = before);
    }

    // The running editor fills this in. Asset fields are its own, and draw nothing here.
    private static IDisposable UsePropertyGrid()
    {
        PropertyInfo? config = typeof(EditorApplication).GetProperty(nameof(EditorApplication.PropertyGridConfig));
        Assert.NotNull(config);
        object? before = config.GetValue(null);
        config.SetValue(null, new PropertyGridConfig { FallbackFieldDrawer = (_, _, _, _, _, _, _) => true });
        return new Scope(() => config.SetValue(null, before));
    }

    private sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    private static IEnumerable<Action> StatesOf(TerrainStampBase stamp)
    {
        yield return () => { };
        if (stamp is TerrainAreaStamp area)
            yield return () => area.FalloffShape = TerrainStampFalloff.None;
        yield return () => stamp.Enabled = false;
        if (stamp is TerrainHeightStamp height)
        {
            foreach (TerrainStampSource source in Enum.GetValues<TerrainStampSource>())
                yield return () => height.Source = source;
            foreach (TerrainStampShape shape in Enum.GetValues<TerrainStampShape>())
                yield return () => (height.Source, height.Shape) = (TerrainStampSource.Shape, shape);
        }
        if (stamp is TerrainSurfaceStamp surface)
            yield return () => surface.Mask.UseHeightFilter = surface.Mask.UseSlopeFilter = surface.Mask.UseCurvatureFilter = surface.Mask.UseNoiseBreakup = true;
        if (stamp is TerrainDetailStamp detail)
        {
            yield return () => (detail.CoverWholeTerrain, detail.OnlyOnLayer) = (true, true);
            foreach (TerrainDetailStampMode mode in Enum.GetValues<TerrainDetailStampMode>())
                yield return () => detail.Mode = mode;
        }
        if (stamp is TerrainMeshStamp mesh)
        {
            foreach (TerrainStampBlendMode mode in Enum.GetValues<TerrainStampBlendMode>())
                yield return () => (mesh.BlendMode, mesh.Surface) = (mode, TerrainMeshSurface.Bottom);
            yield return () => (mesh.HeightOffset, mesh.SkirtWidth) = (-50f, 0f);
            yield return () => mesh.Mesh = null;
            yield return () => mesh.GameObject.AddComponent<MeshRenderer>().Mesh = Mesh.CreateCube(Float3.One);
        }
        if (stamp is TerrainSplineStamp path)
        {
            yield return () => (path.AffectHeight, path.PaintLayer, path.ClearDetails) = (true, true, true);
            yield return () => TerrainSplineSceneEditor.Pick(path, 1);
            foreach (TerrainStampBlendMode mode in Enum.GetValues<TerrainStampBlendMode>())
                yield return () => path.HeightBlendMode = mode;
            yield return () => (path.AffectHeight, path.PaintLayer, path.ClearDetails, path.Loop) = (false, false, false, true);
            yield return path.Points.Clear;
        }
    }

    /// <summary>Clicking the die of a seed gives it another number, as one step.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SeedDie_RollsAnotherSeed_AndUndoes(bool breakup)
    {
        using IDisposable font = UseFont(), grid = UsePropertyGrid(), theme = EditorTheme.PushOrigami();
        TerrainHeightStamp hill = AddShape("Noise", new Float3(32f, 0f, 32f));
        TerrainSplatStamp paint = Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Splat, Float3.Zero));
        paint.Mask.UseNoiseBreakup = true;
        EndStep();
        int before = Seed(), steps = Undo.UndoSteps.Count;

        Paper paper = new(new NullRenderer(), 500, 2000, new FontAtlasSettings());
        TerrainStampEditor editor = new();
        object target = breakup ? paint : hill;
        Draw(paper, editor, target);
        Float2 die = PointAt(paper, EditorIcons.Dice);
        foreach (bool down in new[] { false, true, false })
        {
            paper.SetPointerState(PaperMouseBtn.Left, die.X, die.Y, down, false);
            Draw(paper, editor, target);
        }
        EndStep();

        int rolled = Seed();
        Assert.NotEqual(before, rolled);
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        Undo.PerformUndo();
        Assert.Equal(before, Seed());
        Undo.PerformRedo();
        Assert.Equal(rolled, Seed());

        int Seed() => breakup ? paint.Mask.BreakupSeed : hill.Seed;
    }

    // Puts the pointer over the one element with a text, and returns where that is
    private static Float2 PointAt(Paper paper, string text)
    {
        Float2 at = Assert.Single(Enumerable.Range(0, paper.ElementCount).Select(i => new ElementHandle(paper, i)),
            element => element.Data.Paragraph == text).Data.LayoutRect.Center;
        paper.SetPointerPosition(at.X, at.Y);
        return at;
    }

    /// <summary>What an inspector has under the cursor is outlined in the scene view, though not once the inspector stops drawing, as nothing clears it then.</summary>
    [Fact]
    public void HoveredStampAndPart_ExpireOnceTheInspectorStopsDrawing()
    {
        using IDisposable font = UseFont(), grid = UsePropertyGrid(), theme = EditorTheme.PushOrigami();
        AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        WithStamps(() =>
        {
            TerrainEditor.SelectedStamp = Guid.Empty;
            Paper stack = new(new NullRenderer(), 500, 2000, new FontAtlasSettings()), inspector = new(new NullRenderer(), 500, 2000, new FontAtlasSettings());
            Draw(stack, new TerrainEditor(), _terrain);
            PointAt(stack, road.GameObject.Name);
            Draw(stack, new TerrainEditor(), _terrain);
            Draw(inspector, new TerrainStampEditor(), road);
            PointAt(inspector, "Paint Layer");
            Draw(inspector, new TerrainStampEditor(), road);
            Assert.Equal((road.Identifier, (road.Identifier, TerrainTab.Paint)), (TerrainEditor.HoveredStamp, TerrainStampGUI.HoveredPart));

            // A scene view that draws before the inspector sees what was under the cursor the frame before
            Time.AdvanceFrame(0.016f);
            Assert.Equal((road.Identifier, (road.Identifier, TerrainTab.Paint)), (TerrainEditor.HoveredStamp, TerrainStampGUI.HoveredPart));
            Time.AdvanceFrame(0.016f);
            Assert.Equal((Guid.Empty, default), (TerrainEditor.HoveredStamp, TerrainStampGUI.HoveredPart));
        });
    }

    /// <summary>With two terrain inspectors sharing one cached editor, a deferred button click modifies the terrain it was drawn for.</summary>
    [Fact]
    public void TerrainEditor_TwoTerrains_DeferredRemoveTargetsDrawnTerrain() => WithTab(TerrainTab.Paint, () =>
    {
        using IDisposable font = UseFont(), grid = UsePropertyGrid(), theme = EditorTheme.PushOrigami();
        GameObject otherGo = new("Other Terrain");
        TerrainComponent other = otherGo.AddComponent<TerrainComponent>();
        TerrainData otherData = new();
        otherData.ResizeHeightmap(65);
        other.Data = otherData;
        Scene.Main.Add(otherGo);

        TerrainEditor editor = new();
        Paper paperA = new(new NullRenderer(), 500, 2000, new FontAtlasSettings());
        Paper paperB = new(new NullRenderer(), 500, 2000, new FontAtlasSettings());
        paperA.BeginFrame(0.1f);
        Origami.BeginFrame(paperA, 0.1f);
        editor.OnGUI(paperA, "a", _terrain);
        Origami.EndFrame(paperA);
        paperA.EndFrame();

        // Drawing B overwrites any shared editor field before A's click fires
        paperB.BeginFrame(0.1f);
        Origami.BeginFrame(paperB, 0.1f);
        editor.OnGUI(paperB, "b", other);
        Origami.EndFrame(paperB);
        paperB.EndFrame();

        // The second action button in DrawPaint's header is "Remove the selected layer" (after "Add a layer")
        ElementHandle remove = Enumerable.Range(0, paperA.ElementCount).Select(i => new ElementHandle(paperA, i))
            .Where(element => element.Data.OnClick != null && element.Data.LayoutRect.Size is { X: 20f, Y: 20f })
            .ElementAt(1);
        remove.Data.OnClick?.Invoke(new Prowl.PaperUI.Events.ClickEvent(remove, remove.Data.LayoutRect, remove.Data.LayoutRect.Center, PaperMouseBtn.Left));

        Assert.Equal(3, _data.LayerCount);
        Assert.Equal(4, otherData.LayerCount);
    });

    private static void Draw(Paper paper, CustomEditor editor, object target)
    {
        for (int frame = 0; frame < 2; frame++)
        {
            paper.BeginFrame(0.1f);
            Origami.BeginFrame(paper, 0.1f);
            editor.OnGUI(paper, "test", target);
            Origami.EndFrame(paper);
            paper.EndFrame();
        }
    }

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls) { }
    }

    [Fact]
    public void MovePast_TradesPlaces_AndUndoes()
    {
        TerrainHeightStamp a = AddPlateau("A", Float3.Zero, 1f);
        TerrainHeightStamp b = AddPlateau("B", Float3.Zero, 1f);
        TerrainHeightStamp c = AddPlateau("C", Float3.Zero, 1f);
        EndStep();

        Assert.Same(b.GameObject, SiblingOf(a, 1));
        TerrainStampCommands.MovePast(a, b.GameObject);
        EndStep();
        Assert.Equal(["B", "A", "C"], Order());

        TerrainStampCommands.MovePast(c, a.GameObject);
        EndStep();
        Assert.Equal(["B", "C", "A"], Order());

        Undo.PerformUndo();
        Undo.PerformUndo();
        Assert.Equal(["A", "B", "C"], Order());

        b.GameObject.SetParent(a.GameObject, worldPositionStays: true);
        Assert.Equal((null, null), (SiblingOf(b, -1), SiblingOf(b, 1)));
    }

    private GameObject? SiblingOf(TerrainStampBase stamp, int direction)
    {
        List<TerrainStampBase> stamps = [];
        _terrain.GetStamps(stamps);
        return TerrainStampCommands.FindSibling(stamps, stamps.IndexOf(stamp), direction);
    }

    /// <summary>A stamp moves with all its object holds past the whole of the next object, be that a stamp, one with others beneath it or a folder of them.</summary>
    [Fact]
    public void MovePast_GoesPastNestedStamps_Folders_AndObjectsOfSeveralStamps()
    {
        TerrainHeightStamp a = AddPlateau("A", Float3.Zero, 1f), child = AddPlateau("Child", Float3.Zero, 1f);
        child.GameObject.SetParent(a.GameObject, worldPositionStays: true);
        GameObject folder = new("Folder");
        folder.SetParent(_terrain.GameObject, worldPositionStays: true);
        TerrainHeightStamp first = AddPlateau("First", Float3.Zero, 1f), last = AddPlateau("Last", Float3.Zero, 1f);
        first.GameObject.SetParent(folder, worldPositionStays: true);
        last.GameObject.SetParent(folder, worldPositionStays: true);
        TerrainHeightStamp b = AddPlateau("B", Float3.Zero, 1f);
        TerrainHoleStamp second = b.GameObject.AddComponent<TerrainHoleStamp>();
        EndStep();
        Assert.Equal(["A", "Child", "First", "Last", "B", "B"], Order());

        Assert.Equal((null, folder), (SiblingOf(a, -1), SiblingOf(a, 1)));
        Assert.Equal((null, null), (SiblingOf(child, -1), SiblingOf(child, 1)));
        Assert.Equal((null, last.GameObject), (SiblingOf(first, -1), SiblingOf(first, 1)));
        Assert.Equal((folder, null), (SiblingOf(b, -1), SiblingOf(b, 1)));
        Assert.Equal((folder, null), (SiblingOf(second, -1), SiblingOf(second, 1)));

        TerrainStampCommands.MovePast(a, folder);
        EndStep();
        Assert.Equal(["First", "Last", "A", "Child", "B", "B"], Order());
        Assert.Same(a.GameObject, SiblingOf(second, -1));
        TerrainStampCommands.MovePast(second, a.GameObject);
        EndStep();
        Assert.Equal(["First", "Last", "B", "B", "A", "Child"], Order());
        Undo.PerformUndo();
        Undo.PerformUndo();
        Assert.Equal(["A", "Child", "First", "Last", "B", "B"], Order());

        // Every other stamp is beneath one on the terrain's own object, which has nothing to go past
        TerrainHeightStamp own = _terrain.GameObject.AddComponent<TerrainHeightStamp>();
        GameObject world = new("World");
        Scene.Main.Add(world);
        _terrain.GameObject.SetParent(world, worldPositionStays: true);
        Assert.Equal((null, null), (SiblingOf(own, -1), SiblingOf(own, 1)));
    }

    [Fact]
    public void Duplicate_FollowsItsSource_KeepsTheSelection_AndUndoes()
    {
        TerrainHeightStamp a = AddPlateau("A", new Float3(20f, 3f, 20f), 7f);
        AddPlateau("B", Float3.Zero, 1f);
        Selection.Select(_terrain.GameObject);
        EndStep();

        TerrainHeightStamp? copy = TerrainStampCommands.Duplicate(a);
        EndStep();
        Assert.NotNull(copy);
        Assert.Equal(["A", "A (1)", "B"], Order());
        Assert.Equal(7f, copy.Height);
        Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));

        // Half its size to the side, where it is seen to be another one
        Assert.Equal(a.Transform.Position + new Float3(8f, 0f, 0f), copy.Transform.Position);

        Undo.PerformUndo();
        Assert.Equal(["A", "B"], Order());
    }

    [Fact]
    public void Duplicate_GoesAlongTheStampsOwnSide_AndLeavesARuleWhereItIs()
    {
        TerrainHeightStamp turned = AddPlateau("Turned", new Float3(20f, 3f, 20f), 7f);
        turned.Transform.LocalEulerAngles = new Float3(0f, 90f, 0f);
        turned.Transform.LocalScale = new Float3(2f, 1f, 1f);
        Float3 aside = CopyOf(turned) - turned.Transform.Position;
        Assert.Equal((0f, 0f, 16f), (MathF.Round(aside.X, 3), MathF.Round(aside.Y, 3), MathF.Round(MathF.Abs(aside.Z), 3)));

        TerrainStampBase rule = TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, new Float3(9f, 0f, 9f));
        Assert.Equal(rule.Transform.Position, CopyOf(rule));

        static Float3 CopyOf(TerrainStampBase stamp)
        {
            TerrainStampBase? copy = TerrainStampCommands.Duplicate(stamp);
            Assert.NotNull(copy);
            return copy.Transform.Position;
        }
    }

    #region Mesh Stamps

    /// <summary>A mesh stamp has no size of its own, so its copy goes aside by the mesh's width as it stands in the world.</summary>
    [Fact]
    public void Duplicate_OfAMesh_GoesAsideByItsWidth()
    {
        TerrainMeshStamp rock = AddMesh("Rock", new Float3(20f, 0f, 20f), new Float3(6f, 4f, 6f));
        rock.Transform.LocalScale = new Float3(3f, 1f, 1f);
        TerrainMeshStamp? copy = TerrainStampCommands.Duplicate(rock);
        Assert.NotNull(copy);
        Assert.Equal(new Float3(29f, 0f, 20f), copy.Transform.Position);

        // Without a mesh, by the box it is shown as
        rock.Mesh = null;
        copy = TerrainStampCommands.Duplicate(rock);
        Assert.NotNull(copy);
        Assert.Equal(new Float3(22f, 0f, 20f), copy.Transform.Position);
    }

    [Fact]
    public void WhyNoEffect_OfAMeshStamp_SaysWhichMeshItNeeds()
    {
        TerrainStampBase stamp = TerrainStampCommands.Add(_terrain, TerrainStampPreset.Mesh, new Float3(32f, 0f, 32f));
        Assert.Contains("Pick a mesh", TerrainStampCommands.WhyNoEffect(stamp));
        MeshRenderer renderer = stamp.GameObject.AddComponent<MeshRenderer>();
        Assert.Contains("Pick a mesh", TerrainStampCommands.WhyNoEffect(stamp));
        renderer.Mesh = Mesh.CreateCube(new Float3(6f, 4f, 6f));
        Assert.Null(TerrainStampCommands.WhyNoEffect(stamp));

        // Its skirt still reaches the terrain from outside, up to its width
        foreach ((float x, float raised) in new[] { (67.1f, 1.69f), (70f, 0.31f) })
        {
            stamp.Transform.Position = new Float3(x, 0f, 32f);
            Assert.Null(TerrainStampCommands.WhyNoEffect(stamp));
            Assert.Equal(raised, GroundAt(64, 32), 0.01f);
        }
        // Then the skirt ends between the edge and the mesh, and further out it is not even near
        foreach (float x in new[] { 70.9f, 72f })
        {
            stamp.Transform.Position = new Float3(x, 0f, 32f);
            Assert.Contains("off the terrain", TerrainStampCommands.WhyNoEffect(stamp));
            Assert.Equal(0f, GroundAt(64, 32));
        }

        Assert.IsType<TerrainMeshStamp>(stamp).Mesh = AssetDatabase.GetOrMissing(Guid.NewGuid(), typeof(Mesh)) as Mesh;
        Assert.Contains("missing", TerrainStampCommands.WhyNoEffect(stamp));
        stamp.Transform.Position = new Float3(32f, 0f, 32f);
        Assert.Equal(0f, GroundAt(32, 32));
    }

    /// <summary>A post can stand between the samples a metre apart, and a mesh has no shape to multiply the ground by.</summary>
    [Fact]
    public void WhyNoEffect_OfAMeshStamp_SaysWhenItIsTooSmallOrMultiplies()
    {
        TerrainMeshStamp post = AddMesh("Post", new Float3(32.5f, 0f, 32.5f), new Float3(0.6f, 4f, 0.6f));
        Assert.Contains("smaller than the gaps", TerrainStampCommands.WhyNoEffect(post));
        Assert.Equal(0f, GroundAt(32, 32));
        post.Transform.Position = new Float3(32.2f, 0f, 32.2f);
        Assert.Null(TerrainStampCommands.WhyNoEffect(post));
        Assert.Equal(2f, GroundAt(32, 32), 0.01f);
        post.BlendMode = TerrainStampBlendMode.Multiply;
        Assert.Contains("Multiply", TerrainStampCommands.WhyNoEffect(post));
    }

    [Fact]
    public void SetTransform_IsOneStep_AndKeepsTheScaleAsGiven()
    {
        TerrainMeshStamp stamp = AddMesh("Rock", new Float3(20f, 0f, 20f), new Float3(6f, 4f, 6f));
        stamp.Transform.LocalScale = new Float3(1f, 0.001f, -2f);
        EndStep();
        Transform at = stamp.Transform;
        (Float3 Position, Quaternion Rotation, Float3 Scale) before = Pose();
        Quaternion turned = Quaternion.AxisAngle(Float3.UnitY, 1f);

        Set(new Float3(30f, 5f, 25f), before.Rotation, before.Scale, "Move Stamp");
        Assert.Equal((new Float3(30f, 5f, 25f), before.Scale), (at.Position, at.LocalScale));
        Set(before.Position, turned, before.Scale, "Rotate Stamp");
        Assert.Equal(1f, MathF.Abs(Quaternion.Dot(turned, at.Rotation)), 0.0001f);
        Set(before.Position, before.Rotation, new Float3(0.5f, 0.002f, -0.0001f), "Scale Stamp");
        Assert.Equal(new Float3(0.5f, 0.002f, -0.0001f), at.LocalScale);

        void Set(Float3 position, Quaternion rotation, Float3 scale, string name)
        {
            int steps = Undo.UndoSteps.Count;
            TerrainStampCommands.SetTransform(stamp, position, rotation, scale, name);
            EndStep();
            Assert.Equal((steps + 1, name), (Undo.UndoSteps.Count, Undo.UndoSteps[^1].Name));
            var after = Pose();
            Undo.PerformUndo();
            Assert.Equal(before, Pose());
            Undo.PerformRedo();
            Assert.Equal(after, Pose());
            // The next one starts from the same place, its redone change still to be seen
            before = after;
        }

        (Float3, Quaternion, Float3) Pose() => (at.Position, at.Rotation, at.LocalScale);
    }

    /// <summary>A mesh stamp reaches as far as its mesh and the skirt around it. Without a mesh it still has a spot to be clicked at.</summary>
    [Fact]
    public void Preview_OfAMeshStamp_ReachesPastTheMeshByItsSkirt()
    {
        TerrainMeshStamp stamp = AddMesh("Rock", new Float3(20f, 3f, 30f), new Float3(6f, 4f, 10f));
        stamp.Transform.LocalEulerAngles = new Float3(0f, 90f, 0f);
        stamp.SkirtWidth = 2f;
        AssertReach(7f, 5f);
        stamp.SkirtWidth = 0f;
        AssertReach(5f, 3f);
        stamp.SkirtWidth = -5f;
        AssertReach(5f, 3f);
        stamp.Mesh = null;
        AssertReach(2f, 2f);

        void AssertReach(float x, float z)
        {
            AABB reach = Assert.NotNull(TerrainStampPreview.ReachOf(stamp));
            Assert.Equal((20f - x, 30f - z, 20f + x, 30f + z), (MathF.Round(reach.Min.X, 3), MathF.Round(reach.Min.Z, 3), MathF.Round(reach.Max.X, 3), MathF.Round(reach.Max.Z, 3)));
            foreach (int side in new[] { -1, 1 })
            {
                Assert.True(TerrainStampPreview.IsOver(stamp, new Float3(20f + side * (x - 0.1f), 90f, 30f + side * (z - 0.1f))));
                Assert.False(TerrainStampPreview.IsOver(stamp, new Float3(20f + side * (x + 0.1f), 0f, 30f)));
                Assert.False(TerrainStampPreview.IsOver(stamp, new Float3(20f, 0f, 30f + side * (z + 0.1f))));
            }
        }
    }

    #endregion

    #region Layers And Details

    /// <summary>
    /// Removing a layer moves the later ones down a number. Each stamp keeps to its own, one that used the layer removed
    /// is turned off instead of painting with the next, a path only stops painting, and undoing it brings all of it back.
    /// </summary>
    [Fact]
    public void RemoveLayer_KeepsStampsToTheirLayers_AndUndoes()
    {
        while (_data.LayerCount < 4)
            _data.AddLayer(new TerrainLayer());
        TerrainLayer[] layers = [.. _data.Layers];
        TerrainSplatStamp before = Paint(0), removed = Paint(1), after = Paint(3), off = Paint(2);
        off.Enabled = false;
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road), unpainted = AddPath(TerrainStampPreset.River), gravel = AddPath(TerrainStampPreset.Road);
        (road.LayerIndex, unpainted.LayerIndex, gravel.LayerIndex) = (1, 1, 3);
        TerrainDetailStamp filtered = AddDetail(1, filter: true), anywhere = AddDetail(1, filter: false), later = AddDetail(2, filter: true);
        TerrainStampBase[] all = [before, removed, after, off, road, unpainted, gravel, filtered, anywhere, later];
        EndStep();
        foreach (int none in new[] { -1, 4 })
            Assert.False(TerrainStampCommands.RemoveLayer(_terrain, none));
        AssertThere();
        int steps = Undo.UndoSteps.Count;
        TerrainSnapshot untouched = _data.Capture();

        Assert.True(TerrainStampCommands.RemoveLayer(_terrain, 1));
        EndStep();
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        AssertRemoved();
        Undo.PerformUndo();
        AssertThere();
        // The same package again, which an edit made before the removal still undoes to
        Assert.True(_data.Restore(untouched));
        Undo.PerformRedo();
        AssertRemoved();
        Undo.PerformUndo();
        AssertThere();

        void AssertRemoved()
        {
            Assert.Equal([layers[0], layers[2], layers[3]], _data.Layers);
            Assert.Equal([true, false, true, false, true, true, true, false, true, true], all.Select(stamp => stamp.Enabled));
            Assert.Equal((0, 2, 1, 1), (before.LayerIndex, after.LayerIndex, off.LayerIndex, later.RequiredLayerIndex));
            Assert.Equal((false, true, false), (road.PaintLayer, road.AffectHeight, unpainted.PaintLayer));
            Assert.Equal((true, 2), (gravel.PaintLayer, gravel.LayerIndex));
        }

        void AssertThere()
        {
            Assert.Equal(layers, _data.Layers);
            Assert.Equal([true, true, true, false, true, true, true, true, true, true], all.Select(stamp => stamp.Enabled));
            Assert.Equal((true, false, true, 3), (road.PaintLayer, unpainted.PaintLayer, gravel.PaintLayer, gravel.LayerIndex));
            Assert.Equal((0, 1, 3, 2, 1, 2), (before.LayerIndex, removed.LayerIndex, after.LayerIndex, off.LayerIndex, road.LayerIndex, later.RequiredLayerIndex));
        }

        TerrainSplatStamp Paint(int layer)
        {
            TerrainSplatStamp stamp = Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Splat, new Float3(32f, 0f, 32f)));
            stamp.LayerIndex = layer;
            return stamp;
        }

        TerrainDetailStamp AddDetail(int layer, bool filter)
        {
            TerrainDetailStamp stamp = Assert.IsType<TerrainDetailStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Detail, new Float3(32f, 0f, 32f)));
            (stamp.RequiredLayerIndex, stamp.OnlyOnLayer) = (layer, filter);
            return stamp;
        }
    }

    /// <summary>A stamp on a layer past the last paints the last, so it is that one it goes by as layers are removed.</summary>
    [Fact]
    public void RemoveLayer_TakesAStampPastTheLastLayer_AsOnTheLast()
    {
        while (_data.LayerCount > 3)
            _data.RemoveLayer(3);
        while (_data.LayerCount < 3)
            _data.AddLayer(new TerrainLayer());
        TerrainSplatStamp paint = Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Splat, new Float3(32f, 0f, 32f)));
        paint.LayerIndex = 5;
        EndStep();

        Assert.True(TerrainStampCommands.RemoveLayer(_terrain, 2));
        EndStep();
        Assert.False(paint.Enabled);
        Undo.PerformUndo();
        Assert.Equal((true, 5), (paint.Enabled, paint.LayerIndex));

        Assert.True(TerrainStampCommands.RemoveLayer(_terrain, 1));
        Assert.Equal((true, 1), (paint.Enabled, paint.LayerIndex));
    }

    [Fact]
    public void RemoveLayer_LeavesTheLast_AndTheStampsOnIt()
    {
        while (_data.LayerCount > 1)
            _data.RemoveLayer(1);
        TerrainStampBase paint = TerrainStampCommands.Add(_terrain, TerrainStampPreset.Splat, Float3.Zero);
        EndStep();
        int steps = Undo.UndoSteps.Count;
        Assert.False(TerrainStampCommands.RemoveLayer(_terrain, 0));
        EndStep();
        Assert.Equal((1, true, steps), (_data.LayerCount, paint.Enabled, Undo.UndoSteps.Count));
    }

    [Fact]
    public void RemoveDetail_KeepsStampsToTheirDetails_AndUndoes()
    {
        while (_data.DetailPrototypes.Count < 3)
            _data.AddDetailPrototype(new DetailPrototype());
        _data.SetDetailDensities([.. Enumerable.Range(0, 3).Select(_ => new float[65 * 65])]);
        DetailPrototype[] details = [.. _data.DetailPrototypes];
        TerrainDetailStamp[] stamps = [Grow(0), Grow(1), Grow(2), Grow(1)];
        stamps[3].Mode = TerrainDetailStampMode.ClearAll;
        stamps[3].Transform.Position = new Float3(8f, 0f, 8f);
        EndStep();
        GroundAt(0, 0);
        Assert.Equal((1f, 1f, 1f), (Density(0), Density(1), Density(2)));

        Assert.True(TerrainStampCommands.RemoveDetail(_terrain, 1));
        EndStep();
        Assert.Equal([details[0], details[2]], _data.DetailPrototypes);
        Assert.Equal([true, false, true, true], stamps.Select(stamp => stamp.Enabled));
        Assert.Equal((0, 1), (stamps[0].PrototypeIndex, stamps[2].PrototypeIndex));
        GroundAt(0, 0);
        Assert.Equal((1f, 1f), (Density(0), Density(1)));

        Undo.PerformUndo();
        Assert.Equal(details, _data.DetailPrototypes);
        Assert.All(stamps, stamp => Assert.True(stamp.Enabled));
        Assert.Equal([0, 1, 2, 1], stamps.Select(stamp => stamp.PrototypeIndex));
        GroundAt(0, 0);
        Assert.Equal((1f, 1f, 1f), (Density(0), Density(1), Density(2)));
        Assert.False(TerrainStampCommands.RemoveDetail(_terrain, 3));
        Assert.False(TerrainStampCommands.RemoveDetail(_terrain, -1));

        float Density(int prototype) => _terrain.GetDetailDensity(prototype, 40, 40);

        TerrainDetailStamp Grow(int prototype)
        {
            TerrainDetailStamp stamp = Assert.IsType<TerrainDetailStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Detail, new Float3(40f, 0f, 40f)));
            (stamp.PrototypeIndex, stamp.Mode, stamp.FalloffShape, stamp.Density) = (prototype, TerrainDetailStampMode.Set, TerrainStampFalloff.None, 1f);
            stamp.Mask = new TerrainStampMask();
            return stamp;
        }
    }

    #endregion

    #region Presets And Helpers

    [Fact]
    public void Presets_PickTheLayerNamedForThem()
    {
        while (_data.LayerCount < 5)
            _data.AddLayer(new TerrainLayer());
        string[] names = ["Grass", "Beach Sand", "Forest Gravel", "Alpine SNOW", "Grey Cliff"];
        for (int i = 0; i < names.Length; i++)
            _data.Layers[i].Albedo = new Texture2D(2, 2) { Name = names[i] };

        Assert.Equal(4, LayerOf(TerrainStampPreset.SlopeCliff));
        Assert.Equal(3, LayerOf(TerrainStampPreset.AlpineSnow));
        Assert.Equal(1, LayerOf(TerrainStampPreset.Splat));
        Assert.Equal(2, AddPath(TerrainStampPreset.Road).LayerIndex);

        // The first word counts for more than the first layer
        _data.Layers[0].Albedo = new Texture2D(2, 2) { Name = "Dirt Road" };
        Assert.Equal(0, AddPath(TerrainStampPreset.Road).LayerIndex);
        Assert.Equal(7, TerrainStampCommands.FindLayer(_terrain, 7, "lava") + 7);
        Assert.Equal(0, TerrainStampCommands.FindLayer(null, 2, "snow"));

        int LayerOf(TerrainStampPreset preset) => Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, preset, Float3.Zero)).LayerIndex;
    }

    /// <summary>The rule goes by the ground as it is drawn, stamps included and wherever the terrain stands.</summary>
    [Fact]
    public void SnowRule_StartsInTheTopOfTheGroundThereIs()
    {
        RaiseSlope();
        _terrain.Transform.Position = new Float3(0f, -50f, 0f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        (float low, float high) = TerrainStampCommands.HeightRangeOf(_terrain);
        Assert.Equal((10f, 42f), (MathF.Round(low), MathF.Round(high)));

        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 34f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        TerrainStampMask snow = Assert.IsType<TerrainSplatStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.AlpineSnow, Float3.Zero)).Mask;
        // From 10 m up to the hill's edge at 64, of which the top three tenths start at 47.8
        Assert.Equal(47.8f, snow.MinHeight, 0.5f);
        Assert.Equal((100f, 5.4f), (snow.MaxHeight, MathF.Round(snow.HeightFalloff, 1)));
        hill.Enabled = false;
    }

    /// <summary>A filter just turned on leaves some ground out, and one set by hand is never changed by turning it off and on.</summary>
    [Fact]
    public void MaskFilters_StartWhereTheyShow_AndKeepWhatWasSet()
    {
        RaiseSlope();
        TerrainStampMask mask = new();
        TerrainStampCommands.FilterBySlope(mask);
        TerrainStampCommands.FilterByHeight(mask, _terrain);
        TerrainStampCommands.FilterByCurve(mask);
        Assert.Equal((true, 30f, 90f), (mask.UseSlopeFilter, mask.MinSlope, mask.MaxSlope));
        Assert.Equal((true, 100f), (mask.UseHeightFilter, mask.MaxHeight));
        Assert.Equal(29.2f, mask.MinHeight, 0.3f);
        Assert.Equal((true, true), (mask.UseCurvatureFilter, TerrainStampCommands.KeepsToDips(mask)));

        (mask.MinSlope, mask.MaxSlope, mask.MinHeight, mask.MaxHeight) = (0f, 20f, 5f, 12f);
        TerrainStampCommands.LimitToCurve(mask, dips: false, 0.8f);
        TerrainStampCommands.FilterBySlope(mask);
        TerrainStampCommands.FilterByHeight(mask, _terrain);
        TerrainStampCommands.FilterByCurve(mask);
        Assert.Equal((0f, 20f, 5f, 12f), (mask.MinSlope, mask.MaxSlope, mask.MinHeight, mask.MaxHeight));
        Assert.Equal((false, 0.8f), (TerrainStampCommands.KeepsToDips(mask), MathF.Round(TerrainStampCommands.SensitivityOf(mask), 3)));

        // More sensitive takes in gentler ground
        float last = float.MaxValue;
        foreach (float sensitivity in new[] { 0f, 0.25f, 0.5f, 0.75f, 1f })
        {
            TerrainStampCommands.LimitToCurve(mask, dips: false, sensitivity);
            Assert.Equal(sensitivity, TerrainStampCommands.SensitivityOf(mask), 0.001f);
            Assert.True(mask.MinCurvature < last && mask.MinCurvature > 0f);
            last = mask.MinCurvature;
        }
    }

    /// <summary>Dips paint the bottom of a crater and bumps its rim, at the sensitivity the filter starts with.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DipsAndBumps_TellABowlFromItsRim(bool dips)
    {
        _data.SetHeights([.. Enumerable.Repeat(0.5f, 65 * 65)]);
        TerrainHeightStamp crater = AddShape("Crater", new Float3(32f, 50f, 32f));
        TerrainSplatStamp paint = _terrain.GameObject.AddComponent<TerrainSplatStamp>();
        (paint.CoverWholeTerrain, paint.LayerIndex, paint.Mask.UseCurvatureFilter) = (true, 1, true);
        TerrainStampCommands.LimitToCurve(paint.Mask, dips, 0.5f);
        crater.Size = new Float2(60f, 60f);
        GroundAt(32, 32);

        // The rim's crest is a little over three quarters of the way out, the level ground outside past all of it
        Assert.Equal(dips ? 1f : 0f, _terrain.GetSplat(32, 32, 1), 0.05f);
        Assert.Equal(dips ? 0f : 1f, _terrain.GetSplat(32 + 23, 32, 1), 0.05f);
        Assert.Equal(0f, _terrain.GetSplat(1, 1, 1), 0.05f);
    }

    [Fact]
    public void SpawnPoint_IsWhereTheViewMeetsTheGround_ElseTheMiddle()
    {
        RaiseSlope();
        Float3 hit = TerrainStampCommands.SpawnPointOf(_terrain, new Ray(new Float3(12f, 90f, 48f), -Float3.UnitY));
        Assert.Equal(0f, Float3.Length(hit - new Float3(12f, SlopeAt(12f), 48f)), 0.05f);
        Float3 middle = TerrainStampCommands.CenterOf(_terrain);
        Assert.Equal(middle, TerrainStampCommands.SpawnPointOf(_terrain, new Ray(new Float3(12f, 90f, 48f), Float3.UnitY)));
        Assert.Equal(SlopeAt(32f), middle.Y, 0.05f);
    }

    /// <summary>A new terrain's ground stands at world height 0 with room to dig below it, so a crater is a crater at once.</summary>
    [Fact]
    public void CreateTerrain_StartsAQuarterUp_WithItsGroundAtWorldZero()
    {
        TerrainComponent terrain = TerrainCreator.CreateTerrain(null);
        TerrainData? data = terrain.Data;
        Assert.NotNull(data);
        Assert.Equal(data.Height * 0.25f, data.GetHeight(0, 0), 0.01f);
        Assert.Equal(data.Height * 0.25f, data.GetHeight(300, 200), 0.01f);
        Float3 middle = TerrainStampCommands.CenterOf(terrain);
        Assert.Equal(0f, middle.Y, 0.0001f);

        TerrainStampBase crater = TerrainStampCommands.Add(terrain, TerrainStampPreset.Shapes.Single(preset => preset.Name == "Crater"), middle);
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(crater));
        TerrainStampBase river = TerrainStampCommands.Add(terrain, TerrainStampPreset.River, middle + new Float3(200f, 0f, 0f));
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(river));
        terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        Assert.Equal(-15f, terrain.GetInterpolatedHeight(0.5f, 0.5f) + terrain.Transform.Position.Y, 0.1f);
    }

    [Fact]
    public void WhyNoEffect_SaysWhatKeepsAStampFromDoingAnything()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        Assert.Null(TerrainStampCommands.WhyNoEffect(hill));
        hill.Enabled = false;
        Assert.Null(TerrainStampCommands.WhyNoEffect(hill));

        hill.Transform.Position = new Float3(200f, 0f, 32f);
        AssertSays(hill, "off the terrain");
        hill.Transform.Position = new Float3(70f, 0f, 32f);
        Assert.Null(TerrainStampCommands.WhyNoEffect(hill));
        hill.Source = TerrainStampSource.Texture;
        AssertSays(hill, "heightmap image");
        (hill.Source, hill.BlendMode) = (TerrainStampSource.Shape, TerrainStampBlendMode.Multiply);
        AssertSays(hill, "Plateau");
        hill.Invert = true;
        Assert.Null(TerrainStampCommands.WhyNoEffect(hill));

        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        Assert.Null(TerrainStampCommands.WhyNoEffect(road));
        (road.AffectHeight, road.PaintLayer, road.ClearDetails) = (false, false, false);
        AssertSays(road, "Turn on shaping");
        road.Points.RemoveRange(1, 2);
        AssertSays(road, "two points");

        TerrainStampBase rule = TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, new Float3(900f, 0f, 0f));
        TerrainStampBase grass = TerrainStampCommands.Add(_terrain, TerrainStampPreset.Detail, new Float3(32f, 0f, 32f));
        Assert.Null(TerrainStampCommands.WhyNoEffect(rule));
        while (_data.LayerCount > 1)
            _data.RemoveLayer(1);
        while (_data.DetailPrototypes.Count > 0)
            _data.RemoveDetailPrototype(0);
        AssertSays(rule, "only one material layer");
        AssertSays(grass, "no grass or details");

        grass.GameObject.SetParent(null, worldPositionStays: true);
        AssertSays(grass, "child of a Terrain");
        _terrain.Data = null;
        AssertSays(rule, "no Terrain Data");

        static void AssertSays(TerrainStampBase stamp, string part) => Assert.Contains(part, TerrainStampCommands.WhyNoEffect(stamp));
    }

    [Fact]
    public void PlaceUnder_TakesTheTerrainItStandsOver_AndUndoes()
    {
        TerrainComponent neighbor = AddNeighbor();
        TerrainHeightStamp stamp = AddPlateau("Loose", new Float3(20f, 0f, 90f), 10f);
        stamp.GameObject.SetParent(null, worldPositionStays: true);
        EndStep();
        Assert.Same(neighbor, TerrainStampCommands.FindTerrainFor(stamp.GameObject));
        TerrainStampCommands.PlaceUnder(stamp, neighbor);
        EndStep();
        Assert.Same(neighbor, TerrainStampCommands.FindTerrain(stamp.GameObject));
        Assert.Equal(new Float3(20f, 0f, 90f), stamp.Transform.Position);
        Undo.PerformUndo();
        Assert.Null(TerrainStampCommands.FindTerrain(stamp.GameObject));

        stamp.Transform.Position = new Float3(-500f, 0f, 0f);
        Assert.NotNull(TerrainStampCommands.FindTerrainFor(stamp.GameObject));
    }

    /// <summary>The marker of a stamp ends where the middle of its shape puts the ground, which for a crater is down in the bowl.</summary>
    [Theory]
    [InlineData("Crater", TerrainStampBlendMode.Add, false, "15 m deep")]
    [InlineData("Crater", TerrainStampBlendMode.Add, true, "15 m high")]
    [InlineData("Crater", TerrainStampBlendMode.Subtract, false, "15 m high")]
    [InlineData("Dome", TerrainStampBlendMode.Add, false, "20 m high")]
    [InlineData("Dome", TerrainStampBlendMode.Subtract, false, "20 m deep")]
    [InlineData("Peak", TerrainStampBlendMode.Max, false, "Max 35 m")]
    [InlineData("Noise", TerrainStampBlendMode.Add, false, "25 m high")]
    [InlineData("Pyramid", TerrainStampBlendMode.Max, false, "Max 35 m")]
    [InlineData("Ridge", TerrainStampBlendMode.Add, false, "25 m high")]
    [InlineData("Slope", TerrainStampBlendMode.Add, false, "15 m high")]
    public void Marker_EndsAtTheMiddleOfTheShape(string name, TerrainStampBlendMode mode, bool invert, string label)
    {
        _data.SetHeights([.. Enumerable.Repeat(0.4f, 65 * 65)]);
        TerrainHeightStamp stamp = AddShape(name, new Float3(32f, 40f, 32f));
        (stamp.BlendMode, stamp.Invert) = (mode, invert);
        (Float3 foot, Float3 head) = TerrainStampPreview.Stem(_terrain, stamp);
        Assert.Equal(40.2f, foot.Y, 0.01f);
        Assert.Equal(GroundAt(32, 32) + 0.2f, head.Y, 0.05f);
        Assert.EndsWith(label, TerrainStampPreview.Describe(stamp));
    }

    /// <summary>The marker of a stamp over another starts on the ground that one makes, and off the terrain at the stamp itself.</summary>
    [Fact]
    public void Marker_StartsOnTheStampsBeneath()
    {
        AddShape("Dome", new Float3(32f, 0f, 32f));
        TerrainHeightStamp upper = AddShape("Dome", new Float3(32f, 0f, 32f));
        (Float3 foot, Float3 head) = TerrainStampPreview.Stem(_terrain, upper);
        Assert.Equal(20.2f, foot.Y, 0.05f);
        Assert.Equal(GroundAt(32, 32) + 0.2f, head.Y, 0.05f);
        Assert.Equal(40.2f, head.Y, 0.05f);

        upper.Transform.Position = new Float3(500f, 7f, 32f);
        Assert.Equal((7.2f, 7.2f), (TerrainStampPreview.Stem(_terrain, upper).Foot.Y, TerrainStampPreview.Stem(null, upper).Foot.Y));
    }

    /// <summary>The ring of a hole stamp runs along the edge of the hole, whatever its fade and cutoff.</summary>
    [Theory]
    [InlineData(TerrainStampFalloff.Circular, 0.6f, 1f, 0.5f)]
    [InlineData(TerrainStampFalloff.Circular, 1f, 2f, 0.3f)]
    [InlineData(TerrainStampFalloff.Box, 0.8f, 1f, 0.8f)]
    [InlineData(TerrainStampFalloff.None, 0.8f, 1f, 0.8f)]
    public void HoleRing_IsWhereTheGroundIsCut(TerrainStampFalloff shape, float falloff, float curve, float cutoff)
    {
        TerrainHoleStamp hole = Assert.IsType<TerrainHoleStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Hole, new Float3(32f, 0f, 32f)));
        (hole.Size, hole.FalloffShape, hole.Falloff, hole.FalloffCurve, hole.EdgeCutoff) = (new Float2(56f, 56f), shape, falloff, curve, cutoff);
        GroundAt(0, 0);
        int cut = Enumerable.Range(0, 32).Count(i => _terrain.IsCellHole(32 + i, 32));
        Assert.Equal(cut, hole.GetCutScale() * 28f, 1f);
        Assert.InRange(cut, 3, 28);
    }

    #endregion

    [Fact]
    public void Delete_TakesTheObjectOnlyWhereItHoldsNothingElse()
    {
        TerrainHeightStamp own = _terrain.GameObject.AddComponent<TerrainHeightStamp>();
        TerrainHeightStamp group = AddPlateau("Group", Float3.Zero, 1f);
        TerrainHeightStamp child = AddPlateau("Child", Float3.Zero, 1f);
        child.GameObject.SetParent(group.GameObject, worldPositionStays: true);
        EndStep();
        Assert.False(TerrainStampCommands.CanDuplicate(own));

        TerrainStampCommands.Delete(own);
        TerrainStampCommands.Delete(group);
        EndStep();
        Assert.True(_terrain.IsValid());
        Assert.Equal(["Child"], Order());

        TerrainStampCommands.Delete(child);
        EndStep();
        Assert.Empty(Order());
        Assert.Empty(Assert.Single(_terrain.GameObject.Children).Children);
    }

    [Fact]
    public void FindTerrain_TakesTheNearest_EvenTurnedOff()
    {
        GameObject inner = new("Inner");
        inner.SetParent(_terrain.GameObject);
        TerrainComponent nearest = inner.AddComponent<TerrainComponent>();
        inner.Enabled = false;
        GameObject go = new("Stamp");
        go.SetParent(inner);

        Assert.Same(nearest, TerrainStampCommands.FindTerrain(go));
        Assert.Same(_terrain, TerrainStampCommands.FindTerrain(_terrain.GameObject));
        Assert.Null(TerrainStampCommands.FindTerrain(new GameObject("Loose")));
    }

    /// <summary>The outline drawn in the scene view encloses exactly the ground a turned, stretched stamp changes.</summary>
    [Theory]
    [InlineData(TerrainStampFalloff.None)]
    [InlineData(TerrainStampFalloff.Circular)]
    public void Outline_MatchesTheGroundTheStampChanges(TerrainStampFalloff falloff)
    {
        TerrainHeightStamp stamp = AddPlateau("Turned", new Float3(32f, 0f, 32f), 10f);
        stamp.FalloffShape = falloff;
        stamp.Falloff = 0f;
        stamp.Size = new Float2(44f, 14f);
        stamp.Transform.LocalEulerAngles = new Float3(0f, 30f, 0f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);

        // The box around it is as tight as its corners or its curve let it be
        Float2[] edge = [.. Enumerable.Range(0, 48).Select(i => TerrainStampPreview.OutlinePoint(stamp, i, 1f))];
        AABB? reach = TerrainStampPreview.ReachOf(stamp);
        Assert.NotNull(reach);
        Assert.Equal(edge.Min(at => at.X), reach.Value.Min.X, 0.1f);
        Assert.Equal(edge.Max(at => at.X), reach.Value.Max.X, 0.1f);
        Assert.Equal(edge.Min(at => at.Y), reach.Value.Min.Z, 0.1f);
        Assert.Equal(edge.Max(at => at.Y), reach.Value.Max.Z, 0.1f);

        for (int i = 0; i < 48; i++)
        {
            Assert.True(HeightAt(TerrainStampPreview.OutlinePoint(stamp, i, 0.75f)) > 5f, $"point {i} is inside");
            Assert.True(HeightAt(TerrainStampPreview.OutlinePoint(stamp, i, 1.3f)) < 5f, $"point {i} is outside");
        }

        float HeightAt(Float2 at) => _terrain.GetInterpolatedHeight(at.X / 64f, at.Y / 64f);
    }

    #region Paths

    private TerrainSplineStamp AddPath(TerrainStampPreset preset) =>
        Assert.IsType<TerrainSplineStamp>(TerrainStampCommands.Add(_terrain, preset, new Float3(32f, 0f, 32f)));

    // Ground rising a metre for every two along x, from 10
    private void RaiseSlope() => _data.SetHeights([.. Enumerable.Range(0, 65 * 65).Select(i => SlopeAt(i % 65) / 100f)]);

    private static float SlopeAt(float x) => 10f + x * 0.5f;

    private static Float3[] PointsOf(TerrainSplineStamp path) => [.. Enumerable.Range(0, path.Points.Count).Select(i => TerrainStampCommands.PointOf(path, i))];

    private static void AssertOnSlope(TerrainSplineStamp path) =>
        Assert.All(PointsOf(path), point => Assert.Equal(SlopeAt(point.X), point.Y, 0.02f));

    [Fact]
    public void Add_PathPresets_LieOnTheGround_AndAreOneStepEach()
    {
        RaiseSlope();
        foreach (TerrainStampPreset preset in TerrainStampPreset.Paths)
        {
            int steps = Undo.UndoSteps.Count;
            AddPath(preset);
            EndStep();
            Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        }
        Undo.PerformUndo();
        Undo.PerformUndo();
        Assert.Empty(Order());
        Undo.PerformRedo();
        Undo.PerformRedo();
        Assert.Equal(["Road", "River"], Order());

        List<TerrainSplineStamp> paths = [];
        _terrain.GetStamps(paths);
        TerrainSplineStamp road = paths[0], river = paths[1];
        Assert.Equal((TerrainStampBlendMode.Set, 8f, 6f, 0f, true, 1, true),
            (road.HeightBlendMode, road.Width, road.BankFalloff, road.HeightOffset, road.PaintLayer, road.LayerIndex, road.ClearDetails));
        Assert.Equal((TerrainStampBlendMode.Min, 10f, 8f, -4f, false, true),
            (river.HeightBlendMode, river.Width, river.BankFalloff, river.HeightOffset, river.PaintLayer, river.ClearDetails));
        Assert.Equal((3, 3), (road.Points.Count, river.Points.Count));
        AssertOnSlope(road);

        // The road's banks reach the river's middle point, which was put on the ground the road had already leveled
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        Float3 middle = TerrainStampCommands.PointOf(river, 1);
        Assert.Equal(TerrainStampCommands.PointOf(road, 1).Y, middle.Y, 0.05f);
        Assert.Equal(middle.Y - 4f, GroundAt(32, 37), 0.05f);
    }

    [Fact]
    public void Add_ARoadOnATerrainOfOneLayer_LeavesThePaintAlone()
    {
        while (_data.LayerCount > 1)
            _data.RemoveLayer(1);
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        Assert.Equal((false, 0), (road.PaintLayer, road.LayerIndex));
    }

    /// <summary>No height of its own puts a point of a path scaled flat on the ground, so every point edit leaves it as it is.</summary>
    [Fact]
    public void SnapToGround_KeepsThePointsOfAPathScaledFlat()
    {
        RaiseSlope();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Transform.LocalScale = new Float3(1f, 0f, 1f);
        Float3[] before = [.. road.Points.Select(point => point.LocalPosition)];
        TerrainStampCommands.SnapToGround(road);
        TerrainStampCommands.MovePoint(road, 1, new Float3(32f, 12f, 32f));
        Assert.Equal(-1, TerrainStampCommands.InsertPoint(road, new Float3(20f, 12f, 32f)));
        Assert.Equal(-1, TerrainStampCommands.AddPoint(road));
        Assert.Equal(before, road.Points.Select(point => point.LocalPosition));
    }

    /// <summary>A path stands on the ground it runs over, not on what it makes of it, so doing it again changes nothing.</summary>
    [Theory]
    [InlineData("Road")]
    [InlineData("River")]
    public void SnapToGround_FollowsTheGroundBeneathThePath_AndUndoes(string preset)
    {
        TerrainSplineStamp path = AddPath(TerrainStampPreset.Paths.Single(p => p.Name == preset));
        path.Points[2].LocalPosition += new Float3(200f, 7f, 0f);
        EndStep();
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        Float3[] flat = PointsOf(path);

        RaiseSlope();
        for (int i = 0; i < 3; i++)
        {
            TerrainStampCommands.SnapToGround(path);
            EndStep();
            _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
            Assert.Equal(SlopeAt(8f), TerrainStampCommands.PointOf(path, 0).Y, 0.02f);
            Assert.Equal(SlopeAt(32f), TerrainStampCommands.PointOf(path, 1).Y, 0.02f);
            Assert.Equal(7f, TerrainStampCommands.PointOf(path, 2).Y, 0.001f);
        }
        while (Undo.UndoDescription.Contains("Drop Points to Ground"))
            Undo.PerformUndo();
        Assert.Equal(flat, PointsOf(path));
        Undo.PerformRedo();
        Assert.Equal(SlopeAt(32f), TerrainStampCommands.PointOf(path, 1).Y, 0.02f);
    }

    /// <summary>A stamp drops onto the ground beneath it with the stamps before it, not onto what it makes of that itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SnapToGround_MovesAStampOntoTheGroundBeneathIt_AndUndoes(bool mesh)
    {
        AddPlateau("Under", new Float3(32f, 0f, 32f), 12f);
        Float3 start = new(32f, 50f, 32f);
        TerrainStampBase stamp = mesh ? AddMesh("Rock", start, new Float3(6f, 4f, 6f)) : AddPlateau("Over", start, 5f);
        stamp.Transform.LocalEulerAngles = new Float3(0f, 30f, 0f);
        stamp.Transform.LocalScale = new Float3(2f, 1f, 1f);
        EndStep();
        int steps = Undo.UndoSteps.Count;

        // Again changes nothing
        for (int i = 0; i < 2; i++)
        {
            TerrainStampCommands.SnapToGround(stamp);
            EndStep();
            GroundAt(32, 32);
            Assert.Equal(12f, stamp.Transform.Position.Y, 0.01f);
            Assert.Equal((32f, 32f, new Float3(2f, 1f, 1f)), (stamp.Transform.Position.X, stamp.Transform.Position.Z, stamp.Transform.LocalScale));
            Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        }
        Undo.PerformUndo();
        Assert.Equal(start, stamp.Transform.Position);
        Undo.PerformRedo();
        Assert.Equal(12f, stamp.Transform.Position.Y, 0.01f);

        stamp.Transform.Position = new Float3(500f, 50f, 32f);
        EndStep();
        steps = Undo.UndoSteps.Count;
        TerrainStampCommands.SnapToGround(stamp);
        EndStep();
        Assert.Equal((50f, steps), (stamp.Transform.Position.Y, Undo.UndoSteps.Count));
    }

    [Fact]
    public void CanDropWhole_OnlyWhereTheStampHasAnObjectToMove()
    {
        Assert.All(AddOneOfEach(), stamp => Assert.Equal(!TerrainStampCommands.IsPlaceless(stamp), TerrainStampCommands.CanDropWhole(stamp)));
        Assert.True(TerrainStampCommands.CanDropWhole(AddMesh("Rock", Float3.Zero, Float3.One)));
        Assert.False(TerrainStampCommands.CanDropWhole(TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, Float3.Zero)));
        Assert.False(TerrainStampCommands.CanDropWhole(AddPath(TerrainStampPreset.Road)));
        Assert.False(TerrainStampCommands.CanDropWhole(_terrain.GameObject.AddComponent<TerrainHeightStamp>()));
    }

    /// <summary>An empty childless object selected with a whole-terrain rule still keeps its move gizmo.</summary>
    [Fact]
    public void SuppressTransformGizmo_FalseWhenEmptyObjectIsSelectedWithPlacelessRule()
    {
        TerrainStampBase rule = TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, Float3.Zero);
        GameObject empty = new("Empty");
        Scene.Main.Add(empty);
        TerrainStampSceneEditor tool = new();
        Selection.Select(rule.GameObject);
        Assert.True(tool.SuppressTransformGizmo);

        Selection.ReplaceSelection([rule.GameObject, empty]);
        Assert.False(tool.SuppressTransformGizmo);
        Selection.Clear();
    }

    [Fact]
    public void ReverseOrder_KeepsTheGround_AndUndoes()
    {
        RaiseSlope();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Points[0].WidthScale = 2f;
        EndStep();
        Float3[] before = PointsOf(road);
        float ground = GroundAt(12, 34);
        TerrainStampCommands.ReverseOrder(road);
        EndStep();
        Assert.Equal(before.Reverse(), PointsOf(road));
        Assert.Equal((1f, 2f), (road.Points[0].WidthScale, road.Points[2].WidthScale));
        Assert.Equal(ground, GroundAt(12, 34), 0.01f);
        Undo.PerformUndo();
        Assert.Equal(before, PointsOf(road));
    }

    [Fact]
    public void InsertPoint_SplitsTheNearestStretch_OrCarriesOnFromTheNearerEnd()
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Points[1].WidthScale = 3f;
        EndStep();
        // The points stand at x 8, 32 and 56
        Assert.Equal(1, TerrainStampCommands.InsertPoint(road, new Float3(20f, 0f, 36f)));
        EndStep();
        Assert.InRange(road.Points[1].WidthScale, 1.5f, 2.5f);
        Assert.Equal(new Float3(20f, 0f, 36f), TerrainStampCommands.PointOf(road, 1));
        Assert.Equal(3, TerrainStampCommands.InsertPoint(road, new Float3(44f, 0f, 30f)));
        Assert.Equal(0, TerrainStampCommands.InsertPoint(road, new Float3(1f, 0f, 24f)));
        Assert.Equal(6, TerrainStampCommands.InsertPoint(road, new Float3(63f, 0f, 24f)));
        Assert.Equal(new[] { 1f, 8f, 20f, 32f, 44f, 56f, 63f }, PointsOf(road).Select(p => MathF.Round(p.X, 3)));
        EndStep();
        Undo.PerformUndo();
        Undo.PerformUndo();
        Assert.Equal(new[] { 8f, 32f, 56f }, PointsOf(road).Select(p => MathF.Round(p.X, 3)));

        // A loop has no ends, only a stretch back to its start
        road.Loop = true;
        Assert.Equal(3, TerrainStampCommands.InsertPoint(road, new Float3(32f, 0f, 10f)));
        Assert.Equal(4, TerrainStampCommands.AddPoint(road));
        Assert.InRange(TerrainStampCommands.PointOf(road, 4).X, 8f, 32f);
    }

    [Fact]
    public void AddAndRemovePoint_StartFromNothing_AndNeverLeaveFewerThanTwo()
    {
        RaiseSlope();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Points.Clear();
        for (int i = 0; i < 3; i++)
            Assert.Equal(i, TerrainStampCommands.AddPoint(road));
        AssertOnSlope(road);
        Assert.Equal(new[] { 32f, 40f, 48f }, PointsOf(road).Select(p => MathF.Round(p.X, 3)));
        EndStep();

        Assert.True(TerrainStampCommands.RemovePoint(road, 1));
        EndStep();
        Assert.False(TerrainStampCommands.RemovePoint(road, 1));
        Assert.Equal(new[] { 32f, 48f }, PointsOf(road).Select(p => MathF.Round(p.X, 3)));
        Undo.PerformUndo();
        Assert.Equal(3, road.Points.Count);
    }

    [Fact]
    public void Duplicate_OfAPath_HasPointsOfItsOwn_AndDeleteUndoes()
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        EndStep();
        TerrainSplineStamp? copy = TerrainStampCommands.Duplicate(road);
        EndStep();
        Assert.NotNull(copy);
        Assert.Equal(["Road", "Road (1)"], Order());
        Assert.Equal(PointsOf(road).Select(point => point + new Float3(road.GetReach(), 0f, 0f)), PointsOf(copy));
        TerrainStampCommands.MovePoint(copy, 1, new Float3(32f, 5f, 50f));
        EndStep();
        Assert.NotEqual(PointsOf(road), PointsOf(copy));

        Float3[] moved = PointsOf(copy);
        Guid id = copy.Identifier;
        TerrainStampCommands.Delete(copy);
        EndStep();
        Assert.Equal(["Road"], Order());
        Undo.PerformUndo();
        TerrainSplineStamp? restored = Scene.Main.FindObject<TerrainSplineStamp>(id);
        Assert.NotNull(restored);
        Assert.Equal(moved, PointsOf(restored));
    }

    // At half strength, so baking or restoring anything twice would show
    [Fact]
    public void Bake_OfAPath_UndoesAndRedoes()
    {
        _data.SetDetailDensities([Enumerable.Repeat(1f, 65 * 65).ToArray()]);
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        foreach (TerrainSplinePoint point in road.Points)
            point.LocalPosition.Y = 20f;
        road.Strength = road.PaintStrength = 0.5f;
        EndStep();
        AssertGround(baked: false);
        Assert.True(TerrainStampCommands.Bake(_terrain, road));
        EndStep();
        AssertGround(baked: true);
        Undo.PerformUndo();
        AssertGround(baked: false);
        Undo.PerformRedo();
        AssertGround(baked: true);

        void AssertGround(bool baked)
        {
            Assert.Equal(baked ? null : true, IsOn(road));
            Assert.Equal(baked ? 10f : 0f, _data.GetHeight(32, 37), 1);
            Assert.Equal(baked ? 0.5f : 0f, _data.GetSplat(32, 37, 1), 2);
            Assert.Equal(baked ? 0f : 1f, _data.GetDetailDensity(0, 32, 37), 2);
            Assert.Equal(10f, GroundAt(32, 37), 1);
            Assert.Equal(0.5f, _terrain.GetSplat(32, 37, 1), 2);
            Assert.Equal(0f, _terrain.GetDetailDensity(0, 32, 37), 2);
        }
    }

    [Fact]
    public void Covers_TellsWhichBrushesAStampLiesOver()
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        Assert.Equal((true, true, false, true, false), TabsOf(road));
        (road.AffectHeight, road.PaintLayer, road.ClearDetails) = (false, false, false);
        Assert.Equal((false, false, false, false, false), TabsOf(road));
        Assert.Equal([(true, false, false, false, false), (false, true, false, false, false), (false, true, false, false, false), (false, false, true, false, false), (false, false, false, true, false), (true, false, false, false, false)],
            AddOneOfEach().Select(TabsOf));

        static (bool, bool, bool, bool, bool) TabsOf(TerrainStampBase stamp) => (TerrainStampGUI.Covers(stamp, TerrainTab.Height), TerrainStampGUI.Covers(stamp, TerrainTab.Paint),
            TerrainStampGUI.Covers(stamp, TerrainTab.Holes), TerrainStampGUI.Covers(stamp, TerrainTab.Details), TerrainStampGUI.Covers(stamp, TerrainTab.Trees));
    }

    private sealed class ViewportInput : NullInputHandler, IInputHandler
    {
        public bool Held, Down, Up;
        public readonly HashSet<KeyCode> Keys = [];

        bool IInputHandler.GetMouseButton(int button) => button == 0 && Held;
        bool IInputHandler.GetMouseButtonDown(int button) => button == 0 && Down;
        bool IInputHandler.GetMouseButtonUp(int button) => button == 0 && Up;
        bool IInputHandler.GetKey(KeyCode key) => Keys.Contains(key);
        bool IInputHandler.GetKeyDown(KeyCode key) => Keys.Contains(key);
    }

    // A scene view looking at the terrain at a slant, ticked frame by frame as the editor does
    private sealed class Viewport : IDisposable
    {
        private readonly HandleContext _handles = new();
        private readonly SceneToolContext _tools;
        private readonly Camera _camera;
        private readonly EditorCamera _view = new();
        private readonly ViewportInput _input = new();
        private Float2 _mouse;

        public Viewport(GameObject selected)
        {
            EditorRegistries.Reinitialize();
            Input.PushHandler(_input);
            GameObject eye = new("Eye");
            eye.Transform.Position = new Float3(32f, 80f, -30f);
            eye.Transform.LocalEulerAngles = new Float3(50f, 0f, 0f);
            _camera = eye.AddComponent<Camera>();
            _camera.Aspect = 800f / 600f;
            _camera.ResetProjectionMatrix();
            _view.SetPose(eye.Transform.Position, 0f, 50f);
            _tools = new SceneToolContext(_handles);
            Focused = true;
            Selection.Select(selected);
            Frame();
            // Takes the arrows other viewports left waiting to be drawn, which every tool shares
            DrawnVertices();
        }

        public bool Focused { set => _handles.PanelFocused = value; }

        public ControlID Nearest => _handles.Nearest;

        /// <summary>The control that holds the drag under way, invalid for none.</summary>
        public ControlID Hot => _handles.Hot;

        /// <summary>What a click goes to where no tool takes it: the scene view's own picking of objects.</summary>
        public ControlID ObjectPicking => _handles.GetControlID("pick");

        public void Frame()
        {
            Undo.FlushFrame();
            Undo.BeginFrameInput(_input.Down, _input.Held, shortcut: false);
            ShortcutManager.BeginFrame();
            _handles.BeginFrame(_camera, new Rect(0, 0, 800, 600), _mouse, viewportHovered: true);
            _tools.Begin(Scene.Main, this);
            SceneToolManager.SyncAvailability(_tools);
            SceneToolManager.TickInput(_tools);
            _handles.AddDefaultControl(ObjectPicking);
            Undo.EndFrame(textFocused: false);
            _input.Down = _input.Up = false;
        }

        /// <summary>How much the tools' overlays drew this frame.</summary>
        public int DrawnVertices()
        {
            Canvas canvas = new(new NullRenderer(), new FontAtlasSettings());
            foreach (SceneTool tool in SceneToolManager.Live)
            {
                _tools.CurrentTool = tool;
                tool.OnDrawOverlay(_tools, canvas);
            }
            return canvas.Vertices.Length;
        }

        public void Begin(SceneDrawList draw) => draw.Begin(_handles);

        /// <summary>Drops an asset where the cursor is, true when a tool takes it.</summary>
        public bool Drop(AssetDragPayload payload) => SceneToolManager.Live.Any(tool =>
        {
            _tools.CurrentTool = tool;
            return tool.OnAssetDropped(_tools, payload);
        });

        /// <summary>The bytes a live tool's input pass allocates over ten frames, once its buffers have grown.</summary>
        public long BytesOf<T>() where T : SceneTool
        {
            T tool = SceneToolManager.Live.OfType<T>().Single();
            long bytes = 0;
            for (int frame = 0; frame < 20; frame++)
            {
                _handles.BeginFrame(_camera, new Rect(0, 0, 800, 600), _mouse, viewportHovered: true);
                _tools.CurrentTool = tool;
                long before = GC.GetAllocatedBytesForCurrentThread();
                tool.OnSceneInput(_tools);
                if (frame >= 10) bytes += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            return bytes;
        }

        /// <summary>The place some pixels along a direction from another, such as on one of its move arrows.</summary>
        public Float3 Along(Float3 from, Float3 direction, float pixels)
        {
            Float2 start = _handles.WorldToScreen(from) ?? throw new InvalidOperationException("Out of view.");
            float far = 0f;
            while (_handles.WorldToScreen(from + direction * far) is { } at && Float2.Length(at - start) < pixels)
                far += 0.05f;
            return from + direction * far;
        }

        // A control is found by the frame after the one the cursor reaches it in
        public void Hover(Float3 world)
        {
            _mouse = _handles.WorldToScreen(world) ?? throw new InvalidOperationException("Out of view.");
            Frame();
            Frame();
        }

        /// <summary>Moves the cursor to some share of the way on the screen from one place to another, past it above 1.</summary>
        public void HoverBetween(Float3 from, Float3 to, float share)
        {
            Float2 start = _handles.WorldToScreen(from) ?? throw new InvalidOperationException("Out of view.");
            Float2 end = _handles.WorldToScreen(to) ?? throw new InvalidOperationException("Out of view.");
            _mouse = start + (end - start) * share;
            Frame();
            Frame();
        }

        /// <summary>Goes out along a direction from some pixels away until the cursor is on something else than a control, and returns where.</summary>
        public Float3 HoverHandle(Float3 from, Float3 direction, float pixels, ControlID other)
        {
            Float3 grab;
            do Hover(grab = Along(from, direction, pixels += 2f));
            while (Nearest == other && pixels < 160f);
            Assert.NotEqual(other, Nearest);
            return grab;
        }

        public void Press()
        {
            _input.Held = _input.Down = true;
            Frame();
        }

        public void Release()
        {
            (_input.Held, _input.Up) = (false, true);
            Frame();
            Frame();
        }

        /// <summary>Gives the press just made to the scene view's own picking, which goes last. True where no tool took it.</summary>
        public bool TakePress() => _handles.TryBeginDrag(ObjectPicking);

        /// <summary>The object under the cursor by the scene view's own picking, before the tools have their say.</summary>
        public GameObject? PickBeneathTools()
        {
            Float2 screen = new(800f, 600f);
            Assert.Equal(0f, Float3.Length(_view.ScreenPointToRay(_mouse, screen).Direction - _handles.MouseRay.Direction), 1e-3f);
            return SceneViewPanel.PickObjectAt(Scene.Main, _view, _mouse, screen, selecting: true);
        }

        /// <summary>The object a click selects where the cursor is, if no tool takes the press.</summary>
        public GameObject? Pick() => SceneToolManager.PickObject(_tools, PickBeneathTools());

        /// <summary>What <see cref="SceneViewPanel.ResolvePick"/> gives for a click where the cursor is.</summary>
        public GameObject? ResolvePick(bool toggling) => SceneViewPanel.ResolvePick(_tools, PickBeneathTools(), toggling);

        /// <summary>Clicks a place, which selects an object there where no tool takes the press.</summary>
        public void Click(Float3 world)
        {
            Hover(world);
            Press();
            bool picks = TakePress();
            Release();
            if (!picks) return;
            GameObject? picked = Pick();
            if (picked.IsValid()) Selection.Select(picked);
            else Selection.Clear();
            Frame();
        }

        public void Hold(KeyCode key) => _input.Keys.Add(key);

        public void LetGo(KeyCode key) => _input.Keys.Remove(key);

        public void Tap(KeyCode key)
        {
            Hold(key);
            Frame();
            LetGo(key);
            Frame();
        }

        public void Dispose()
        {
            Input.PopHandler();
            Selection.Clear();
            Frame();
        }
    }

    private static T WithSnapping<T>(bool on, Func<T> run)
    {
        TerrainSplineToolSettings tool = SceneToolManager.Settings<TerrainSplineToolSettings>();
        bool before = tool.SnapToGround;
        tool.SnapToGround = on;
        try { return run(); }
        finally { SceneToolManager.Settings<TerrainSplineToolSettings>().SnapToGround = before; }
    }

    [Theory]
    [InlineData("Road", true)]
    [InlineData("Road", false)]
    [InlineData("River", true)]
    public void SceneTool_DragsAPoint_AsOneStep(string preset, bool snap) => WithSnapping(snap, () =>
    {
        RaiseSlope();
        TerrainSplineStamp path = AddPath(TerrainStampPreset.Paths.Single(p => p.Name == preset));
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(path.GameObject);
        Float3[] before = PointsOf(path);
        int steps = Undo.UndoSteps.Count;

        // A click picks the point without moving it
        view.Hover(before[1]);
        Assert.Equal(-1, TerrainSplineSceneEditor.PickedPoint(path));
        view.Press();
        view.Release();
        Assert.Equal(1, TerrainSplineSceneEditor.PickedPoint(path));
        Assert.Equal((steps, true), (Undo.UndoSteps.Count, before.SequenceEqual(PointsOf(path))));

        view.Press();
        Float3 target = default;
        for (int i = 1; i <= 10; i++)
        {
            target = new Float3(32f + i, snap ? SlopeAt(32f + i) : before[1].Y, 37f + i * 0.5f);
            view.Hover(target);
            _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
            Assert.Equal(0f, Float3.Length(TerrainStampCommands.PointOf(path, 1) - target), 0.05f);
        }
        view.Release();
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        Assert.Equal((before[0], before[2]), (TerrainStampCommands.PointOf(path, 0), TerrainStampCommands.PointOf(path, 2)));
        Undo.PerformUndo();
        Assert.Equal(before, PointsOf(path));
        Undo.PerformRedo();
        Assert.Equal(0f, Float3.Length(TerrainStampCommands.PointOf(path, 1) - target), 0.05f);
        return true;
    });

    /// <summary>The picked point's green arrow lifts it straight off the ground its dot follows, in place of the object's arrows.</summary>
    [Fact]
    public void SceneTool_RaisesThePickedPointByItsArrow_AsOneStep() => WithSnapping(true, () =>
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(road.GameObject);
        Float3[] before = PointsOf(road);
        Float3 arrow = view.Along(before[1], Float3.UnitY, 45f);
        ControlID ground = Hovered(arrow);
        Assert.False(SceneToolManager.AnySuppressesTransformGizmo());

        view.Hover(before[1]);
        view.Press();
        view.Release();
        Assert.True(SceneToolManager.AnySuppressesTransformGizmo());
        Assert.NotEqual(ground, Hovered(arrow));
        int steps = Undo.UndoSteps.Count;
        view.Press();
        for (int i = 1; i <= 5; i++)
            view.Hover(arrow + Float3.UnitY * i);
        view.Release();

        Float3 raised = TerrainStampCommands.PointOf(road, 1) - before[1];
        Assert.Equal((0f, 0f), (MathF.Round(raised.X, 3), MathF.Round(raised.Z, 3)));
        Assert.InRange(raised.Y, 4f, 6f);
        Assert.Equal((before[0], before[2]), (TerrainStampCommands.PointOf(road, 0), TerrainStampCommands.PointOf(road, 2)));
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        Undo.PerformUndo();
        Assert.Equal(before, PointsOf(road));

        // Letting go of the point brings the object's arrows back
        view.Tap(KeyCode.Escape);
        Assert.Equal(-1, TerrainSplineSceneEditor.PickedPoint(road));
        Assert.False(SceneToolManager.AnySuppressesTransformGizmo());
        return true;

        ControlID Hovered(Float3 at)
        {
            view.Hover(at);
            return view.Nearest;
        }
    });

    [Fact]
    public void SceneTool_ShiftClickAddsPoints_AndDeleteRemovesThePickedOne() => WithSnapping(true, () =>
    {
        RaiseSlope();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(road.GameObject);
        Float3 between = new(20f, SlopeAt(20f), 40f), past = new(61f, SlopeAt(61f), 20f);

        // Without Shift a click on the path's own ground keeps it selected
        view.Hover(between);
        ControlID keeping = view.Nearest;
        view.Press();
        view.Release();
        Assert.Equal(3, road.Points.Count);

        view.Hold(KeyCode.ShiftLeft);
        view.Hover(between);
        Assert.NotEqual(keeping, view.Nearest);
        view.Press();
        view.Release();
        Assert.Equal((4, 1), (road.Points.Count, TerrainSplineSceneEditor.PickedPoint(road)));
        Assert.Equal(0f, Float3.Length(TerrainStampCommands.PointOf(road, 1) - between), 0.05f);
        view.Hover(past);
        view.Press();
        view.Release();
        Assert.Equal((5, 4), (road.Points.Count, TerrainSplineSceneEditor.PickedPoint(road)));
        AssertOnSlope(road);
        view.LetGo(KeyCode.ShiftLeft);
        view.Hover(new Float3(5f, SlopeAt(5f), 60f));
        Assert.Equal(view.ObjectPicking, view.Nearest);

        // The key belongs to whichever panel has the focus
        view.Focused = false;
        view.Hold(KeyCode.Delete);
        view.Frame();
        Assert.Equal((5, false), (road.Points.Count, ShortcutManager.IsClaimed("Edit/Delete")));
        view.LetGo(KeyCode.Delete);
        view.Focused = true;

        int steps = Undo.UndoSteps.Count;
        view.Tap(KeyCode.Delete);
        Assert.Equal((4, 3, steps + 1), (road.Points.Count, TerrainSplineSceneEditor.PickedPoint(road), Undo.UndoSteps.Count));
        view.Tap(KeyCode.Backspace);
        view.Tap(KeyCode.Delete);
        Assert.Equal((2, 1), (road.Points.Count, TerrainSplineSceneEditor.PickedPoint(road)));

        // With none to spare the key is still taken, or it would go on to delete the road
        view.Hold(KeyCode.Delete);
        view.Frame();
        Assert.True(ShortcutManager.IsClaimed("Edit/Delete"));
        view.LetGo(KeyCode.Delete);
        Assert.Equal(2, road.Points.Count);
        Undo.PerformUndo();
        Assert.Equal(3, road.Points.Count);

        // With no point picked it is the object's again
        Selection.Select(_terrain.GameObject);
        view.Frame();
        Selection.Select(road.GameObject);
        view.Hold(KeyCode.Delete);
        view.Frame();
        Assert.False(ShortcutManager.IsClaimed("Edit/Delete"));
        view.LetGo(KeyCode.Delete);
        return true;
    });

    #endregion

    #region Stamp Picking

    [Fact]
    public void SceneView_PicksTheTerrain_WhereItsGroundIsClicked()
    {
        Float2 screen = new(800f, 600f);
        EditorCamera camera = new();
        camera.SetPose(new Float3(32f, 80f, -30f), 0f, 50f);
        Assert.Same(_terrain.GameObject, Picked());

        GameObject prop = new("Prop");
        prop.AddComponent<MeshRenderer>().Mesh = Mesh.CreateCube(new Float3(1f));
        prop.Transform.Position = camera.Position + camera.Forward * 20f;
        Scene.Main.Add(prop);
        Assert.Same(prop, Picked());
        prop.Enabled = false;

        camera.SetPose(new Float3(32f, 80f, -30f), 180f, 50f);
        Assert.Null(Picked());

        GameObject? Picked() => SceneViewPanel.PickObjectAt(Scene.Main, camera, screen * 0.5f, screen, selecting: true);
    }

    /// <summary>With a stamp selected a click selects another one, further clicks go through those that overlap, and bare ground selects the terrain.</summary>
    [Fact]
    public void StampTool_SelectsTheStampClicked_AndTheTerrainOnBareGround()
    {
        _data.SetHeights([.. Enumerable.Repeat(0.1f, 65 * 65)]);
        TerrainHeightStamp under = AddPlateau("Under", new Float3(20f, 10f, 20f), 2f), over = AddPlateau("Over", new Float3(24f, 10f, 20f), 2f);
        TerrainHeightStamp aside = AddPlateau("Aside", new Float3(50f, 10f, 20f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(aside.GameObject);
        Float3 both = new(22.3f, 14f, 14.4f), alone = new(14.3f, 12f, 14.4f), bare = new(40.3f, 10f, 50.4f);
        Assert.Same(over.GameObject, Clicked(both));
        Assert.Same(under.GameObject, Clicked(both));
        Assert.Same(over.GameObject, Clicked(both));
        Assert.Same(under.GameObject, Clicked(alone));
        Assert.Same(under.GameObject, Clicked(alone));
        Assert.Same(_terrain.GameObject, view.PickBeneathTools());

        // The scene view adds what is clicked to the selection with these
        Float3 other = new(50.3f, 12f, 14.4f);
        foreach (KeyCode key in (KeyCode[])[KeyCode.ControlLeft, KeyCode.ShiftLeft])
        {
            view.Hold(key);
            view.Hover(other);
            Assert.Equal(view.ObjectPicking, view.Nearest);
            Assert.Same(aside.GameObject, view.Pick());
            view.LetGo(key);
        }
        Assert.Same(aside.GameObject, Clicked(other));
        Assert.Same(_terrain.GameObject, Clicked(bare));

        object Clicked(Float3 world)
        {
            view.Click(world);
            return Assert.Single(Selection.Selected);
        }
    }

    /// <summary>A press on another stamp's ground is left to the scene view, whose box select starts with a drag from it.</summary>
    [Fact]
    public void StampTool_LeavesAPressOnStampedGround_ToTheBoxSelect()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(20f, 0f, 20f), 2f), aside = AddPlateau("Aside", new Float3(50f, 0f, 20f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(hill.GameObject);
        view.Hover(new Float3(50.3f, 2f, 14.4f));
        Assert.Same(aside.GameObject, view.Pick());
        view.Press();
        Assert.False(view.Hot.IsValid);
        Assert.True(view.TakePress());
        view.Hover(new Float3(20.3f, 2f, 14.4f));
        Assert.Equal(view.ObjectPicking, view.Hot);
    }

    /// <summary>Ctrl and Shift take the stamp on top even where it is selected, so clicking it again lets go of it.</summary>
    [Fact]
    public void StampTool_WithCtrlOrShift_TakesTheStampOnTop_ThoughSelected()
    {
        TerrainHeightStamp under = AddPlateau("Under", new Float3(20f, 0f, 20f), 2f), over = AddPlateau("Over", new Float3(24f, 0f, 20f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(over.GameObject);
        Float3 both = new(22.3f, 4f, 14.4f);
        view.Hover(both);
        Assert.Same(under.GameObject, view.Pick());
        foreach (KeyCode key in (KeyCode[])[KeyCode.ControlLeft, KeyCode.ShiftLeft])
        {
            view.Hold(key);
            view.Hover(both);
            Assert.Same(over.GameObject, view.Pick());
            view.LetGo(key);
        }

        List<TerrainStampBase> stamps = [under, over];
        Assert.Same(over, TerrainStampSceneEditor.FindStampAt(stamps, both, selected: null));
        Assert.Same(under, TerrainStampSceneEditor.FindStampAt(stamps, both, over.GameObject));
        Assert.Same(over, TerrainStampSceneEditor.FindStampAt(stamps, both, under.GameObject));

        over.GameObject.HideFlags |= HideFlags.Hide;
        Assert.Same(under, TerrainStampSceneEditor.FindStampAt(stamps, both, selected: null));
    }

    [Fact]
    public void ReachOf_Spline_EnclosesRuntimeSamplePoints()
    {
        TerrainSplineStamp path = AddPath(TerrainStampPreset.Road);
        path.Smoothness = TerrainSplineStamp.MaxSmoothness;
        path.Width = 0f;
        path.BankFalloff = 0f;
        path.PaintLayer = false;
        path.ClearDetails = false;
        path.Points.Clear();
        foreach (float x in (float[])[0f, 10000f, 9000f, 0f])
            path.Points.Add(new TerrainSplinePoint { LocalPosition = new Float3(x, 0f, x == 9000f ? 20f : 0f) });

        AABB reach = Assert.NotNull(TerrainStampPreview.ReachOf(path));
        Spline spline = path.GetWorldPath();
        int samples = spline.SegmentCount * path.Samples;
        for (int i = 0; i <= samples; i++)
        {
            Float3 at = spline.Evaluate(i / (float)samples);
            Assert.InRange(at.X, reach.Min.X - 1e-3f, reach.Max.X + 1e-3f);
            Assert.InRange(at.Z, reach.Min.Z - 1e-3f, reach.Max.Z + 1e-3f);
        }
    }

    /// <summary>A selected object that holds several stamps is passed as a whole, whichever of them the place is under.</summary>
    [Theory]
    [InlineData(false, 16f)]
    [InlineData(true, 1f)]
    [InlineData(true, 16f)]
    public void FindStampAt_PastAnObjectWithTwoStamps_GoesOnToTheOneBeneath(bool firstEnabled, float firstSize)
    {
        TerrainHeightStamp under = AddPlateau("Under", new Float3(20f, 0f, 20f), 2f), first = AddPlateau("Pair", new Float3(24f, 0f, 20f), 2f);
        TerrainHeightStamp second = first.GameObject.AddComponent<TerrainHeightStamp>();
        (first.Enabled, first.Size) = (firstEnabled, new Float2(firstSize, firstSize));
        (second.Size, second.FalloffShape) = (new Float2(16f, 16f), TerrainStampFalloff.None);
        Float3 both = new(22.3f, 0f, 14.4f);
        foreach (List<TerrainStampBase> stamps in (List<TerrainStampBase>[])[[under, first, second], [under, second, first]])
        {
            Assert.Same(second.GameObject, Assert.IsType<TerrainHeightStamp>(TerrainStampSceneEditor.FindStampAt(stamps, both, selected: null)).GameObject);
            Assert.Same(under, TerrainStampSceneEditor.FindStampAt(stamps, both, second.GameObject));
            Assert.Same(second.GameObject, Assert.IsType<TerrainHeightStamp>(TerrainStampSceneEditor.FindStampAt(stamps, both, under.GameObject)).GameObject);
        }
    }

    /// <summary>An object in front of a stamp's ground is what a click there selects, and the stamp is not outlined behind it.</summary>
    [Fact]
    public void StampTool_LeavesTheClickToAnObjectInFront()
    {
        using IDisposable font = UseFont();
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(20f, 0f, 20f), 2f), aside = AddPlateau("Aside", new Float3(50f, 0f, 20f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        Float3 onAside = new(50.3f, 2f, 14.4f), bare = new(35.3f, 0f, 50.4f);
        GameObject prop = new("Prop");
        prop.AddComponent<MeshRenderer>().Mesh = Mesh.CreateCube(new Float3(1f));
        prop.Transform.Position = onAside + (new Float3(32f, 80f, -30f) - onAside) * 0.2f;
        Scene.Main.Add(prop);
        using Viewport view = new(hill.GameObject);

        int without = Drawn(bare);
        Assert.Equal(without, Drawn(onAside));
        Assert.Same(prop, view.PickBeneathTools());
        Assert.Same(prop, view.Pick());

        // One that cannot be picked is seen through
        prop.HideFlags = HideFlags.NotPickable;
        Assert.True(Drawn(onAside) > without);
        Assert.Same(aside.GameObject, view.Pick());
        prop.HideFlags = HideFlags.None;
        prop.Enabled = false;
        Assert.True(Drawn(onAside) > without);
        Assert.Same(aside.GameObject, view.Pick());

        // A gizmo in front takes the click as well
        GameObject lamp = new("Lamp");
        Scene.Main.Add(lamp);
        ShowGizmo(lamp.AddComponent<MeshRenderer>());
        Assert.Equal(without, Drawn(onAside));
        Assert.Same(lamp, view.Pick());
        ShowGizmo(null);
        Assert.True(Drawn(onAside) > without);

        // As is the ground of a terrain that cannot be, which leaves its stamps out of reach
        _terrain.GameObject.HideFlags = HideFlags.NotPickable;
        Assert.Equal(without, Drawn(onAside));
        Assert.Null(view.Pick());

        int Drawn(Float3 at)
        {
            view.Hover(at);
            return view.DrawnVertices();
        }

        // Puts a component's gizmo where the prop is, or takes it away for none
        void ShowGizmo(Component? owner)
        {
            GizmoBuilder.RecordHitboxes = true;
            try
            {
                using (GizmoBuilder.Owner(owner))
                    Scene.Main.Gizmos.HitboxSphere(prop.Transform.Position, 1f);
            }
            finally { GizmoBuilder.RecordHitboxes = false; }
            Scene.Main.Gizmos.Clear();
        }
    }

    /// <summary>Locked and hidden stamps are passed over, whether a stamp is selected or the terrain is with its Stamps tab open.</summary>
    [Theory]
    [InlineData(HideFlags.NotPickable)]
    [InlineData(HideFlags.HiddenInSceneView)]
    public void StampPicking_PassesOverLockedAndHiddenStamps(HideFlags flag)
    {
        TerrainHeightStamp under = AddPlateau("Under", new Float3(20f, 0f, 20f), 2f), over = AddPlateau("Over", new Float3(24f, 0f, 20f), 2f);
        TerrainHeightStamp aside = AddPlateau("Aside", new Float3(50f, 0f, 20f), 2f);
        EndStep();
        Float3 both = new(22.3f, 4f, 14.4f);
        WithStamps(() =>
        {
            using Viewport view = new(aside.GameObject);
            view.Hover(both);
            Assert.Same(over.GameObject, view.Pick());
            over.GameObject.HideFlags = flag;
            Assert.Same(under.GameObject, view.Pick());
            under.GameObject.HideFlags = flag;
            Assert.Same(_terrain.GameObject, view.Pick());

            Selection.Select(_terrain.GameObject);
            view.Click(both);
            Assert.Equal(Guid.Empty, TerrainEditor.SelectedStamp);
            under.GameObject.HideFlags = HideFlags.None;
            view.Click(both);
            Assert.Equal(under.Identifier, TerrainEditor.SelectedStamp);
            view.Click(both);
            Assert.Equal(under.Identifier, TerrainEditor.SelectedStamp);
            over.GameObject.HideFlags = HideFlags.None;
            view.Click(both);
            Assert.Equal(over.Identifier, TerrainEditor.SelectedStamp);
            Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));
        });
    }

    /// <summary>On a prefab terrain, a stamp chosen by the tool is selected directly instead of bouncing back to the prefab root, while bare ground still resolves through <see cref="SceneViewPanel.SelectionTarget"/>.</summary>
    [Fact]
    public void StampPicking_OnAPrefabTerrain_SelectsSiblingStampDirectly()
    {
        Guid prefab = Guid.NewGuid();
        var outer = new GameObject("Outer") { PrefabAssetId = Guid.NewGuid() };
        Scene.Main.Add(outer);
        _terrain.GameObject.SetParent(outer);
        TerrainHeightStamp first = AddPlateau("First", new Float3(20f, 0f, 20f), 2f);
        TerrainHeightStamp second = AddPlateau("Second", new Float3(46f, 0f, 20f), 2f);
        _terrain.GameObject.PrefabAssetId = prefab;
        first.GameObject.PrefabAssetId = prefab;
        second.GameObject.PrefabAssetId = prefab;
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();

        using Viewport view = new(first.GameObject);
        view.Hover(new Float3(46f, 2f, 20f));
        Assert.Same(outer, SceneViewPanel.SelectionTarget(second.GameObject));
        Assert.Same(second.GameObject, view.ResolvePick(toggling: false));

        view.Hover(new Float3(40.3f, 0f, 50.4f));
        Assert.Same(outer, view.ResolvePick(toggling: false));
    }

    /// <summary>The path's points and Shift+click come before the stamps on the same ground.</summary>
    [Fact]
    public void StampTool_BesideThePathTool_LeavesItsPointsAndShiftClick() => WithSnapping(true, () =>
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        TerrainHeightStamp cover = AddPlateau("Cover", TerrainStampCommands.PointOf(road, 1), 2f), aside = AddPlateau("Aside", new Float3(24f, 0f, 10f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(road.GameObject);

        view.Click(TerrainStampCommands.PointOf(road, 1));
        Assert.Equal(1, TerrainSplineSceneEditor.PickedPoint(road));
        Assert.Same(road.GameObject, Assert.Single(Selection.Selected));

        Float3 onAside = new(24.3f, 2f, 10.4f);
        view.Hold(KeyCode.ShiftLeft);
        view.Click(onAside);
        Assert.Same(_terrain.GameObject, view.Pick());
        view.LetGo(KeyCode.ShiftLeft);
        Assert.Equal(4, road.Points.Count);
        Assert.Same(road.GameObject, Assert.Single(Selection.Selected));
        Undo.PerformUndo();
        Assert.Equal(3, road.Points.Count);

        view.Click(onAside);
        Assert.Same(aside.GameObject, Assert.Single(Selection.Selected));
        view.Click(cover.Transform.Position + new Float3(0.3f, 2f, 0.4f));
        Assert.Same(cover.GameObject, Assert.Single(Selection.Selected));
        return true;
    });

    /// <summary>A stamp on the terrain's own object has the stamp tool live beside the brush.</summary>
    [Fact]
    public void StampTool_LeavesTheBrushToATerrainWithAStampOfItsOwn() => WithTab(TerrainTab.Holes, () =>
    {
        _terrain.GameObject.AddComponent<TerrainHeightStamp>();
        AddPlateau("Hill", new Float3(32f, 0f, 32f), 2f);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        EndStep();
        using Viewport view = new(_terrain.GameObject);
        view.Hover(new Float3(32.3f, 2f, 32.4f));
        view.Press();
        view.Release();
        Assert.True(_terrain.IsCellHole(32, 32));
        Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));
    });

    #endregion

    #region Terrain Tool

    private static void WithTab(TerrainTab tab, Action run)
    {
        TerrainTab before = TerrainEditor.ActiveTab;
        TerrainEditor.ActiveTab = tab;
        try { run(); }
        finally { TerrainEditor.ActiveTab = before; }
    }

    // A second terrain beside the first, both in view
    private static TerrainComponent AddNeighbor()
    {
        TerrainData data = new() { Size = 64f, Height = 100f };
        data.ResizeHeightmap(65);
        GameObject go = new("Neighbor");
        TerrainComponent terrain = go.AddComponent<TerrainComponent>();
        terrain.Data = data;
        Scene.Main.Add(go);
        go.Transform.Position = new Float3(0f, 0f, 70f);
        return terrain;
    }

    /// <summary>Both are terrains, so the tool stays live from one to the other and hears of no change.</summary>
    [Fact]
    public void TerrainTool_FollowsTheSelection_FromOneTerrainToAnother() => WithTab(TerrainTab.Holes, () =>
    {
        TerrainComponent neighbor = AddNeighbor();
        EndStep();
        using Viewport view = new(_terrain.GameObject);
        int steps = Undo.UndoSteps.Count;

        view.Hover(new Float3(32f, 0f, 32f));
        Assert.True(_terrain.BrushVisible);
        view.Press();
        Assert.Equal((true, false), Cut());

        // The mouse is still held when the selection moves on
        Selection.Select(neighbor.GameObject);
        view.Hover(new Float3(32f, 0f, 90f));
        Assert.Equal((false, true), (_terrain.BrushVisible, neighbor.BrushVisible));
        Assert.Equal((true, false), Cut());
        view.Release();
        Assert.Equal(steps + 1, Undo.UndoSteps.Count);
        Undo.PerformUndo();
        Assert.Equal((false, false), Cut());

        view.Press();
        view.Release();
        Assert.Equal((false, true), Cut());

        (bool Here, bool There) Cut() => (_terrain.IsCellHole(32, 32), neighbor.IsCellHole(32, 20));
    });

    private void WithStamps(Action run) => WithTab(TerrainTab.Stamps, () =>
    {
        Guid picked = TerrainEditor.SelectedStamp;
        TerrainEditor.SelectedStamp = Guid.Empty;
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        try { run(); }
        finally { TerrainEditor.SelectedStamp = picked; }
    });

    /// <summary>A click on a stamp's ground picks it in the stack, further clicks go through those that overlap, and bare ground lets go of it. The terrain stays selected.</summary>
    [Fact]
    public void TerrainTool_PicksTheStampClicked_AndKeepsTheTerrainSelected()
    {
        _data.SetHeights([.. Enumerable.Repeat(0.1f, 65 * 65)]);
        TerrainHeightStamp under = AddPlateau("Under", new Float3(20f, 10f, 20f), 2f), over = AddPlateau("Over", new Float3(24f, 10f, 20f), 2f);
        TerrainHeightStamp off = AddPlateau("Off", new Float3(50f, 10f, 20f), 2f);
        off.Enabled = false;
        TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, new Float3(32f, 0f, 32f));
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Transform.Position += new Float3(0f, 10f, 16f);
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            Assert.False(SceneToolManager.AnySuppressesTransformGizmo());
            Assert.Equal(over.Identifier, Clicked(22.3f, 14f, 14.4f));
            Assert.True(SceneToolManager.AnySuppressesTransformGizmo());
            Assert.Equal(under.Identifier, Clicked(22.3f, 14f, 14.4f));
            Assert.Equal(over.Identifier, Clicked(22.3f, 14f, 14.4f));
            Assert.Equal(under.Identifier, Clicked(14.3f, 12f, 14.4f));
            Assert.Equal(road.Identifier, Clicked(32.3f, 10f, 52.4f));
            Assert.Equal(Guid.Empty, Clicked(50.3f, 10f, 14.4f));
            Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));
            Assert.False(SceneToolManager.AnySuppressesTransformGizmo());

            // A drag across the ground is not a click
            view.Hover(new Float3(14.3f, 12f, 14.4f));
            view.Press();
            view.Hover(new Float3(40.3f, 10f, 14.4f));
            view.Release();
            Assert.Equal(Guid.Empty, TerrainEditor.SelectedStamp);

            Guid Clicked(float x, float y, float z)
            {
                view.Hover(new Float3(x, y, z));
                view.Press();
                view.Release();
                return TerrainEditor.SelectedStamp;
            }
        });
    }

    [Fact]
    public void TerrainTool_DragsThePickedStampByItsArrow_AsOneStep()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(24f, 0f, 24f), 2f);
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            TerrainEditor.SelectedStamp = hill.Identifier;
            view.Frame();
            int steps = Undo.UndoSteps.Count;
            Float3 arrow = view.Along(hill.Transform.Position, Float3.UnitX, 45f);
            view.Hover(arrow);
            view.Press();
            for (int i = 1; i <= 6; i++)
                view.Hover(arrow + Float3.UnitX * i);
            view.Release();

            Float3 moved = hill.Transform.Position - new Float3(24f, 0f, 24f);
            Assert.InRange(moved.X, 5f, 7f);
            Assert.Equal((0f, 0f), (MathF.Round(moved.Y, 3), MathF.Round(moved.Z, 3)));
            Assert.Equal(Float3.Zero, _terrain.Transform.Position);
            Assert.Equal((hill.Identifier, steps + 1), (TerrainEditor.SelectedStamp, Undo.UndoSteps.Count));
            Undo.PerformUndo();
            Assert.Equal(new Float3(24f, 0f, 24f), hill.Transform.Position);
        });
    }

    private static void WithGizmo(TransformTool tool, PivotOrientation orientation, Action run)
    {
        (TransformTool, PivotOrientation) before = (SceneTools.Transform, SceneTools.Orientation);
        (SceneTools.Transform, SceneTools.Orientation) = (tool, orientation);
        try { run(); }
        finally { (SceneTools.Transform, SceneTools.Orientation) = before; }
    }

    /// <summary>The picked stamp is turned and scaled by the tools of the usual strip, around the axes the header asks for.</summary>
    [Theory]
    [InlineData(TransformTool.Translate, PivotOrientation.Local, "Move Stamp")]
    [InlineData(TransformTool.Translate, PivotOrientation.Global, "Move Stamp")]
    [InlineData(TransformTool.Rotate, PivotOrientation.Local, "Rotate Stamp")]
    [InlineData(TransformTool.Rotate, PivotOrientation.Global, "Rotate Stamp")]
    [InlineData(TransformTool.Scale, PivotOrientation.Global, "Scale Stamp")]
    [InlineData(TransformTool.Rect, PivotOrientation.Local, "Move Stamp")]
    [InlineData(TransformTool.Rect, PivotOrientation.Global, "Move Stamp")]
    public void TerrainTool_TransformsThePickedStamp_AsOneStep(TransformTool tool, PivotOrientation orientation, string name) => WithGizmo(tool, orientation, () =>
    {
        TerrainMeshStamp rock = AddMesh("Rock", new Float3(28f, 0f, 24f), new Float3(6f, 4f, 6f));
        rock.Transform.LocalEulerAngles = new Float3(0f, 30f, 20f);
        Transform at = rock.Transform;
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            view.Hover(new Float3(60f, 0f, 60f));
            ControlID ground = view.Nearest;
            TerrainEditor.SelectedStamp = rock.Identifier;
            view.Frame();
            (Float3 Position, Quaternion Rotation, Float3 Scale) before = (at.Position, at.Rotation, at.LocalScale);
            int steps = Undo.UndoSteps.Count;

            // Out along an axis until the cursor is on one of the gizmo's handles
            Float3 axis = orientation == PivotOrientation.Global && tool != TransformTool.Scale ? Float3.UnitX : at.Right;
            Float3 grab = view.HoverHandle(at.Position, axis, tool == TransformTool.Rotate ? 60f : 45f, ground);
            view.Press();
            for (int i = 1; i <= 5; i++)
                view.Hover(grab + (tool == TransformTool.Rotate ? Float3.UnitZ + Float3.UnitY : axis) * i);
            view.Release();

            Assert.Equal((steps + 1, name), (Undo.UndoSteps.Count, Undo.UndoSteps[^1].Name));
            Assert.Equal(rock.Identifier, TerrainEditor.SelectedStamp);
            Assert.Equal(Float3.Zero, _terrain.Transform.Position);
            if (tool is TransformTool.Translate or TransformTool.Rect)
            {
                Float3 moved = at.Position - before.Position;
                Assert.InRange(Float3.Length(moved), 3f, 7f);
                Assert.Equal(1f, Float3.Dot(moved, axis) / Float3.Length(moved), 0.001f);
            }
            else
            {
                Assert.Equal(0f, Float3.Length(at.Position - before.Position), 0.001f);
            }
            if (tool == TransformTool.Rotate)
            {
                Quaternion turn = at.Rotation * Quaternion.Inverse(before.Rotation);
                Float3 around = new(turn.X, turn.Y, turn.Z);
                Assert.True(Float3.Length(around) > 0.02f);
                around = Float3.Normalize(around);
                Float3[] axes = orientation == PivotOrientation.Global ? [Float3.UnitX, Float3.UnitY, Float3.UnitZ]
                    : [before.Rotation * Float3.UnitX, before.Rotation * Float3.UnitY, before.Rotation * Float3.UnitZ];
                Assert.Contains(axes, one => MathF.Abs(Float3.Dot(one, around)) > 0.999f);
            }
            else
            {
                Assert.Equal(1f, MathF.Abs(Quaternion.Dot(before.Rotation, at.Rotation)), 0.0001f);
            }
            Assert.Equal(tool == TransformTool.Scale, Float3.Length(at.LocalScale - before.Scale) > 0.05f);

            Undo.PerformUndo();
            Assert.Equal(before, (at.Position, at.Rotation, at.LocalScale));
        });
    });

    /// <summary>
    /// A scale arrow sizes the stamp by how far out it is held against where it was grabbed, whichever way it went there. In
    /// one frame or many, it never turns the stamp inside out, and back where it was grabbed the stamp is as it was.
    /// </summary>
    [Theory]
    [InlineData(10)]
    [InlineData(1)]
    public void TerrainTool_ScalesThePickedStamp_ByWhereItsArrowIsHeld(int steps) => WithGizmo(TransformTool.Scale, PivotOrientation.Local, () =>
    {
        TerrainMeshStamp rock = AddMesh("Rock", new Float3(28f, 0f, 24f), new Float3(6f, 4f, 6f));
        rock.Transform.LocalEulerAngles = new Float3(0f, 30f, 20f);
        Transform at = rock.Transform;
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            view.Hover(new Float3(60f, 0f, 60f));
            ControlID ground = view.Nearest;
            TerrainEditor.SelectedStamp = rock.Identifier;
            view.Frame();
            Float3 grab = view.HoverHandle(at.Position, at.Right, 45f, ground);
            int before = Undo.UndoSteps.Count;
            view.Press();
            float held = 1f;
            foreach (float share in new[] { 2f, 1f, 0.05f, 2.5f, 1f, 0.002f, 1f })
            {
                for (int i = 1; i <= steps; i++)
                {
                    float now = held + (share - held) * i / steps;
                    view.HoverBetween(at.Position, grab, now);
                    Assert.Equal(now, at.LocalScale.X, 0.001f);
                    Assert.True(at.LocalScale.X > 0f);
                }
                Assert.Equal((1f, 1f), (MathF.Round(at.LocalScale.Y, 4), MathF.Round(at.LocalScale.Z, 4)));
                held = share;
            }
            view.HoverBetween(at.Position, grab, 1.5f);
            view.Release();
            Assert.Equal(before + 1, Undo.UndoSteps.Count);
            Undo.PerformUndo();
            Assert.Equal(Float3.One, at.LocalScale);
        });
    });

    /// <summary>
    /// The Universal tool has handles for all three, one at a time and each its own undo step. Moving, its grid and turning
    /// go by the axes the header asks for, while scaling is always along the stamp's own.
    /// </summary>
    [Theory]
    [InlineData(PivotOrientation.Local)]
    [InlineData(PivotOrientation.Global)]
    public void TerrainTool_MovesTurnsAndScalesThePickedStamp_WithTheUniversalTool(PivotOrientation orientation) => WithGizmo(TransformTool.Universal, orientation, () =>
    {
        bool snaps = SceneTools.GridSnap;
        using Scope grid = new(() => SceneTools.GridSnap = snaps);
        SceneTools.GridSnap = true;
        TerrainMeshStamp rock = AddMesh("Rock", new Float3(28.3f, 0f, 24f), new Float3(6f, 4f, 6f));
        rock.Transform.LocalEulerAngles = new Float3(0f, 30f, 20f);
        Transform at = rock.Transform;
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            view.Hover(new Float3(60f, 0f, 60f));
            ControlID ground = view.Nearest;
            TerrainEditor.SelectedStamp = rock.Identifier;
            view.Frame();
            (Float3 Position, Quaternion Rotation, Float3 Scale) before = (at.Position, at.Rotation, at.LocalScale);
            Quaternion axes = orientation == PivotOrientation.Global ? Quaternion.Identity : before.Rotation;
            HashSet<string> done = [];
            foreach (Float3 side in new[] { axes * Float3.UnitX, at.Right })
                for (float pixels = 20f; pixels < 150f; pixels += 5f)
                {
                    Float3 grab = view.Along(at.Position, side, pixels);
                    view.Hover(grab);
                    if (view.Nearest == ground)
                        continue;
                    int steps = Undo.UndoSteps.Count;
                    view.Press();
                    for (int i = 1; i <= 3; i++)
                        view.Hover(grab + (side + Float3.UnitZ) * i);
                    view.Release();
                    string[] changes = [.. Changes()];
                    if (changes.Length == 0)
                        continue;
                    done.Add(Assert.Single(changes));
                    AssertAlongAxes();
                    Assert.Equal((steps + 1, "Transform Stamp"), (Undo.UndoSteps.Count, Undo.UndoSteps[^1].Name));
                    Undo.PerformUndo();
                    Assert.Empty(Changes());
                }
            Assert.Equal(["moved", "scaled", "turned"], done.Order());
            Assert.Equal((Float3.Zero, Float3.One), (_terrain.Transform.Position, _terrain.Transform.LocalScale));

            IEnumerable<string> Changes()
            {
                if (Float3.Length(at.Position - before.Position) > 0.001f) yield return "moved";
                if (MathF.Abs(Quaternion.Dot(at.Rotation, before.Rotation)) < 0.99999f) yield return "turned";
                if (Float3.Length(at.LocalScale - before.Scale) > 0.001f) yield return "scaled";
            }

            void AssertAlongAxes()
            {
                Float3 moved = at.Position - before.Position, scaled = at.LocalScale - before.Scale;
                Quaternion turn = at.Rotation * Quaternion.Inverse(before.Rotation);
                AssertAlongOne(moved);
                AssertAlongOne(new Float3(turn.X, turn.Y, turn.Z));
                if (Float3.Length(moved) > 0.001f && orientation == PivotOrientation.Global)
                    Assert.Equal(MathF.Round(at.Position.X), at.Position.X, 0.001f);
                Assert.Equal((0f, 0f), (MathF.Round(scaled.Y, 3), MathF.Round(scaled.Z, 3)));
            }

            void AssertAlongOne(Float3 direction)
            {
                if (Float3.Length(direction) > 0.001f)
                    Assert.Contains([Float3.UnitX, Float3.UnitY, Float3.UnitZ], one => MathF.Abs(Float3.Dot(axes * one, Float3.Normalize(direction))) > 0.999f);
            }
        });
    });

    /// <summary>The ground neither turns nor scales with its object, so a stamp on that object has only the arrows that move it.</summary>
    [Theory]
    [InlineData(TransformTool.Rotate)]
    [InlineData(TransformTool.Scale)]
    [InlineData(TransformTool.Universal)]
    public void TerrainTool_OnlyMovesAStampOnTheTerrainsOwnObject(TransformTool tool) => WithGizmo(tool, PivotOrientation.Global, () =>
    {
        TerrainMeshStamp stamp = _terrain.GameObject.AddComponent<TerrainMeshStamp>();
        stamp.Mesh = Mesh.CreateCube(new Float3(6f, 4f, 6f));
        Transform at = _terrain.Transform;
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            view.Hover(new Float3(60f, 0f, 60f));
            ControlID ground = view.Nearest;
            TerrainEditor.SelectedStamp = stamp.Identifier;
            view.Frame();
            Float3 grab = view.HoverHandle(at.Position, Float3.UnitX, 45f, ground);
            view.Press();
            for (int i = 1; i <= 5; i++)
                view.Hover(grab + Float3.UnitX * i);
            view.Release();
            Assert.InRange(at.Position.X, 4f, 6f);
            Assert.Equal((Quaternion.Identity, Float3.One, "Move Stamp"), (at.Rotation, at.LocalScale, Undo.UndoSteps[^1].Name));
        });
    });

    /// <summary>The brush tabs hide the usual tools, so their Move button leaves the terrain with arrows that move it.</summary>
    [Fact]
    public void TerrainTool_MovesTheTerrain_AfterAnotherToolWasChosen() => WithGizmo(TransformTool.Rotate, PivotOrientation.Global, () => WithTab(TerrainTab.Height, () =>
    {
        using Viewport view = new(_terrain.GameObject);
        SceneToolManager.Live.OfType<TerrainSceneEditor>().Single().ChooseMove();
        Assert.Equal(TransformTool.Translate, SceneTools.Transform);
        view.Hover(new Float3(32f, 0f, 32f));
        Assert.False(_terrain.BrushVisible);
    }));

    /// <summary>A path picked in the stack has its points edited in the terrain's place, as they are with the path itself selected.</summary>
    [Fact]
    public void TerrainTool_EditsThePointsOfThePickedPath() => WithSnapping(true, () =>
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(50f, 0f, 54f), 2f);
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            TerrainEditor.SelectedStamp = road.Identifier;
            view.Frame();
            Float3[] before = PointsOf(road);
            int steps = Undo.UndoSteps.Count;

            Click(before[1]);
            Assert.Equal((1, road.Identifier, steps), (TerrainSplineSceneEditor.PickedPoint(road), TerrainEditor.SelectedStamp, Undo.UndoSteps.Count));
            view.Press();
            for (int i = 1; i <= 5; i++)
                view.Hover(before[1] + Float3.UnitZ * i);
            view.Release();
            Assert.Equal(0f, Float3.Length(TerrainStampCommands.PointOf(road, 1) - before[1] - Float3.UnitZ * 5f), 0.05f);
            Assert.Equal((before[0], before[2], steps + 1), (TerrainStampCommands.PointOf(road, 0), TerrainStampCommands.PointOf(road, 2), Undo.UndoSteps.Count));

            // Over another stamp too, which a click alone would pick
            view.Hold(KeyCode.ShiftLeft);
            Click(hill.Transform.Position + new Float3(1f, 2f, 1f));
            view.LetGo(KeyCode.ShiftLeft);
            Assert.Equal((4, road.Identifier), (road.Points.Count, TerrainEditor.SelectedStamp));
            Assert.True(TerrainSplineSceneEditor.PickedPoint(road) >= 0);

            // The keys are the point's before they are the stamp's, with none to spare too
            for (int i = 0; i < 4; i++)
                view.Tap(KeyCode.Delete);
            Assert.Equal((2, true), (road.Points.Count, road.IsValid()));
            view.Tap(KeyCode.Escape);
            Assert.Equal((-1, road.Identifier), (TerrainSplineSceneEditor.PickedPoint(road), TerrainEditor.SelectedStamp));

            // Without a picked point the whole path moves by its own arrow
            Float3 at = road.Transform.Position, arrow = view.Along(at, Float3.UnitX, 45f);
            view.Hover(arrow);
            view.Press();
            for (int i = 1; i <= 5; i++)
                view.Hover(arrow + Float3.UnitX * i);
            view.Release();
            Assert.InRange(road.Transform.Position.X - at.X, 4f, 6f);
            view.Tap(KeyCode.Delete);
            Assert.True(road.IsNotValid());

            void Click(Float3 world)
            {
                view.Hover(world);
                view.Press();
                view.Release();
            }
        });
        return true;
    });

    /// <summary>A point left picked would take Delete from whatever is edited next.</summary>
    [Fact]
    public void TerrainTool_LetsGoOfThePickedPoint_WithItsPath()
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road), river = AddPath(TerrainStampPreset.River);
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            PickPoint();
            view.Frame();
            Assert.Equal(1, TerrainSplineSceneEditor.PickedPoint(road));
            TerrainEditor.SelectedStamp = river.Identifier;
            AssertLetGo();
            TerrainEditor.ActiveTab = TerrainTab.Height;
            AssertLetGo();
            Selection.Select(river.GameObject);
            AssertLetGo();

            // Picked in the inspector along with its path, before the scene view hears of either
            TerrainEditor.SelectedStamp = river.Identifier;
            view.Frame();
            TerrainEditor.SelectedStamp = road.Identifier;
            TerrainSplineSceneEditor.Pick(road, 1);
            view.Frame();
            Assert.Equal(1, TerrainSplineSceneEditor.PickedPoint(road));

            void PickPoint()
            {
                Selection.Select(_terrain.GameObject);
                TerrainEditor.ActiveTab = TerrainTab.Stamps;
                TerrainEditor.SelectedStamp = road.Identifier;
                view.Frame();
                TerrainSplineSceneEditor.Pick(road, 1);
            }

            void AssertLetGo()
            {
                view.Frame();
                Assert.Equal(-1, TerrainSplineSceneEditor.PickedPoint(road));
                PickPoint();
            }
        });
    }

    /// <summary>The Stamps tab has the usual transform tools, and edits a path of the terrain's own object without the path's tool.</summary>
    [Fact]
    public void StampsTab_KeepsTheTransformTools_AndEditsPathsAlone()
    {
        _terrain.GameObject.AddComponent<TerrainSplineStamp>();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            Assert.False(SceneToolManager.AnyOverridesToolStrip());
            Assert.DoesNotContain(SceneToolManager.Live, tool => tool is TerrainSplineSceneEditor);
            TerrainEditor.ActiveTab = TerrainTab.Height;
            view.Frame();
            Assert.True(SceneToolManager.AnyOverridesToolStrip());
            Assert.Contains(SceneToolManager.Live, tool => tool is TerrainSplineSceneEditor);
        });
    }

    /// <summary>Points are numbered even where a path is too short to have a label.</summary>
    [Fact]
    public void TerrainTool_NumbersThePointsOfThePickedPath()
    {
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Points.RemoveRange(1, 2);
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            TerrainEditor.SelectedStamp = road.Identifier;
            view.Frame();
            int without = view.DrawnVertices();
            using IDisposable font = UseFont();
            view.Frame();
            Assert.True(view.DrawnVertices() > without);
        });
    }

    /// <summary>Props are placed on a terrain by dropping their meshes, so one only becomes a stamp with the Stamps tab open.</summary>
    [Fact]
    public void TerrainTool_MakesAStampOfADroppedMesh_ButNotOfAMaterial()
    {
        Mesh rock = Mesh.CreateCube(new Float3(6f, 4f, 6f));
        rock.Name = "Rock";
        Assets.CreateAsset(rock, "Rock.mesh");
        WithTab(TerrainTab.Height, () =>
        {
            Guid picked = TerrainEditor.SelectedStamp;
            try
            {
                using Viewport view = new(_terrain.GameObject);
                view.Hover(new Float3(20.3f, 0f, 24.4f));
                Assert.False(view.Drop(new AssetDragPayload(rock.AssetID, "Rock", "Rock.mat", typeof(Material))));
                Assert.False(view.Drop(new AssetDragPayload(rock.AssetID, "Rock", "Rock.mesh", typeof(Mesh))));
                Assert.Empty(Order());
                Assert.Equal(TerrainTab.Height, TerrainEditor.ActiveTab);
                TerrainEditor.ActiveTab = TerrainTab.Stamps;
                Assert.False(view.Drop(new AssetDragPayload(rock.AssetID, "Rock", "Rock.mat", typeof(Material))));
                Assert.True(view.Drop(new AssetDragPayload(rock.AssetID, "Rock", "Rock.mesh", typeof(Mesh))));
                Assert.Equal([rock.Name], Order());
                List<TerrainMeshStamp> stamps = [];
                _terrain.GetStamps(stamps);
                TerrainMeshStamp stamp = Assert.Single(stamps);
                Assert.Same(rock, stamp.Mesh);
                Assert.Equal(0f, Float3.Length(stamp.Transform.Position - new Float3(20.3f, 0f, 24.4f)), 0.05f);
                Assert.Equal((TerrainTab.Stamps, stamp.Identifier), (TerrainEditor.ActiveTab, TerrainEditor.SelectedStamp));
            }
            finally { TerrainEditor.SelectedStamp = picked; }
        });
    }

    /// <summary>With a stamp picked the Edit shortcuts are its own, and none of them reaches the terrain that is selected.</summary>
    [Fact]
    public void TerrainTool_SendsTheEditShortcutsToThePickedStamp()
    {
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(24f, 0f, 24f), 2f);
        AddPlateau("Other", new Float3(48f, 0f, 48f), 2f);
        EndStep();
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            Assert.False(Blocks(EditCommand.Delete));
            TerrainEditor.SelectedStamp = hill.Identifier;
            view.Frame();
            Assert.All([EditCommand.Delete, EditCommand.Cut, EditCommand.Copy, EditCommand.Duplicate, EditCommand.FrameSelected], command => Assert.True(Blocks(command)));
            Assert.False(Blocks(EditCommand.Paste));

            view.Hold(KeyCode.ControlLeft);
            view.Tap(KeyCode.D);
            view.LetGo(KeyCode.ControlLeft);
            Assert.Equal(["Hill", "Hill (1)", "Other"], Order());
            Assert.Equal("Hill (1)", ObjectOf(TerrainEditor.SelectedStamp).Name);

            // Typing in another panel is none of the scene view's business
            view.Focused = false;
            view.Tap(KeyCode.Delete);
            Assert.Equal(3, Order().Length);
            view.Focused = true;
            view.Hold(KeyCode.Delete);
            view.Frame();
            Assert.True(ShortcutManager.IsClaimed("Edit/Delete"));
            view.LetGo(KeyCode.Delete);
            view.Frame();
            Assert.Equal(["Hill", "Other"], Order());
            Assert.True(_terrain.IsValid());

            Undo.PerformUndo();
            Assert.Equal(["Hill", "Hill (1)", "Other"], Order());
            TerrainEditor.ActiveTab = TerrainTab.Height;
            Assert.False(Blocks(EditCommand.Delete));
        });

        static bool Blocks(EditCommand command) => SceneToolManager.Live.Any(tool => tool.BlocksEditCommand(command));
    }

    /// <summary>A rule over the whole terrain has nowhere to be moved to, so nothing offers to.</summary>
    [Fact]
    public void Tools_ShowNoArrowsForAWholeTerrainRule()
    {
        TerrainStampBase rule = TerrainStampCommands.Add(_terrain, TerrainStampPreset.SlopeCliff, new Float3(32f, 0f, 32f));
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(24f, 0f, 24f), 2f);
        using (Viewport view = new(rule.GameObject))
        {
            Assert.True(SceneToolManager.AnySuppressesTransformGizmo());
            Selection.Select(hill.GameObject);
            view.Frame();
            Assert.False(SceneToolManager.AnySuppressesTransformGizmo());
        }
        WithStamps(() =>
        {
            using Viewport view = new(_terrain.GameObject);
            view.Hover(view.Along(rule.Transform.Position, Float3.UnitX, 45f));
            ControlID ground = view.Nearest;
            TerrainEditor.SelectedStamp = rule.Identifier;
            view.Frame();
            view.Frame();
            Assert.Equal(ground, view.Nearest);
        });
    }

    /// <summary>Framing something huge reaches as far as it takes, and the far plane chosen by hand is back for the next thing framed.</summary>
    [Fact]
    public void Framing_LeavesTheFarPlaneSetByHand()
    {
        EditorCamera camera = new() { FarClip = 600f };
        camera.Frame(Float3.Zero, 2000f);
        Assert.Equal(600f, camera.FarClip);
        Assert.True(camera.Camera.FarClipPlane > 4000f);
        camera.ToggleProjection();
        camera.ToggleProjection();
        Assert.True(camera.Camera.FarClipPlane > 4000f);
        camera.Frame(Float3.Zero, 2f);
        Assert.Equal((600f, 600f), (camera.FarClip, camera.Camera.FarClipPlane));

        camera.Frame(Float3.Zero, 2000f);
        camera.FarClip = 700f;
        Assert.Equal((700f, 700f), (camera.FarClip, camera.Camera.FarClipPlane));
    }

    /// <summary>Framing shows the ground a stamp or a terrain covers, not the bare point its object stands at.</summary>
    [Fact]
    public void FrameSelected_FitsTerrains_AndTheGroundUnderStamps()
    {
        EditorRegistries.Reinitialize();
        TerrainHeightStamp hill = AddPlateau("Hill", new Float3(20f, 0f, 14f), 10f);
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        TerrainStampBase rule = TerrainStampCommands.Add(_terrain, TerrainStampPreset.AlpineSnow, Float3.Zero);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);

        AABB ground = BoundsOf(_terrain);
        Assert.Equal((new Float3(0f, 0f, 0f), 64f, 64f), (ground.Min, ground.Max.X, ground.Max.Z));
        Assert.Equal(10f, ground.Max.Y, 1);
        Assert.Equal(ground, BoundsOf(rule));

        AABB under = BoundsOf(hill);
        Assert.Equal((12f, 6f, 28f, 22f), (under.Min.X, under.Min.Z, under.Max.X, under.Max.Z));
        Assert.Equal(10f, under.Max.Y, 1);

        // As far out as the road's banks run, past where its points are
        AABB along = BoundsOf(road);
        float reach = road.Width * 0.5f + road.BankFalloff;
        Assert.True(along.Min.X <= 8f - reach && along.Max.X >= 56f + reach, $"{along}");
        road.Points.Clear();
        Assert.Null(SceneToolManager.BoundsOf(road.GameObject));

        // The far plane makes way for a terrain larger than it reaches
        _data.Size = 2048f;
        Selection.Select(_terrain.GameObject);
        EditorCamera camera = new();
        camera.FocusSelection();
        Selection.Clear();
        ground = BoundsOf(_terrain);
        Assert.Equal(0f, Float3.Length(camera.ViewFocusPoint - ground.Center), 0.5f);
        Assert.True(camera.Camera.FarClipPlane > Float3.Length(camera.ViewFocusPoint - camera.Position) + 1024f);

        static AABB BoundsOf(Component on) => Assert.NotNull(SceneToolManager.BoundsOf(on.GameObject));
    }

    /// <summary>However narrow, a peak is within the bounds, which stand with the terrain even before it next updates, without widening a small stamp beside it.</summary>
    [Fact]
    public void BoundsOf_ReachesTheTopOfANarrowPeak()
    {
        _data.Edit(Prowl.Graphite.Rendering.TerrainBrush.Raise, new Float2(34f, 34f), 1.5f, 50f, 0f);
        _terrain.Transform.Position = new Float3(100f, 20f, 0f);
        AABB bounds = Assert.NotNull(TerrainStampPreview.BoundsOf(_terrain));
        Assert.Equal(20f, bounds.Min.Y, 0.01f);
        Assert.Equal(70f, bounds.Max.Y, 0.01f);

        TerrainHeightStamp nearby = AddPlateau("Nearby", new Float3(112f, 20f, 12f), 0f);
        nearby.Size = new Float2(10f, 10f);
        AABB tight = Assert.NotNull(TerrainStampPreview.BoundsOf(_terrain, nearby));
        Assert.Equal(20f, tight.Min.Y, 0.01f);
        Assert.Equal(20f, tight.Max.Y, 0.01f);

        nearby.Transform.Position = new Float3(134f, 20f, 34f);
        AABB overPeak = Assert.NotNull(TerrainStampPreview.BoundsOf(_terrain, nearby));
        Assert.Equal(70f, overPeak.Max.Y, 0.01f);

        // Above the exact-sample limit, the whole terrain falls back to quarter-page bounds and still reaches the spike
        _data.ResizeHeightmap(257);
        _data.Edit(Prowl.Graphite.Rendering.TerrainBrush.Raise, new Float2(134f, 34f), 0.5f, 50f, 0f);
        AABB large = Assert.NotNull(TerrainStampPreview.BoundsOf(_terrain));
        Assert.Equal(20f, large.Min.Y, 0.01f);
        Assert.Equal(70f, large.Max.Y, 0.01f);
    }

    /// <summary>The stack's picked stamp shows on the ground while the terrain itself is selected.</summary>
    [Fact]
    public void TerrainTool_LabelsTheStampPickedInTheStack() => WithTab(TerrainTab.Stamps, () =>
    {
        using IDisposable font = UseFont();
        Guid picked = TerrainEditor.SelectedStamp;
        try
        {
            TerrainStampBase[] stamps = [.. AddOneOfEach(), AddPath(TerrainStampPreset.Road)];
            _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
            using Viewport view = new(_terrain.GameObject);
            TerrainEditor.SelectedStamp = Guid.Empty;
            view.Frame();
            Assert.Equal(0, view.DrawnVertices());
            foreach (TerrainStampBase stamp in stamps)
            {
                TerrainEditor.SelectedStamp = stamp.Identifier;
                view.Frame();
                Assert.True(view.DrawnVertices() > 0, stamp.GameObject.Name);
            }
            TerrainEditor.ActiveTab = TerrainTab.Height;
            view.Frame();
            Assert.Equal(0, view.DrawnVertices());
        }
        finally { TerrainEditor.SelectedStamp = picked; }
    });

    /// <summary>A selected path is drawn every frame, so drawing it leaves nothing to collect once its buffers are made.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Preview_OfAPath_AllocatesNothing(bool shapesGround)
    {
        using IDisposable font = UseFont();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        (road.AffectHeight, road.PaintLayer) = (shapesGround, true);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        SceneDrawList draw = new();
        TerrainStampPreview preview = new();
        using Viewport view = new(road.GameObject);
        long before = 0;
        for (int frame = 0; frame < 20; frame++)
        {
            // The last frames, once every list has grown to the size it keeps
            if (frame == 10)
                before = GC.GetAllocatedBytesForCurrentThread();
            view.Begin(draw);
            preview.Begin();
            preview.Draw(draw, _terrain, road, road.Transform.Position);
        }
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>What the path tool allocates in a frame is for the selection alone, however many points the path has.</summary>
    [Fact]
    public void PathTool_AllocatesNothingForItsPoints()
    {
        using IDisposable font = UseFont();
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        using Viewport view = new(road.GameObject);
        long few = view.BytesOf<TerrainSplineSceneEditor>();
        for (int i = 0; i < 40; i++)
            road.Points.Add(new TerrainSplinePoint { LocalPosition = new Float3(24f + i * 0.2f, 0f, i % 2) });
        Assert.Equal(few, view.BytesOf<TerrainSplineSceneEditor>());
        Assert.True(few <= 10 * 1024, $"{few} bytes over ten frames");
    }

    /// <summary>A label sits just above its stamp, and clear of the move handles of a selected one.</summary>
    [Fact]
    public void PlaceLabel_KeepsOffTheMoveHandles()
    {
        Float2 anchor = new(400f, 300f), size = new(160f, 24f);
        Assert.Equal(new Float2(320f, 264f), TerrainStampPreview.PlaceLabel(anchor, size, null));
        Assert.Equal(new Float2(320f, 264f), TerrainStampPreview.PlaceLabel(anchor, size, new Float2(400f, 500f)));
        Assert.Equal(new Float2(320f, 264f), TerrainStampPreview.PlaceLabel(anchor, size, new Float2(700f, 300f)));
        Assert.Equal(new Float2(320f, 186f), TerrainStampPreview.PlaceLabel(anchor, size, anchor));
    }

    /// <summary>The note on carving too deep goes by how much of the shape is lost, for every way of digging.</summary>
    [Fact]
    public void DepthCutOff_TellsHowMuchOfAStampIsLostUnderTheTerrain()
    {
        TerrainHeightStamp bowl = AddShape("Crater", new Float3(32f, 0f, 32f));
        Assert.Equal(15f, TerrainStampCommands.DepthCutOff(bowl), 1);
        TerrainStampCommands.Delete(bowl);

        TerrainSplineStamp river = AddPath(TerrainStampPreset.River), road = AddPath(TerrainStampPreset.Road);
        Assert.Equal(4f, TerrainStampCommands.DepthCutOff(river), 1);
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(road), 1);
        (river.HeightBlendMode, river.HeightOffset) = (TerrainStampBlendMode.Subtract, 6f);
        Assert.Equal(6f, TerrainStampCommands.DepthCutOff(river), 1);

        // Ground raised by a stamp that applies first gives it room
        TerrainHeightStamp raised = AddPlateau("Raised", new Float3(32f, 0f, 32f), 4f);
        raised.Size = new Float2(128f, 128f);
        Assert.Equal(6f, TerrainStampCommands.DepthCutOff(river), 1);
        raised.GameObject.SetSiblingIndex(0);
        Assert.Equal(2f, TerrainStampCommands.DepthCutOff(river), 1);
        raised.Height = 20f;
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(river), 1);

        river.GameObject.SetParent(null, worldPositionStays: true);
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(river));

        // Tilted, a mesh is deepest at its side rather than in its middle
        TerrainStampCommands.Delete(raised);
        TerrainMeshStamp sheet = AddMesh("Sheet", new Float3(32f, 0f, 32f), Float3.One);
        (sheet.Mesh, sheet.BlendMode) = (Mesh.CreatePlane(20f, 20f), TerrainStampBlendMode.Min);
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(sheet), 1);
        sheet.Transform.LocalEulerAngles = new Float3(0f, 0f, 45f);
        Assert.InRange(TerrainStampCommands.DepthCutOff(sheet), 6f, 7.2f);
    }

    /// <summary>Off to one side of a mesh, a pit is as deep and a peak as high as in its middle, as long as it is over the terrain.</summary>
    [Theory]
    [InlineData(TerrainStampBlendMode.Min, TerrainMeshSurface.Bottom, -20f)]
    [InlineData(TerrainStampBlendMode.Set, TerrainMeshSurface.Bottom, -20f)]
    [InlineData(TerrainStampBlendMode.Subtract, TerrainMeshSurface.Top, 20f)]
    public void DepthCutOff_OfAMesh_FindsWhereItDigsDeepest(TerrainStampBlendMode mode, TerrainMeshSurface surface, float level)
    {
        TerrainMeshStamp stamp = AddMesh("Pit", new Float3(32f, 0f, 32f), Float3.One);
        (stamp.BlendMode, stamp.Surface, stamp.SkirtWidth) = (mode, surface, 0f);
        stamp.Mesh = new Mesh
        {
            Vertices = [new(-20f, 0f, -20f), new(20f, 0f, -20f), new(20f, 0f, 20f), new(-20f, 0f, 20f), new(10f, level, -3f), new(16f, level, -3f), new(16f, level, 3f), new(10f, level, 3f)],
            Indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7],
        };
        Assert.Equal(20f, TerrainStampCommands.DepthCutOff(stamp), 0.01f);
        stamp.Transform.Position = new Float3(56f, 0f, 32f);
        Assert.Equal(0f, TerrainStampCommands.DepthCutOff(stamp), 0.01f);
    }

    /// <summary>The lines under a path's points lead to the ground it runs over: none for a river lying on it, whose bed is deeper, and one for each point of a raised road.</summary>
    [Fact]
    public void DropLines_LeadToTheGroundBeneathThePath()
    {
        RaiseSlope();
        TerrainSplineStamp river = AddPath(TerrainStampPreset.River);
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        Float3 middle = TerrainStampCommands.PointOf(river, 1);
        Assert.Equal(middle.Y - 4f, GroundAt((int)MathF.Round(middle.X), (int)MathF.Round(middle.Z)), 0.3f);
        Assert.All(TerrainSplineSceneEditor.FindFeet(_terrain, river).ToArray(), foot => Assert.Null(foot));
        TerrainStampCommands.Delete(river);

        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        road.Transform.Position += Float3.UnitY * 10f;
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: false);
        AssertFeet();
        // One past the edge has no ground beneath it
        road.Points[0].LocalPosition += new Float3(-40f, 0f, 0f);
        Assert.Null(TerrainSplineSceneEditor.FindFeet(_terrain, road)[0]);
        Assert.NotNull(TerrainSplineSceneEditor.FindFeet(_terrain, road)[1]);
        Assert.Null(TerrainSplineSceneEditor.FindFeet(null, road)[1]);

        void AssertFeet()
        {
            Float3?[] feet = TerrainSplineSceneEditor.FindFeet(_terrain, road).ToArray();
            Assert.Equal(road.Points.Count, feet.Length);
            for (int i = 0; i < feet.Length; i++)
            {
                Float3 at = TerrainStampCommands.PointOf(road, i), foot = Assert.NotNull(feet[i]);
                Assert.Equal((at.X, at.Z), (foot.X, foot.Z));
                Assert.Equal(SlopeAt(at.X), foot.Y, 0.01f);
                Assert.Equal(10f, at.Y - foot.Y, 0.01f);
            }
        }
    }

    #endregion
}
