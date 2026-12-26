// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.GUI.SceneView.Editors;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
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
        TerrainHeightStamp stamp = Assert.IsType<TerrainHeightStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Heights[0], name, position));
        stamp.BlendMode = TerrainStampBlendMode.Add;
        stamp.FalloffShape = TerrainStampFalloff.None;
        stamp.Size = new Float2(16f, 16f);
        stamp.Height = height;
        return stamp;
    }

    private TerrainHeightStamp AddShape(string preset, Float3 position) =>
        Assert.IsType<TerrainHeightStamp>(TerrainStampCommands.Add(_terrain, TerrainStampPreset.Heights.Single(p => p.Name == preset), position));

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

        Assert.True(TerrainStampCommands.BakeAll(_terrain));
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
        (onTerrain.Source, onTerrain.Height, onTerrain.FalloffShape, onTerrain.Size) = (TerrainStampSource.Plateau, 2f, TerrainStampFalloff.None, new Float2(300f, 300f));
        EndStep();
        Assert.Equal(16f, GroundAt(32, 32), 1);

        Assert.True(TerrainStampCommands.BakeAll(_terrain));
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

        Undo.PerformUndo();
        Assert.Equal(["Baked", "Kept"], Order());
        TerrainHeightStamp? restored = Scene.Main.FindObject<TerrainHeightStamp>(id);
        Assert.NotNull(restored);
        Assert.True(restored.Enabled);
        Assert.Equal(0f, _data.GetHeight(32, 32), 1);
        Assert.Equal(15f, GroundAt(32, 32), 1);
    }

    [Fact]
    public void UndoOfABake_AfterTheTerrainWasRebuilt_LeavesTheStampsOff()
    {
        TerrainHeightStamp stamp = AddPlateau("Hill", new Float3(32f, 0f, 32f), 10f);
        EndStep();
        Assert.True(TerrainStampCommands.BakeAll(_terrain));
        EndStep();

        _data.ResizeHeightmap(129);
        Undo.PerformUndo();
        Assert.False(IsOn(stamp));
        Assert.Equal(10f, GroundAt(64, 64), 1);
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
        Assert.False(TerrainStampCommands.BakeAll(_terrain));
        EndStep();
        Assert.Equal(steps, Undo.UndoSteps.Count);
        Assert.True(away.Enabled);
    }

    [Fact]
    public void Add_KeepsThePresetsValues_ThroughUndoAndRedo()
    {
        Selection.Select(_terrain.GameObject);
        TerrainStampCommands.Add(_terrain, TerrainStampPreset.Heights[2], "Peak", new Float3(10f, 2f, 12f));
        EndStep();
        Assert.Same(_terrain.GameObject, Assert.Single(Selection.Selected));

        Undo.PerformUndo();
        Assert.Empty(Order());

        Undo.PerformRedo();
        List<TerrainHeightStamp> stamps = [];
        _terrain.GetStamps(stamps);
        TerrainHeightStamp stamp = Assert.Single(stamps);
        Assert.Equal(TerrainStampSource.Cone, stamp.Source);
        Assert.Equal(TerrainStampBlendMode.Max, stamp.BlendMode);
        Assert.Equal((35f, new Float2(64f, 64f)), (stamp.Height, stamp.Size));
        Assert.Equal(new Float3(10f, 2f, 12f), stamp.Transform.Position);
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

        Assert.True(TerrainStampCommands.BakeAll(_terrain));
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
    public void Bake_OneSurfaceStamp_UndoBringsItBack()
    {
        TerrainStampBase hole = TerrainStampCommands.Add(_terrain, TerrainStampPreset.Hole, new Float3(32f, 0f, 32f));
        Guid id = hole.Identifier;
        EndStep();
        Assert.True(TerrainStampCommands.Bake(_terrain, hole));
        EndStep();
        Assert.True(_data.IsCellHole(32, 32));
        Assert.Empty(Order());

        Undo.PerformUndo();
        TerrainHoleStamp? restored = Scene.Main.FindObject<TerrainHoleStamp>(id);
        Assert.NotNull(restored);
        Assert.True(restored.Enabled);
        Assert.False(_data.IsCellHole(32, 32));
        _terrain.SyncStamps(loadImages: false, bakeOcclusion: true);
        Assert.True(_terrain.IsCellHole(32, 32));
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

        Assert.True(TerrainStampCommands.CanMovePast(stamps[0], stamps[1]));
        TerrainStampCommands.MovePast(stamps[0], stamps[1]);
        EndStep();
        Assert.Equal(["Paint", "Hill", "Cliff Rule", "Hole", "Clear Grass"], Order());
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
        using IDisposable font = UseFont();
        TerrainTab tab = TerrainEditor.ActiveTab;
        Guid picked = TerrainEditor.SelectedStamp;
        // The running editor fills this in. Asset fields are its own, and draw nothing here.
        PropertyInfo? assetFields = typeof(EditorApplication).GetProperty(nameof(EditorApplication.PropertyGridConfig));
        Assert.NotNull(assetFields);
        object? before = assetFields.GetValue(null);
        assetFields.SetValue(null, new PropertyGridConfig { FallbackFieldDrawer = (_, _, _, _, _, _, _) => true });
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
            assetFields.SetValue(null, before);
            TerrainEditor.ActiveTab = tab;
            TerrainEditor.SelectedStamp = picked;
        }
    }

    // The font the running editor has, without which no text draws and the theme is made anew each time it is asked for
    private static IDisposable UseFont()
    {
        using Stream? file = typeof(EditorTheme).Assembly.GetManifestResourceStream("Prowl.Editor.Resources.Geist-Regular.ttf");
        Assert.NotNull(file);
        FontScope scope = new(EditorTheme.DefaultFont);
        EditorTheme.DefaultFont = new Scribe.FontFile(file);
        return scope;
    }

    private sealed class FontScope(Scribe.FontFile? before) : IDisposable
    {
        public void Dispose() => EditorTheme.DefaultFont = before;
    }

    private static IEnumerable<Action> StatesOf(TerrainStampBase stamp)
    {
        yield return () => { };
        yield return () => stamp.FalloffShape = TerrainStampFalloff.None;
        yield return () => stamp.Enabled = false;
        if (stamp is TerrainHeightStamp height)
            foreach (TerrainStampSource source in Enum.GetValues<TerrainStampSource>())
                yield return () => height.Source = source;
        if (stamp is TerrainSurfaceStamp surface)
            yield return () => surface.Mask.UseHeightFilter = surface.Mask.UseSlopeFilter = surface.Mask.UseCurvatureFilter = surface.Mask.UseNoiseBreakup = true;
        if (stamp is TerrainDetailStamp detail)
        {
            yield return () => (detail.CoverWholeTerrain, detail.OnlyOnLayer) = (true, true);
            foreach (TerrainDetailStampMode mode in Enum.GetValues<TerrainDetailStampMode>())
                yield return () => detail.Mode = mode;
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

        Assert.True(TerrainStampCommands.CanMovePast(a, b));
        TerrainStampCommands.MovePast(a, b);
        EndStep();
        Assert.Equal(["B", "A", "C"], Order());

        TerrainStampCommands.MovePast(c, a);
        EndStep();
        Assert.Equal(["B", "C", "A"], Order());

        Undo.PerformUndo();
        Undo.PerformUndo();
        Assert.Equal(["A", "B", "C"], Order());

        b.GameObject.SetParent(a.GameObject, worldPositionStays: true);
        Assert.False(TerrainStampCommands.CanMovePast(b, a));
        Assert.False(TerrainStampCommands.CanMovePast(b, c));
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

        TerrainStampBase crater = TerrainStampCommands.Add(terrain, TerrainStampPreset.Heights.Single(preset => preset.Name == "Crater"), middle);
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
        (hill.Source, hill.BlendMode) = (TerrainStampSource.Plateau, TerrainStampBlendMode.Multiply);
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
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Bake_OfAPath_UndoesAndRedoes(bool alone)
    {
        _data.SetDetailDensities([Enumerable.Repeat(1f, 65 * 65).ToArray()]);
        TerrainSplineStamp road = AddPath(TerrainStampPreset.Road);
        foreach (TerrainSplinePoint point in road.Points)
            point.LocalPosition.Y = 20f;
        road.Strength = road.PaintStrength = 0.5f;
        EndStep();
        AssertGround(baked: false);
        Assert.True(alone ? TerrainStampCommands.Bake(_terrain, road) : TerrainStampCommands.BakeAll(_terrain));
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
        Assert.Equal([(true, false, false, false, false), (false, true, false, false, false), (false, true, false, false, false), (false, false, true, false, false), (false, false, false, true, false)],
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
            _tools = new SceneToolContext(_handles);
            Focused = true;
            Selection.Select(selected);
            Frame();
            // Takes the arrows other viewports left waiting to be drawn, which every tool shares
            DrawnVertices();
        }

        public bool Focused { set => _handles.PanelFocused = value; }

        public ControlID Nearest => _handles.Nearest;

        public void Frame()
        {
            Undo.FlushFrame();
            Undo.BeginFrameInput(_input.Down, _input.Held, shortcut: false);
            ShortcutManager.BeginFrame();
            _handles.BeginFrame(_camera, new Rect(0, 0, 800, 600), _mouse, viewportHovered: true);
            _tools.Begin(Scene.Main, this);
            SceneToolManager.SyncAvailability(_tools);
            SceneToolManager.TickInput(_tools);
            _handles.AddDefaultControl(_handles.GetControlID("pick"));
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

        // Without Shift the ground is left to picking objects
        view.Hover(between);
        ControlID picking = view.Nearest;
        view.Press();
        view.Release();
        Assert.Equal(3, road.Points.Count);

        view.Hold(KeyCode.ShiftLeft);
        view.Hover(between);
        Assert.NotEqual(picking, view.Nearest);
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
        Assert.Equal(picking, view.Nearest);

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
    }

    #endregion
}
