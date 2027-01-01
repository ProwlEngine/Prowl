// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.GUI.SceneView;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Several scenes open at once as sections of the edit world: open, load, unload, remove, dirty marks, saving and setups.</summary>
public class MultiSceneTests : EditorTestHarness
{
    public MultiSceneTests() => Undo.ClearAll();

    public sealed class Marker : Component
    {
        public int Value;
        public GameObject? Target;
    }

    public sealed class Keyed : Component
    {
        public Dictionary<GameObject, int> Scores = [];
    }

    // A second file with the same content, so every identifier in it is shared with the first.
    private SceneAsset Duplicate(string from, string to)
    {
        File.Copy(AssetAbsolutePath(from), AssetAbsolutePath(to));
        return AssetDatabase.Get<SceneAsset>(Assets.ImportFile(to))!;
    }

    private SceneAsset Author(string path, params string[] roots)
    {
        var world = new Scene(SceneMode.Edit);
        foreach (string root in roots) world.Create(root).AddComponent<Marker>();
        return AssetDatabase.Get<SceneAsset>(CreateSceneAsset(world, path))!;
    }

    private static GameObject Root(OpenScene scene) => Assert.Single(scene.Section!.Roots);

    [Fact]
    public void Open_ReplacesTheSetupAtTheSafePoint_InEventOrder()
    {
        OpenScene first = Open(Author("A.scene", "a"));
        List<string> events = [];
        void Closing(OpenScene s) => events.Add("closing " + s.Name);
        void Opened(OpenScene s) => events.Add("opened " + s.Name);
        void Loaded(OpenScene s) => events.Add("loaded " + s.Name);
        EditorSceneManager.SceneClosing += Closing;
        EditorSceneManager.SceneOpened += Opened;
        EditorSceneManager.SceneLoaded += Loaded;
        try
        {
            OpenScene second = EditorSceneManager.Open(Author("B.scene", "b"));
            Assert.False(second.IsLoaded);
            Assert.Null(second.Section);

            Scene.ProcessPendingLoad();

            Assert.True(second.IsLoaded);
            Assert.True(second.IsActive);
            Assert.Equal([second], EditorSceneManager.OpenScenes);
            Assert.Equal(["closing A", "opened B", "loaded B"], events);
            Assert.False(first.IsLoaded);
            Assert.Equal("b", Root(second).Name);
        }
        finally
        {
            EditorSceneManager.SceneClosing -= Closing;
            EditorSceneManager.SceneOpened -= Opened;
            EditorSceneManager.SceneLoaded -= Loaded;
        }
    }

    [Fact]
    public void OpenAdditive_AddsASectionAfter_AndNeverListsOneSceneTwice()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        SceneAsset bAsset = Author("B.scene", "b");
        OpenScene b = Additive(bAsset);

        Assert.Equal([a, b], EditorSceneManager.OpenScenes);
        Assert.NotNull(a.Section);
        Assert.NotNull(b.Section);
        Assert.Equal([EditorSceneManager.EditWorld.Persistent, a.Section, b.Section], EditorSceneManager.EditWorld.Sections);
        Assert.True(a.IsActive);
        Assert.Same(b, Additive(bAsset));
    }

    [Fact]
    public void Unload_KeepsTheSceneListed_LoadBringsItBackInPlace()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        OpenScene c = Additive(Author("C.scene", "c"));

        EditorSceneManager.Unload(b);
        Scene.ProcessPendingLoad();
        Assert.False(b.IsLoaded);
        Assert.Equal([a, b, c], EditorSceneManager.OpenScenes);
        Assert.DoesNotContain(EditorSceneManager.EditWorld.Objects, go => go.Name == "b");

        EditorSceneManager.Load(b);
        Scene.ProcessPendingLoad();
        Assert.NotNull(a.Section);
        Assert.NotNull(b.Section);
        Assert.NotNull(c.Section);
        Assert.Equal([EditorSceneManager.EditWorld.Persistent, a.Section, b.Section, c.Section], EditorSceneManager.EditWorld.Sections);
    }

    [Fact]
    public void TheLastLoadedScene_CannotBeUnloadedOrRemoved()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"), load: false);

        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Unload(a));
        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Remove(a));

        EditorSceneManager.Remove(b);
        Assert.Equal([a], EditorSceneManager.OpenScenes);
    }

    [Fact]
    public void TwoUnloadsInOneFrame_StillLeaveOneSceneLoaded()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));

        EditorSceneManager.Unload(a);
        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Unload(b));
        Scene.ProcessPendingLoad();

        Assert.True(b.IsLoaded);
        Assert.True(b.IsActive);
    }

    [Fact]
    public void UnloadingAPendingLoad_NeverLoadsIt()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = EditorSceneManager.OpenAdditive(Author("B.scene", "b"));

        EditorSceneManager.Unload(b);
        Scene.ProcessPendingLoad();

        Assert.False(b.IsLoaded);
        Assert.DoesNotContain(EditorSceneManager.EditWorld.Objects, go => go.Name == "b");
    }

    [Fact]
    public void ASceneStillOpening_CountsAsLoaded_AndCannotBeRemoved()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = EditorSceneManager.Open(Author("B.scene", "b"));

        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Remove(b));
        Scene.ProcessPendingLoad();

        Assert.True(b.IsLoaded);
        Assert.Equal("b", Root(b).Name);
    }

    [Fact]
    public void DirtyScenes_AreRefusedUnlessForced()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        EditorSceneManager.MarkDirty(b);

        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Unload(b));
        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Remove(b));
        Assert.Throws<InvalidOperationException>(() => EditorSceneManager.Open(a.Scene!));

        EditorSceneManager.Unload(b, force: true);
        Scene.ProcessPendingLoad();
        Assert.False(b.IsLoaded);
        Assert.False(b.IsDirty);
    }

    [Fact]
    public void UnloadingAScene_DropsItsPendingStructuralEdits()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Undo.DestroyObjectImmediate(Root(b));

        EditorSceneManager.Unload(b, force: true);
        Scene.ProcessPendingLoad();
        Undo.FlushUndoRecordObjects();

        Assert.Empty(Undo.UndoSteps);
    }

    [Fact]
    public void ARootReorder_BelongsToTheMovedRootsScene()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b1", "b2"));
        GameObject second = b.Section!.Roots.ElementAt(1);

        Undo.SetSiblingIndex(second, 0, "Reorder");
        Undo.FlushUndoRecordObjects();
        Assert.Equal("b2", b.Section.Roots.First().Name);
        Assert.Single(Undo.UndoSteps);

        EditorSceneManager.Unload(b, force: true);
        Scene.ProcessPendingLoad();
        Assert.Empty(Undo.UndoSteps);
    }

    [Fact]
    public void AnEdit_MarksOnlyTheSceneOfWhatItChanged_AndNothingDuringPlay()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Marker marker = Root(b).GetComponent<Marker>()!;

        Undo.RecordObject(marker, "Edit");
        marker.Value = 3;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();

        Assert.False(a.IsDirty);
        Assert.True(b.IsDirty);

        b._dirty = false;
        using (EnterPlayMode())
            EditorSceneManager.MarkDirty(b);
        Assert.False(b.IsDirty);
    }

    [Fact]
    public void UnloadingAScene_DropsWholeStepsThatTouchIt_AndKeepsTheOthers()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Marker inA = Root(a).GetComponent<Marker>()!;
        Marker inB = Root(b).GetComponent<Marker>()!;

        Undo.RecordObject(inA, "Edit A");
        inA.Value = 1;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Undo.RecordObjects([inA, inB], "Edit Both");
        inA.Value = 2;
        inB.Value = 2;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Undo.RecordObject(inB, "Edit B");
        inB.Value = 3;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();

        EditorSceneManager.Unload(b, force: true);
        Scene.ProcessPendingLoad();

        Assert.Equal(["Edit A"], Undo.UndoSteps.Select(s => s.Name));
    }

    [Fact]
    public void Save_WritesOnlyThatScenesFile_AndSaveAsRebindsIt()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Root(b).Name = "renamed";
        EditorSceneManager.MarkDirty(b);

        Assert.True(EditorSceneManager.Save(b));
        Assert.False(b.IsDirty);
        Assert.Contains("renamed", File.ReadAllText(AssetAbsolutePath("B.scene")));
        Assert.DoesNotContain("renamed", File.ReadAllText(AssetAbsolutePath("A.scene")));

        Assert.False(EditorSceneManager.SaveAs(b, "A.scene"));
        Assert.True(EditorSceneManager.SaveAs(b, "Copy.scene"));
        Assert.Equal("Copy.scene", b.Path);
        Assert.Same(b.Scene, b.Section!.Source);
    }

    [Fact]
    public void ASetup_RoundTrips_SkippingAMissingScene()
    {
        SceneAsset aAsset = Author("A.scene", "a");
        SceneAsset bAsset = Author("B.scene", "b");
        SceneAsset cAsset = Author("C.scene", "c");
        Open(aAsset);
        OpenScene b = Additive(bAsset);
        Additive(cAsset, load: false);
        EditorSceneManager.SetActive(b);
        SceneSetup[] setup = EditorSceneManager.GetSetup();

        Open(Author("Other.scene", "o"));
        EditorSceneManager.RestoreSetup([.. setup, new SceneSetup { Asset = Guid.NewGuid(), Path = "Gone.scene", IsLoaded = true }]);
        Scene.ProcessPendingLoad();

        Assert.Equal(["A", "B", "C"], EditorSceneManager.OpenScenes.Select(o => o.Name));
        Assert.Equal([true, true, false], EditorSceneManager.OpenScenes.Select(o => o.IsLoaded));
        Assert.Equal("B", EditorSceneManager.ActiveScene.Name);
        Assert.Equal(["a", "b"], EditorSceneManager.EditWorld.Sections.Skip(1).Select(s => Assert.Single(s.Roots).Name));
    }

    [Fact]
    public void ChangingTheActiveScene_IsRemembered()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));

        EditorSceneManager.SetActive(b);

        SceneSetup remembered = Assert.Single(EditorRegistries.GetSettings<Projects.Settings.GeneralSettings>().LastSetup, s => s.IsActive);
        Assert.Equal(b.Scene!.AssetID, remembered.Asset);
    }

    [Fact]
    public void ASetup_WithAnUnreadableScene_ListsItUnloaded()
    {
        SceneAsset aAsset = Author("A.scene", "a");
        SceneAsset bAsset = Author("B.scene", "b");
        Open(aAsset);
        Additive(bAsset);
        SceneSetup[] setup = EditorSceneManager.GetSetup();
        Open(Author("Other.scene", "o"));
        File.WriteAllText(AssetAbsolutePath("B.scene"), "{ not a scene");

        EditorSceneManager.RestoreSetup(setup);
        Scene.ProcessPendingLoad();

        Assert.Equal(["A", "B"], EditorSceneManager.OpenScenes.Select(o => o.Name));
        Assert.Equal([true, false], EditorSceneManager.OpenScenes.Select(o => o.IsLoaded));
    }

    [Fact]
    public void AnAdditiveNewScene_IsEmpty()
    {
        Open(Author("A.scene", "a"));
        OpenScene untitled = EditorSceneManager.New(additive: true);
        Scene.ProcessPendingLoad();

        Assert.True(untitled.IsLoaded);
        Assert.Null(untitled.Path);
        Assert.Empty(untitled.Section!.Roots);
    }

    [Fact]
    public void Move_ReordersTheSectionsWithTheScenes()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));

        EditorSceneManager.Move(b, 0);

        Assert.Equal([b, a], EditorSceneManager.OpenScenes);
        Assert.NotNull(a.Section);
        Assert.NotNull(b.Section);
        Assert.Equal([EditorSceneManager.EditWorld.Persistent, b.Section, a.Section], EditorSceneManager.EditWorld.Sections);
    }

    [Fact]
    public void PlayMode_CopiesTheLoadedScenesInOrder_WithTheSameActiveOne()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Additive(Author("C.scene", "c"), load: false);
        EditorSceneManager.SetActive(b);

        Scene play = EditorSceneManager.BuildPlayWorld();
        try
        {
            Assert.Equal(["A", "B"], play.Sections.Skip(1).Select(s => s.Name));
            Assert.Equal("B", play.ActiveSection.Name);
            Assert.Same(b.Scene, play.ActiveSection.Source);
        }
        finally { play.Dispose(); }
    }

    [Fact]
    public void AnEnvironmentEdit_MarksTheSceneThatOwnsIt_EvenAfterTheActiveSceneChanged()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        SceneSection section = a.Section!;

        Undo.RecordObject(() => section.IsLoaded ? section.Environment : null, UndoOwner.OfScene(a), "Fog");
        section.Environment.Fog.Density = 0.5f;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        a._dirty = false;

        EditorSceneManager.SetActive(b);
        Undo.PerformUndo();

        Assert.True(a.IsDirty);
        Assert.False(b.IsDirty);
    }

    [Fact]
    public void DuplicatedScenes_NeverResolveToEachOther()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene copy = Additive(Duplicate("A.scene", "Copy.scene"));
        Marker inA = Root(a).GetComponent<Marker>()!;
        Marker inCopy = Root(copy).GetComponent<Marker>()!;
        Assert.Equal(inA.Identifier, inCopy.Identifier);

        Undo.RecordObject(inCopy, "Edit Copy");
        inCopy.Value = 7;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        inA.Value = 5;

        Undo.PerformUndo();

        Assert.Equal(0, inCopy.Value);
        Assert.Equal(5, inA.Value);
    }

    [Fact]
    public void MovingARootBetweenScenes_IsOneStep_ThatGivesItsOldIdentifierBack()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene copy = Additive(Duplicate("A.scene", "Copy.scene"));
        GameObject moving = Root(copy);
        Guid original = moving.Identifier;

        Undo.MoveGameObjectToScene(moving, a, "Move");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Guid fresh = moving.Identifier;
        Assert.NotEqual(original, fresh);
        Assert.Same(a.Section, moving.Section);
        Assert.True(copy.IsDirty);
        Assert.True(a.IsDirty);

        Undo.PerformUndo();
        Assert.Same(copy.Section, moving.Section);
        Assert.Equal(original, moving.Identifier);

        Undo.PerformRedo();
        Assert.Same(a.Section, moving.Section);
        Assert.Equal(fresh, moving.Identifier);
    }

    [Fact]
    public void ReparentingUnderAnObjectInAnotherScene_MovesIt_AndUndoesAsOneStep()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        GameObject child = Root(b);
        GameObject parent = Root(a);

        Undo.SetTransformParent(child, parent, true, "Parent");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Assert.Same(parent, child.Parent);
        Assert.Same(a.Section, child.Section);

        Undo.PerformUndo();
        Assert.False(child.Parent.IsValid());
        Assert.Same(b.Section, child.Section);
        Assert.Single(Undo.RedoSteps);
    }

    [Fact]
    public void AMove_ClearsReferencesThatWouldCrossScenes_AndUndoBringsThemBack()
    {
        var world = new Scene(SceneMode.Edit);
        GameObject door = world.Create("door");
        world.Create("holder").AddComponent<Marker>().Target = door;
        OpenScene a = Open(AssetDatabase.Get<SceneAsset>(CreateSceneAsset(world, "A.scene"))!);
        OpenScene b = Additive(Author("B.scene", "b"));
        Marker holder = a.Section!.Roots.Single(r => r.Name == "holder").GetComponent<Marker>()!;
        GameObject liveDoor = holder.Target!;

        Undo.MoveGameObjectToScene(liveDoor, b, "Move");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Assert.False(holder.Target.IsValid());

        Undo.PerformUndo();
        Assert.Same(liveDoor, holder.Target);
        Assert.Same(a.Section, liveDoor.Section);
    }

    [Fact]
    public void AMove_TakesOwnedRootsAlong_AndClearsReferencesIntoThem()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Scene world = EditorSceneManager.EditWorld;
        Marker holder = Root(a).GetComponent<Marker>()!;
        GameObject character = world.Create(a.Section!, "Character");
        GameObject helper = world.Create("Helper", owner: character.AddComponent<Marker>());
        holder.Target = helper;

        Undo.MoveGameObjectToScene(character, b, "Move");

        Assert.Same(b.Section, helper.Section);
        Assert.Null(holder.Target);
    }

    [Fact]
    public void AMove_DropsADictionaryEntryKeyedByAnObjectInAnotherScene()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        GameObject stays = Root(b);
        GameObject mover = EditorSceneManager.EditWorld.Create(b.Section!, "Mover");
        Keyed keyed = stays.AddComponent<Keyed>();
        keyed.Scores[mover] = 1;
        keyed.Scores[stays] = 2;

        Undo.MoveGameObjectToScene(mover, a, "Move");

        Assert.Equal([stays], keyed.Scores.Keys);
    }

    [Fact]
    public void SaveAs_KeepsTheHistoryValid()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Marker marker = Root(b).GetComponent<Marker>()!;
        Undo.RecordObject(marker, "Edit");
        marker.Value = 4;
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();

        Assert.True(EditorSceneManager.SaveAs(b, "Renamed.scene"));
        Undo.PerformUndo();

        Assert.Equal(0, marker.Value);
    }

    [Fact]
    public void ANewObject_GoesIntoTheSelectedObjectsScene_ElseTheActiveOne()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));

        Selection.Clear();
        Assert.Same(a.Section, GUI.Panels.HierarchyPanel.CreateGameObject("InActive", null, beginRename: false).Section);

        Selection.Select(Root(b));
        Assert.Same(b.Section, GUI.Panels.HierarchyPanel.CreateGameObject("NextToSelection", null, beginRename: false).Section);

        MenuContext.SetSection(a.Section);
        try { Assert.Same(a.Section, GUI.Panels.HierarchyPanel.CreateGameObject("FromAHeader", null, beginRename: false).Section); }
        finally { MenuContext.Clear(); }
    }

    [Fact]
    public void DuplicateAndPaste_KeepTheCopyInItsSourcesScene()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        GameObject source = Root(b);

        GameObject duplicate = Assert.Single(GUI.GameObjectClipboard.Duplicate([source]));
        Assert.Same(b.Section, duplicate.Section);

        Input.PushHandler(new FakeClipboardInput());
        try
        {
            Selection.Select(source);
            GUI.GameObjectClipboard.Copy([source]);
            GameObject pasted = Assert.Single(GUI.GameObjectClipboard.Paste());
            Assert.Same(b.Section, pasted.Section);
        }
        finally { Input.PopHandler(); }
    }

    [Fact]
    public void AReferenceField_RefusesAnObjectFromAnotherScene_NamingIt()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));

        Assert.False(EditorSceneManager.RefusesReference(a, Root(a), out _));
        Assert.True(EditorSceneManager.RefusesReference(a, Root(b), out string reason));
        Assert.Contains("'B'", reason);
        Assert.False(EditorSceneManager.RefusesReference((OpenScene?)null, Root(b), out _));
    }

    [Fact]
    public void DrawingObjectsFromTwoScenes_RefusesAReferenceIntoEither()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        Marker inA = Root(a).GetComponent<Marker>()!;
        Marker inB = Root(b).GetComponent<Marker>()!;

        using (EditorSceneManager.DrawingFor([inA, inB]))
        {
            Assert.Null(EditorSceneManager.DrawingScene);
            Assert.True(EditorSceneManager.RefusesReference(EditorSceneManager.DrawingScenes, Root(b), out _));
            Assert.True(EditorSceneManager.RefusesReference(EditorSceneManager.DrawingScenes, Root(a), out _));
        }
        using (EditorSceneManager.DrawingFor([inA]))
            Assert.False(EditorSceneManager.RefusesReference(EditorSceneManager.DrawingScenes, Root(a), out _));
        Assert.Empty(EditorSceneManager.DrawingScenes);
    }

    [Fact]
    public void HidingInTheSceneView_KeepsAcrossAReload_AndFlagsItsRenderers()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        GameObject inB = Root(b);

        b.IsHiddenInSceneView = true;
        Assert.Equal(Graphite.Rendering.RenderableFlags.SceneViewHidden, Runtime.Rendering.RenderableState.ViewFlagsFor(inB));

        EditorSceneManager.Unload(b);
        Scene.ProcessPendingLoad();
        EditorSceneManager.Load(b);
        Scene.ProcessPendingLoad();

        Assert.True(b.Section!.HiddenInSceneView);
        Assert.Equal(Graphite.Rendering.RenderableFlags.SceneViewHidden, Runtime.Rendering.RenderableState.ViewFlagsFor(Root(b)));

        Scene play = EditorSceneManager.BuildPlayWorld();
        try { Assert.All(play.Sections, s => Assert.False(s.HiddenInSceneView)); }
        finally { play.Dispose(); }
    }

    [Fact]
    public void ShowingAnObjectOfAHiddenScene_ShowsTheScene()
    {
        Open(Author("A.scene", "a"));
        OpenScene b = Additive(Author("B.scene", "b"));
        GameObject inB = Root(b);

        b.IsHiddenInSceneView = true;
        Assert.Equal((true, false), GUI.Panels.HierarchyPanel.FlagState(inB, HideFlags.HiddenInSceneView));
        Assert.False(GUI.Panels.HierarchyPanel.FlagState(inB, HideFlags.NotPickable).Off);

        GUI.Panels.HierarchyPanel.SetFlag([inB], GUI.Panels.HierarchyPanel.s_sceneViewToggle, turnOff: false);
        Assert.False(b.IsHiddenInSceneView);
        Assert.False(inB.IsHiddenInSceneView);
    }

    [Fact]
    public void OpeningAListedSceneAgain_PingsItsHeader()
    {
        SceneAsset bAsset = Author("B.scene", "b");
        Open(Author("A.scene", "a"));
        Additive(bAsset);

        Additive(bAsset);

        Assert.Equal(bAsset.AssetID, Selection.PingedGuid);
        Assert.Equal(2, EditorSceneManager.OpenScenes.Count);
    }

    [Fact]
    public void APoppedOutComponent_StaysWithItsScene_AndEmptiesWhenItUnloads()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene copy = Additive(Duplicate("A.scene", "Copy.scene"));
        Marker inCopy = Root(copy).GetComponent<Marker>()!;
        var panel = GUI.Panels.ComponentPopoutPanel.For(Root(copy), inCopy);

        Assert.Same(inCopy, panel.FindComponent().comp);

        EditorSceneManager.Unload(copy, force: true);
        Scene.ProcessPendingLoad();

        Assert.Null(panel.FindComponent().comp);
        Assert.True(a.IsLoaded);
    }

    [Fact]
    public void APoppedOutComponent_ShowsItsPlayCopy_InPlay()
    {
        Open(Author("A.scene", "a"));
        OpenScene copy = Additive(Duplicate("A.scene", "Copy.scene"));
        var panel = GUI.Panels.ComponentPopoutPanel.For(Root(copy), Root(copy).GetComponent<Marker>()!);

        Scene play = EditorSceneManager.BuildPlayWorld();
        using (EnterPlayMode())
        {
            EditorSceneManager.EnterPlayWorld(play);
            Component? shown = panel.FindComponent().comp;
            Assert.NotNull(shown);
            Assert.Same(play, shown!.GameObject.Scene);
            Assert.Equal("Copy", shown.GameObject.Section!.Name);
            EditorSceneManager.DestroyPlayWorld();
        }
        EditorSceneManager.ReturnToEditWorld();
    }
    [Fact]
    public void SaveAs_RefusesALockedPackage()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.locked");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.locked", "version": "1.0.0" }""");
        FolderLock.Write(package, true, "Installed package.");
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.False(EditorSceneManager.SaveAs(a, "Packages:/com.acme.locked/Stolen.scene"));
        Assert.False(File.Exists(Path.Combine(package, "Stolen.scene")));
    }

    [Theory]
    [InlineData("Packages:/Loose.scene")]
    [InlineData("Packages:/NotAPackage/Loose.scene")]
    [InlineData("Sub/../../Escaped.scene")]
    [InlineData("Packages:/NotAPackage/../../Escaped.scene")]
    public void SaveAs_RefusesAPlaceTheAssetDatabaseDoesNotKeep(string path)
    {
        Directory.CreateDirectory(Path.Combine(Project.PackagesPath, "NotAPackage"));
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.False(EditorSceneManager.SaveAs(a, path));
    }

    [Theory]
    [InlineData("Packages:/../Assets/Locked/x.scene")]
    [InlineData("Other/../Locked/x.scene")]
    public void SaveAs_RefusesALockedFolderReachedThroughDotDot(string path)
    {
        Directory.CreateDirectory(AssetAbsolutePath("Locked"));
        Directory.CreateDirectory(AssetAbsolutePath("Other"));
        FolderLock.Write(AssetAbsolutePath("Locked"), true, "Locked.");
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.False(EditorSceneManager.SaveAs(a, path));
        Assert.False(File.Exists(AssetAbsolutePath("Locked/x.scene")));
    }

    [Fact]
    public void SaveAs_RefusesAnotherOpenScenesFileReachedThroughDotDot()
    {
        OpenScene a = Open(Author("A.scene", "a"));
        OpenScene b = Open(Author("B.scene", "b"));

        Assert.False(EditorSceneManager.SaveAs(a, "Packages:/../Assets/B.scene"));
    }

    [Fact]
    public void SaveAs_StoresTheCanonicalPath()
    {
        Directory.CreateDirectory(AssetAbsolutePath("Sub"));
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.True(EditorSceneManager.SaveAs(a, "Sub/../C.scene"));
        Assert.Equal("C.scene", a.Path);
    }

    [Theory]
    [InlineData(".hidden/x.scene")]
    [InlineData("a:b.scene")]
    public void SaveAs_RefusesAPathThatIsNeverAnAsset(string path)
    {
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.False(EditorSceneManager.SaveAs(a, path));
    }

    [Theory]
    [InlineData("Scenes./Main.scene")]
    [InlineData("Scenes /Main.scene")]
    [InlineData("Main.scene.")]
    public void SaveAs_RefusesAPathWindowsWouldSpellAnotherWay(string path)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows trims trailing dots and spaces from names.");
        OpenScene a = Open(Author("A.scene", "a"));

        Assert.False(EditorSceneManager.SaveAs(a, path));
        Assert.False(File.Exists(Path.Combine(Project.AssetsPath, "Scenes", "Main.scene")));
        Assert.False(File.Exists(Path.Combine(Project.AssetsPath, "Main.scene")));
    }

}
