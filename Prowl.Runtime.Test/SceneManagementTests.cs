// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>
/// Tests for Scene object management (Add/Remove/Clear/Flush, collection views, Find*) and the
/// built-in static scene manager (Load/Unload/Current). Lifecycle ordering is covered separately
/// by <see cref="LifecycleTests"/>.
/// </summary>
public class SceneManagementTests : RuntimeTestBase
{
    // Disposing a scene must actually dispose its GameObjects (roots and children).
    [Fact]
    public void Dispose_MarksGameObjectsDisposed()
    {
        Scene scene = CreateScene();
        GameObject root = CreateGameObject("root");
        GameObject child = CreateGameObject("child");
        child.SetParent(root);
        scene.Add(root);

        scene.Dispose();

        Assert.True(root.IsDisposed, "Root GameObject should be disposed.");
        Assert.True(child.IsDisposed, "Child GameObject should be disposed.");
    }

    // ---- Add / Remove ----

    [Fact]
    public void Add_RegistersObject_AndSetsScene()
    {
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();

        scene.Add(go);

        Assert.Same(scene, go.Scene);
        Assert.Equal(1, scene.ObjectCount);
        Assert.Contains(go, scene.Objects);
    }

    [Fact]
    public void Add_IsIdempotent()
    {
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();

        scene.Add(go);
        scene.Add(go);

        Assert.Equal(1, scene.ObjectCount);
    }

    [Fact]
    public void Add_RegistersChildrenRecursively()
    {
        Scene scene = CreateScene();
        GameObject parent = CreateGameObject("Parent");
        GameObject child = CreateGameObject("Child");
        child.SetParent(parent);

        scene.Add(parent);

        Assert.Equal(2, scene.ObjectCount);
        Assert.Same(scene, child.Scene);
    }

    [Fact]
    public void Remove_UnregistersObject_AndClearsScene()
    {
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();
        scene.Add(go);

        scene.Remove(go);

        Assert.Null(go.Scene);
        Assert.Equal(0, scene.ObjectCount);
    }

    [Fact]
    public void Remove_UnregistersChildrenRecursively()
    {
        Scene scene = CreateScene();
        GameObject parent = CreateGameObject("Parent");
        GameObject child = CreateGameObject("Child");
        child.SetParent(parent);
        scene.Add(parent);

        scene.Remove(parent);

        Assert.Equal(0, scene.ObjectCount);
        Assert.Null(child.Scene);
    }

    [Fact]
    public void Add_MovesObjectFromPreviousScene()
    {
        Scene scene1 = CreateScene();
        Scene scene2 = CreateScene();
        GameObject go = CreateGameObject();
        scene1.Add(go);

        scene2.Add(go);

        Assert.Same(scene2, go.Scene);
        Assert.DoesNotContain(go, scene1.Objects);
        Assert.Contains(go, scene2.Objects);
    }

    [Fact]
    public void Clear_RemovesAllObjects()
    {
        Scene scene = CreateScene();
        scene.Add(CreateGameObject("A"));
        scene.Add(CreateGameObject("B"));

        scene.Clear();

        Assert.Equal(0, scene.ObjectCount);
        Assert.Equal(0, scene.ObjectCount);
    }

    [Fact]
    public void Flush_DropsDisposedObjects()
    {
        Scene scene = CreateScene();
        GameObject keep = CreateGameObject("Keep");
        GameObject drop = CreateGameObject("Drop");
        scene.Add(keep);
        scene.Add(drop);

        drop.Dispose();
        // Count and AllObjects both exclude disposed objects immediately (before Flush), so they
        // alone can't prove Flush does anything - verify Flush actually removes it from the scene.
        Assert.Equal(1, scene.ObjectCount);
        Assert.DoesNotContain(drop, scene.Objects);
        Assert.NotNull(drop.Scene); // still owned by the scene until flushed

        scene.Flush();

        Assert.Null(drop.Scene); // Flush detached it from the scene
        Assert.Equal(1, scene.ObjectCount);
        Assert.Contains(keep, scene.Objects);
    }

    // ---- Collection views ----

    [Fact]
    public void RootObjects_ExcludesChildren()
    {
        Scene scene = CreateScene();
        GameObject parent = CreateGameObject("Parent");
        GameObject child = CreateGameObject("Child");
        child.SetParent(parent);
        scene.Add(parent);

        Assert.Single(scene.Roots);
        Assert.Contains(parent, scene.Roots);
        Assert.DoesNotContain(child, scene.Roots);
    }

    [Fact]
    public void SaveableObjects_ExcludesDontSave()
    {
        Scene scene = CreateScene();
        GameObject normal = CreateGameObject("Normal");
        GameObject hidden = CreateGameObject("Hidden");
        hidden.HideFlags = HideFlags.DontSave;
        scene.Add(normal);
        scene.Add(hidden);

        var saveable = scene.SaveableObjects.ToList();

        Assert.Contains(normal, saveable);
        Assert.DoesNotContain(hidden, saveable);
    }

    // ---- Find ----

    [Fact]
    public void FindObject_FindsGameObjectAndComponent()
    {
        Scene scene = CreateScene();
        GameObject go = CreateGameObject();
        PlainComponent comp = go.AddComponent<PlainComponent>();
        scene.Add(go);

        Assert.Same(go, scene.FindObject<GameObject>(go.Identifier));
        Assert.Same(comp, scene.FindObject<PlainComponent>(comp.Identifier));
        Assert.Null(scene.FindObject(Guid.NewGuid()));
    }

    // ---- Static scene manager ----
    //
    // Load only queues. The swap lands at the end of the frame, which the game loop drives and these
    // tests drive by hand. There is no unload: there is always a current scene.

    private interface IProbe { }

    private sealed class Probed : Component, IProbe { }

    private sealed class OtherProbed : Component { }

    // The index is built by the first query and then kept as components join, so later joins and destroyed members
    // show up correctly without a rescan.
    [Fact]
    public void GetAll_TracksComponentsJoiningAndLeaving_ByClassAndInterface()
    {
        Scene world = CreateScene(enable: true);
        GameObject a = CreateGameObject("A");
        Probed first = a.AddComponent<Probed>();
        world.Add(a);
        Assert.Equal([first], world.GetAll<IProbe>());

        GameObject b = CreateGameObject("B");
        b.AddComponent<OtherProbed>();
        world.Add(b);
        Probed second = b.AddComponent<Probed>();
        Assert.Equal([first, second], world.GetAll<Probed>());
        Assert.Equal([first, second], world.GetAll<IProbe>());

        second.Enabled = false;
        Assert.Equal([first], world.GetAll<IProbe>());
        Assert.Equal([first, second], world.GetAll<IProbe>(includeDisabled: true));

        a.Dispose();
        Assert.Equal([second], world.GetAll<Probed>(includeDisabled: true));
        Assert.Null(world.Get<Probed>());

        world.Remove(b);
        Assert.Empty(world.GetAll<Probed>(includeDisabled: true));
    }

    [Fact]
    public void FindObject_ByIdentifier_FollowsIdentifierChangesAndLeaving()
    {
        Scene world = CreateScene();
        GameObject go = CreateGameObject();
        PlainComponent comp = go.AddComponent<PlainComponent>();
        world.Add(go);

        Assert.Same(go, world.FindObject(go.Identifier));
        Assert.True(world.TryFindObject(comp.Identifier, out PlainComponent found));
        Assert.Same(comp, found);

        Guid old = go.Identifier, renewed = Guid.NewGuid();
        go.SetIdentifier(renewed);
        Assert.Null(world.FindObject(old));
        Assert.Same(go, world.FindObject(renewed));

        world.Remove(go);
        Assert.Null(world.FindObject(renewed));
    }

    [Fact]
    public void FindObject_ByNamePathAndTag()
    {
        Scene world = CreateScene();
        GameObject level = CreateGameObject("Level");
        GameObject props = CreateGameObject("Props");
        GameObject door = CreateGameObject("Door");
        door.Tag = "Player";
        props.SetParent(level);
        door.SetParent(props);
        world.Add(level);

        Assert.Same(door, world.FindObject("Door"));
        Assert.Same(door, world.FindObjectByPath("Level/Props/Door"));
        Assert.Null(world.FindObjectByPath("Level/Door"));
        Assert.Same(door, world.FindObjectWithTag("Player"));
        var tagged = new List<GameObject>();
        world.FindObjectsWithTag("Player", tagged);
        Assert.Equal([door], tagged);
        Assert.Equal([level], world.Roots);
        Assert.Equal(3, world.ObjectCount);
    }

    // ---- Sections ----

    [Fact]
    public void ANewWorld_HasPersistentThenOneActiveSection()
    {
        Scene world = Scene.CreateScene("Level");
        try
        {
            Assert.Equal(2, world.Sections.Count);
            Assert.True(world.Sections[0].IsPersistent);
            Assert.Same(world.Sections[1], world.ActiveSection);
            Assert.Equal("Level", world.ActiveSection.Name);
            Assert.Throws<InvalidOperationException>(() => world.ActiveSection = world.Persistent);
            Assert.Throws<InvalidOperationException>(() => world.Persistent.Capture());
        }
        finally { world.Dispose(); }
    }

    [Fact]
    public void ObjectsJoinTheActiveSection_TheirParentsSection_OrTheirOwners()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");

        GameObject inActive = world.Create("A");
        GameObject inOther = world.Create(other, "B");
        GameObject child = world.Create("Child", parent: inOther);
        GameObject owned = world.Create("Puppet", owner: inOther.AddComponent<PlainComponent>());

        Assert.Same(world.ActiveSection, inActive.Section);
        Assert.Same(other, inOther.Section);
        Assert.Same(other, child.Section);
        Assert.Same(other, owned.Section);
        Assert.Equal([inActive], world.ActiveSection.Roots);
        Assert.Equal([inOther, owned], other.Roots);
        Assert.Equal([inActive, inOther, owned], world.Roots);
    }

    [Fact]
    public void SectionsOwnTheirSettings_AndTheWorldShowsTheActiveOnes()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        other.Lighting.LightmapScale = 5f;

        Assert.NotEqual(5f, world.Lighting.LightmapScale);
        world.ActiveSection = other;
        Assert.Equal(5f, world.Lighting.LightmapScale);
        Assert.Same(other.Environment, world.Environment);
    }

    [Fact]
    public void ReparentingAcrossSections_MovesTheSubtree_AndSetParentNullKeepsTheSection()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject anchor = world.Create(other, "Anchor");
        GameObject mover = world.Create("Mover");
        GameObject moverChild = world.Create("MoverChild", parent: mover);

        mover.SetParent(anchor);
        Assert.Same(other, moverChild.Section);
        Assert.DoesNotContain(mover, world.ActiveSection.Roots);

        mover.SetParent(null!);
        Assert.Same(other, mover.Section);
        Assert.Equal([anchor, mover], other.Roots);
    }

    [Fact]
    public void Capture_WritesOneSection_AndSavesReferencesIntoAnotherAsNull()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject target = world.Create(other, "TargetInOther");
        GameObject holder = world.Create("Holder");
        holder.AddComponent<SectionLink>().Target = target;

        SceneContent content = world.ActiveSection.Capture();

        GameObject saved = Assert.Single(content.Objects);
        Assert.Equal("Holder", saved.Name);
        Assert.Null(saved.GetComponent<SectionLink>()!.Target);
    }

    private sealed class SectionLink : Component
    {
        public GameObject? Target;
    }

    [Fact]
    public void MovingIntoASectionThatHoldsTheIdentifier_GivesAFreshOne()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject first = world.Create(other, "First");
        GameObject second = world.Create("Second");
        second.SetIdentifier(first.Identifier);

        second.MoveTo(other);

        Assert.NotEqual(first.Identifier, second.Identifier);
        Assert.Same(first, world.FindObject(other, first.Identifier));
    }

    [Fact]
    public void ALightmapPlacement_StaysWithAMovedRenderer_AndFollowsARebake()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject renderer = world.Create("Renderer");
        SceneLighting lighting = world.ActiveSection.Lighting;
        lighting.Placements[renderer.Identifier] = new LightmapPlacement { Index = 0 };
        lighting.MarkChanged();
        var cache = new Rendering.BakedLightingBinding.Cache();
        Assert.Equal(0, Rendering.BakedLightingBinding.Resolve(renderer, ref cache).Placement?.Index);

        renderer.MoveTo(other);
        renderer.SetIdentifier(Guid.NewGuid());
        Assert.Same(lighting, Rendering.BakedLightingBinding.Resolve(renderer, ref cache).Lighting);
        Assert.Equal(0, Rendering.BakedLightingBinding.Resolve(renderer, ref cache).Placement?.Index);

        lighting.Placements.Clear();
        lighting.MarkChanged();
        Assert.Null(Rendering.BakedLightingBinding.Resolve(renderer, ref cache).Placement);
    }

    [Fact]
    public void Lookups_SkipRemovedComponents_DormantWorlds_AndIgnoreSectionLookupHistory()
    {
        Scene world = CreateScene(enable: true);
        GameObject holder = world.Create("Holder");
        SectionLink removed = holder.AddComponent<SectionLink>();
        holder.RemoveComponent(removed);
        Assert.DoesNotContain(removed, world.GetAll<SectionLink>(includeDisabled: true));

        SceneSection other = world.CreateSection("Other");
        GameObject first = world.Create("First");
        GameObject twin = world.Create(other, "Twin");
        twin.SetIdentifier(first.Identifier);
        Assert.Same(twin, world.FindObject(other, first.Identifier));
        Assert.Same(first, world.FindObject(first.Identifier));

        Scene dormant = CreateScene();
        dormant.Create("Cam").AddComponent<SectionLink>();
        Assert.Null(dormant.Get<SectionLink>());
        Assert.Single(dormant.GetAll<SectionLink>(includeDisabled: true));
    }

    [Fact]
    public void Step_RefusesADormantWorld_AndRunsOneFrameOfAPausedOne()
    {
        Scene dormant = CreateScene();
        Assert.Throws<InvalidOperationException>(() => dormant.Step(0.1f));

        Scene paused = CreateScene(enable: true);
        paused.Paused = true;
        paused.Step(0.1f);
        Assert.Equal(0.1f, paused.Clock.DeltaTime, 3);
    }

    [Fact]
    public void DestroyingMain_RaisesMainChangedToNothing()
    {
        Scene world = Scene.CreateScene("Bound");
        Scene.Main = world;
        (Scene? From, Scene? To)? changed = null;
        void Handler(Scene? from, Scene? to) => changed = (from, to);
        Scene.MainChanged += Handler;
        try { world.Dispose(); }
        finally { Scene.MainChanged -= Handler; }

        Assert.Equal((world, null), changed);
        Assert.False(Scene.HasMain);
    }

    [Fact]
    public void CreatingIntoAnUnloadedSection_IsRefused()
    {
        Scene world = CreateScene();
        SceneSection level = world.CreateSection("Level");
        level.Unload();
        Scene.ProcessPendingLoad();

        Assert.Throws<InvalidOperationException>(() => world.Create(level, "Late"));
        Assert.DoesNotContain(world.Objects, go => go.Name == "Late");
    }

    [Fact]
    public void AnUnloadedAnimator_LeavesTheWorldsAnimation()
    {
        Scene world = CreateScene(enable: true);
        SceneSection level = world.CreateSection("Level");
        Animator animator = world.Create(level, "Character").AddComponent<Animator>();
        Assert.Contains(animator, world.Animation.Animators);

        level.Unload();
        Scene.ProcessPendingLoad();
        Assert.DoesNotContain(animator, world.Animation.Animators);

        Animator destroyed = world.Create("Other").AddComponent<Animator>();
        destroyed.GameObject.Dispose();
        Assert.DoesNotContain(destroyed, world.Animation.Animators);
    }

    private sealed class GizmoCounter : Component
    {
        public int Draws;
        public override void DrawGizmos() => Draws++;
    }

    [Fact]
    public void ASectionHiddenInTheSceneView_DrawsNoGizmos()
    {
        Scene world = CreateScene(enable: true);
        SceneSection hidden = world.CreateSection("Hidden");
        GizmoCounter shown = world.Create("Shown").AddComponent<GizmoCounter>();
        GizmoCounter skipped = world.Create(hidden, "Skipped").AddComponent<GizmoCounter>();
        hidden.HiddenInSceneView = true;

        world.DrawGizmos();

        Assert.Equal(1, shown.Draws);
        Assert.Equal(0, skipped.Draws);
    }

    [Fact]
    public void OwnedRoots_FollowAParentingIntoAnotherSection()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        GameObject character = world.Create("Character");
        GameObject helper = world.Create("Helper", owner: character.AddComponent<SectionLink>());
        GameObject anchor = world.Create(other, "Anchor");

        character.SetParent(anchor);

        Assert.Same(other, helper.Section);
    }

    [Fact]
    public void MovingToAnotherWorld_GivesAFreshIdentifierOnAClash()
    {
        Scene from = CreateScene();
        Scene to = CreateScene();
        GameObject mover = from.Create("Mover");
        GameObject holder = to.Create("Holder");
        Guid shared = holder.Identifier;
        mover.SetIdentifier(shared);
        SectionLink link = mover.AddComponent<SectionLink>();
        link.Identifier = holder.AddComponent<SectionLink>().Identifier;

        mover.MoveTo(to);

        Assert.NotEqual(shared, mover.Identifier);
        Assert.NotEqual(holder.GetComponent<SectionLink>()!.Identifier, link.Identifier);
        Assert.Same(holder, to.FindObject(to.ActiveSection, shared));
    }

    [Fact]
    public void MainCamera_FollowsDepthTargetBackgroundAndEnabling()
    {
        Scene world = CreateScene(enable: true);
        Camera low = world.Create("Low").AddComponent<Camera>();
        Camera high = world.Create("High").AddComponent<Camera>();
        low.Depth = 0;
        high.Depth = 1;
        Assert.Same(high, world.MainCamera);

        high.Background = CameraBackground.None;
        Assert.Same(low, world.MainCamera);
        high.Background = CameraBackground.Skybox;
        high.GameObject.Enabled = false;
        Assert.Same(low, world.MainCamera);
        high.GameObject.Enabled = true;
        low.Depth = 5;
        Assert.Same(low, world.MainCamera);
    }

    [Fact]
    public void MainCamera_FollowsHidingAndATargetGoingAway()
    {
        Scene world = CreateScene(enable: true);
        Camera low = world.Create("Low").AddComponent<Camera>();
        Camera high = world.Create("High").AddComponent<Camera>();
        low.Depth = 0;
        high.Depth = 1;
        Assert.Same(high, world.MainCamera);

        high.GameObject.HideFlags = HideFlags.HideAndDontSave;
        Assert.Same(low, world.MainCamera);
        high.GameObject.HideFlags = HideFlags.None;
        Assert.Same(high, world.MainCamera);

        var target = new RenderTexture(4, 4, false, [TextureFormat.RGBA8]);
        high.Target = target;
        Assert.Same(low, world.MainCamera);
        target.Dispose();
        Assert.Same(high, world.MainCamera);
    }

    [Fact]
    public void Roots_WalkEverySectionInOrder_WithoutAllocating()
    {
        Scene world = CreateScene();
        SceneSection other = world.CreateSection("Other");
        world.Create("A");
        world.Create(other, "B");
        world.Create("Gone").Dispose();
        Assert.Equal(["A", "B"], world.Roots.Select(r => r.Name));
        Assert.True(world.Persistent.Roots.IsEmpty);

        int count = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        foreach (GameObject root in world.Roots) count++;
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(2, count);
    }

    [Fact]
    public void SiblingIndex_CountsOnlyLiveRoots()
    {
        Scene world = CreateScene();
        GameObject gone = world.Create("Gone");
        GameObject a = world.Create("A");
        GameObject b = world.Create("B");
        GameObject parent = world.Create("Parent");
        GameObject child = world.Create("Child", parent);
        gone.Dispose();
        parent.Dispose();

        Assert.Equal(1, b.SiblingIndex);
        b.SiblingIndex = 0;
        Assert.Equal(["B", "A"], world.ActiveSection.Roots.Select(r => r.Name));
        Assert.DoesNotContain(child, world.ActiveSection._rootsList);
    }

    [Fact]
    public void ADestroyingWorld_RefusesNewObjects()
    {
        Scene world = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        SpawnOnDisable spawner = go.AddComponent<SpawnOnDisable>();
        world.Add(go);

        world.Dispose();

        Assert.True(spawner.Refused);
    }

    private sealed class SpawnOnDisable : Component
    {
        public bool Refused;
        public override void OnDisable()
        {
            try { GameObject.Scene!.Create("Late"); }
            catch (InvalidOperationException) { Refused = true; }
        }
    }

    [Fact]
    public void Main_IsNeverMadeOnTheFly_OnceItsWorldIsGone()
    {
        Scene.Main.Dispose();

        Assert.False(Scene.HasMain);
        Assert.Throws<InvalidOperationException>(() => Scene.Main);
        Assert.Throws<InvalidOperationException>(() => Scene.Active);
    }

    [Fact]
    public void BindingMain_RaisesMainChanged_InsideTheNewWorld()
    {
        Scene previous = Scene.Main;
        Scene next = CreateScene(enable: true);
        (Scene? From, Scene? To, Scene? Active) seen = default;
        void Handler(Scene? from, Scene? to) => seen = (from, to, Scene.Active);
        Scene.MainChanged += Handler;
        try { Scene.Main = next; }
        finally { Scene.MainChanged -= Handler; }

        Assert.Equal((previous, next, next), seen);
    }

    private sealed class GateProbe : Component
    {
        public bool EnableSawPlaying, DisableSawPlaying;
        public override void OnEnable() => EnableSawPlaying = GameObject.Scene!.IsPlaying;
        public override void OnDisable() => DisableSawPlaying = GameObject.Scene!.IsPlaying;
    }

    // Running is set before OnEnable and Dormant after OnDisable, so the gameplay gate passes for both.
    [Fact]
    public void ActivateAndDeactivate_DeliverLifecycle_WhileTheWorldCountsAsPlaying()
    {
        Scene world = CreateScene();
        GameObject go = CreateGameObject();
        GateProbe probe = go.AddComponent<GateProbe>();
        world.Add(go);
        Assert.False(world.IsPlaying);

        world.Activate();
        Assert.True(probe.EnableSawPlaying);
        Assert.True(world.IsPlaying);

        world.Deactivate();
        Assert.True(probe.DisableSawPlaying);
        Assert.Equal(SceneState.Dormant, world.State);
        Assert.False(world.IsPlaying);
    }

    [Fact]
    public void EditAndPreviewWorlds_NeverPlay()
    {
        Scene edit = new(SceneMode.Edit);
        Scene preview = new(SceneMode.Preview);
        GameObject go = CreateGameObject();
        GateProbe probe = go.AddComponent<GateProbe>();
        edit.Add(go);
        edit.Activate();
        preview.Activate();

        Assert.False(edit.IsPlaying);
        Assert.False(preview.IsPlaying);
        Assert.False(probe.EnableSawPlaying);
        edit.Dispose();
        preview.Dispose();
    }

    [Fact]
    public void Destroy_GoesThroughDestroying_StillPlayingForOnDisable()
    {
        Scene world = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        GateProbe probe = go.AddComponent<GateProbe>();
        world.Add(go);
        SceneState? raisedIn = null;
        void Handler(Scene w) => raisedIn = w.State;
        Scene.Destroying += Handler;
        try { world.Dispose(); }
        finally { Scene.Destroying -= Handler; }

        Assert.Equal(SceneState.Destroying, raisedIn);
        Assert.True(probe.DisableSawPlaying);
        Assert.Equal(SceneState.Destroyed, world.State);
        Assert.DoesNotContain(world, Scene.All);
        Assert.ThrowsAny<InvalidOperationException>(world.Activate);
    }

    [Fact]
    public void Destroy_UnloadsEverySection()
    {
        Scene world = CreateScene(enable: true);
        SceneSection level = world.ActiveSection;
        List<SceneSection> unloading = [];
        void Handler(SceneSection s) => unloading.Add(s);
        Scene.Unloading += Handler;
        try { world.Dispose(); }
        finally { Scene.Unloading -= Handler; }

        Assert.False(level.IsLoaded);
        Assert.True(level.UnloadToken.IsCancellationRequested);
        Assert.Contains(level, unloading);
        Assert.Throws<InvalidOperationException>(() => new GameObject("Late").MoveTo(level));
    }

    private sealed class RaycastOnDisable : Component
    {
        public bool Hit;
        public override void OnDisable() => Hit = Physics.Raycast(new Float3(0, 0, -5), new Float3(0, 0, 1), 10f);
    }

    [Fact]
    public void Destroy_KeepsPhysicsUntilEverythingIsDisabled()
    {
        Scene world = CreateScene(enable: true);
        RaycastOnDisable probe = world.Create("Probe").AddComponent<RaycastOnDisable>();
        world.Create("Wall").AddComponent<BoxCollider>();
        Tick(world, 1);

        world.Dispose();

        Assert.True(probe.Hit);
    }

    private sealed class JoinCounter : Component
    {
        public int Joins, Leaves;
        protected internal override void JoinWorld(Scene world) => Joins++;
        protected internal override void LeaveWorld(Scene world) => Leaves++;
    }

    private sealed class DisableOther : Component
    {
        public GameObject? Other;
        public override void OnEnable() => Other!.Enabled = false;
    }

    [Fact]
    public void ActivatingAWorld_JoinsEachComponentOnce_AndLeavesOnesDisabledBeforeTheirTurn()
    {
        Scene world = CreateScene();
        GameObject first = world.Create("First");
        GameObject second = world.Create("Second");
        JoinCounter counted = first.AddComponent<JoinCounter>();
        JoinCounter skipped = second.AddComponent<JoinCounter>();
        first.AddComponent<DisableOther>().Other = second;

        world.Activate();

        Assert.Equal(1, counted.Joins);
        Assert.Equal(skipped.Joins, skipped.Leaves);
    }

    [Fact]
    public void EnableAndDisable_AreIdempotent()
    {
        Scene scene = CreateScene();

        scene.Activate();
        scene.Activate();
        Assert.Equal(SceneState.Running, scene.State);

        scene.Deactivate();
        scene.Deactivate();
        Assert.NotEqual(SceneState.Running, scene.State);
    }

    // A component disposing its own scene mid-callback used to blow up on the trailing Flush().
    [Fact]
    public void FrameCallbacks_OnASceneDisposedMidCallback_DoNotThrow()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        UpdateActionComponent driver = go.AddComponent<UpdateActionComponent>();
        driver.Action = () => scene.Dispose();
        scene.Add(go);

        scene.Update(); // must not throw

        Assert.True(scene.IsDisposed);
    }

    [Fact]
    public void FrameCallbacks_OnADisposedScene_AreNoOps()
    {
        Scene scene = CreateScene(enable: true);
        scene.Dispose();

        scene.Update();
        scene.FixedUpdate();
        scene.DrawGizmos();
        scene.Flush();
        Assert.False(scene.Render());
    }

    // ---- Surviving a scene load ----

    private sealed class TickCounter : Component
    {
        public int Enables, Disables, Updates;
        public override void OnEnable() => Enables++;
        public override void OnDisable() => Disables++;
        public override void Update() => Updates++;
    }

    // What a Load does at the safe point, without a stored scene.
    private static void LoadEmpty(Scene world) => world.ReplaceContent(new SceneContent(), "Next", null);

    [Fact]
    public void Persistent_SurvivesALoad_WithoutRestarting_AndKeepsItsRegistrations()
    {
        Scene main = Scene.Main;
        GameObject keeper = main.Create("Keeper");
        TickCounter comp = keeper.AddComponent<TickCounter>();
        Camera camera = keeper.AddComponent<Camera>();
        GameObject doomed = main.Create("Doomed");
        keeper.Persistent = true;
        Update(main);

        LoadEmpty(main);
        Update(main);

        Assert.False(keeper.IsDisposed);
        Assert.True(doomed.IsDisposed, "Anything not persistent goes with the old level.");
        Assert.Equal(2, comp.Updates);
        Assert.Equal(1, comp.Enables);
        Assert.Equal(0, comp.Disables);
        Assert.Same(camera, main.MainCamera);
    }

    [Fact]
    public void Persistent_IsSetOnARoot_AndReadOnAChildForItsRoot()
    {
        Scene main = Scene.Main;
        GameObject root = main.Create("Root");
        GameObject child = main.Create("Child", root);

        Assert.Throws<InvalidOperationException>(() => child.Persistent = true);
        root.Persistent = true;
        Assert.True(child.Persistent);
        Assert.Same(main.Persistent, child.Section);

        LoadEmpty(main);

        Assert.False(root.IsDisposed);
        Assert.False(child.IsDisposed);
        Assert.Same(root, child.Parent);
    }

    [Fact]
    public void Persistent_SetBackToFalse_LetsItGoWithTheLevel()
    {
        Scene main = Scene.Main;
        GameObject go = main.Create("Go");

        go.Persistent = true;
        go.Persistent = false;
        LoadEmpty(main);

        Assert.True(go.IsDisposed);
    }

    [Fact]
    public void Persistent_ADestroyedObject_IsDroppedNotResurrected()
    {
        Scene main = Scene.Main;
        GameObject go = main.Create("Go");
        go.Persistent = true;

        go.Dispose();
        LoadEmpty(main);

        Assert.DoesNotContain(go, main.Objects);
    }

    [Fact]
    public void Persistent_IsRefusedOutsideAGameWorld()
    {
        var edit = new Scene(SceneMode.Edit);
        GameObject go = CreateGameObject();
        edit.Add(go);

        Assert.Throws<InvalidOperationException>(() => go.Persistent = true);
        edit.Dispose();
    }

    [Fact]
    public void Shutdown_DestroysPersistentObjects()
    {
        Scene main = Scene.Main;
        GameObject keeper = main.Create("Keeper");
        keeper.Persistent = true;

        Scene.Shutdown();

        // No frame follows a shutdown, so nothing would drain a destroy queue: teardown is immediate.
        Assert.True(keeper.IsDisposed);
        Assert.True(main.IsDisposed);
    }

    // ---- The ambient world ----

    private sealed class ActiveProbe : Component
    {
        public Scene? AtEnable, AtStart, AtDispose;
        public override void OnEnable() => AtEnable = Scene.Active;
        public override void Start() => AtStart = Scene.Active;
        protected override void OnDispose() { AtDispose = Scene.Active; base.OnDispose(); }
    }

    // Code in one scene enabling an object in another runs that object's callbacks in its own scene.
    [Fact]
    public void Active_IsTheComponentsScene_WhenAnotherScenesCodeEnablesIt()
    {
        Scene a = CreateScene(enable: true);
        Scene b = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        ActiveProbe probe = go.AddComponent<ActiveProbe>();

        using (a.Enter())
            b.Add(go);

        Assert.Same(b, probe.AtEnable);
    }

    [Fact]
    public async Task Active_FlowsThroughAwait_AndScopesNest()
    {
        Scene a = CreateScene(enable: true);
        Scene b = CreateScene(enable: true);

        Scene? afterAwait;
        using (a.Enter())
        {
            using (b.Enter())
            {
                afterAwait = await AfterYield();
                Assert.Same(b, Scene.Active);
            }
            Assert.Same(a, Scene.Active);
        }

        Assert.Same(b, afterAwait);

        static async Task<Scene> AfterYield()
        {
            await Task.Delay(1).ConfigureAwait(false);
            return Scene.Active;
        }
    }

    // A scene stays Active for its own teardown, and code still holding it afterwards gets a clear error.
    [Fact]
    public void Active_IsTheSceneDuringItsTeardown_AndThrowsOnceItIsDestroyed()
    {
        Scene scene = CreateScene(enable: true);
        GameObject go = CreateGameObject();
        ActiveProbe probe = go.AddComponent<ActiveProbe>();
        scene.Add(go);

        using (scene.Enter())
        {
            scene.Dispose();
            Assert.Throws<ObjectDisposedException>(() => Scene.Active);
        }

        Assert.Same(scene, probe.AtDispose);
    }

    [Fact]
    public void CameraMain_IsTheActiveScenesCamera_AndANewCameraIsMainAtOnce()
    {
        Scene a = CreateScene(enable: true);
        Scene b = CreateScene(enable: true);
        GameObject camA = CreateGameObject("CamA");
        Camera cameraA = camA.AddComponent<Camera>();
        a.Add(camA);

        using (b.Enter())
        {
            Assert.True(ReferenceEquals(Camera.Main, null));
            GameObject camB = CreateGameObject("CamB");
            Camera cameraB = camB.AddComponent<Camera>();
            b.Add(camB);
            Assert.Same(cameraB, Camera.Main);
        }
        using (a.Enter())
            Assert.Same(cameraA, Camera.Main);
    }

    [Fact]
    public void DebugDraws_LandInTheActiveScene()
    {
        Scene a = CreateScene(enable: true);
        Scene b = CreateScene(enable: true);
        bool wasEditor = Application.IsEditor;
        Application.IsEditor = true;
        try
        {
            using (b.Enter())
                Debug.DrawLine(Vector.Float3.Zero, Vector.Float3.One, System.Drawing.Color.Red);

            Assert.True(a.Gizmos.IsEmpty);
            Assert.False(b.Gizmos.IsEmpty);
            Debug.ClearGizmos();
            Assert.True(b.Gizmos.IsEmpty);
        }
        finally
        {
            Application.IsEditor = wasEditor;
        }
    }

    [Fact]
    public void DebugDraws_AreDroppedInABuiltGame()
    {
        Scene scene = CreateScene(enable: true);
        bool wasEditor = Application.IsEditor;
        Application.IsEditor = false;
        try
        {
            using (scene.Enter())
            {
                Debug.DrawLine(Vector.Float3.Zero, Vector.Float3.One, System.Drawing.Color.Red);
                Debug.DrawWireSphere(Vector.Float3.Zero, 1f, System.Drawing.Color.Red);
            }
            Assert.True(scene.Gizmos.IsEmpty);
        }
        finally
        {
            Application.IsEditor = wasEditor;
        }
    }

    // ---- Teardown ----

    private sealed class TeardownLog : Component
    {
        public static readonly List<string> Events = [];
        public string Label = "";
        public bool ThrowOnDispose;
        public override void OnDisable() => Events.Add($"disable {Label}");
        public override void OnRemovedFromScene() => Events.Add($"removed {Label}");
        protected override void OnDispose()
        {
            Events.Add($"dispose {Label}");
            base.OnDispose();
            if (ThrowOnDispose) throw new InvalidOperationException("teardown test");
        }
    }

    // A scene tears down in three passes, each object guarded, so one throwing OnDispose leaves the rest torn down.
    [Fact]
    public void Teardown_RunsThreePasses_AndContinuesPastAThrowingOnDispose()
    {
        TeardownLog.Events.Clear();
        Scene scene = CreateScene(enable: true);
        GameObject a = CreateGameObject("A");
        TeardownLog first = a.AddComponent<TeardownLog>();
        first.Label = "A";
        first.ThrowOnDispose = true;
        GameObject b = CreateGameObject("B");
        TeardownLog second = b.AddComponent<TeardownLog>();
        second.Label = "B";
        scene.Add(a);
        scene.Add(b);

        scene.Dispose();

        Assert.True(a.IsDisposed && b.IsDisposed && first.IsDisposed && second.IsDisposed);
        int lastDisable = Math.Max(TeardownLog.Events.IndexOf("disable A"), TeardownLog.Events.IndexOf("disable B"));
        int firstRemoved = Math.Min(TeardownLog.Events.IndexOf("removed A"), TeardownLog.Events.IndexOf("removed B"));
        int lastRemoved = Math.Max(TeardownLog.Events.IndexOf("removed A"), TeardownLog.Events.IndexOf("removed B"));
        int firstDispose = Math.Min(TeardownLog.Events.IndexOf("dispose A"), TeardownLog.Events.IndexOf("dispose B"));
        Assert.True(lastDisable >= 0 && lastDisable < firstRemoved && lastRemoved < firstDispose, string.Join(", ", TeardownLog.Events));
    }

    // Each world keeps its own registries, and a dormant world's are empty.
    [Fact]
    public void Registries_ArePerWorld_AndEmptyWhileDormant()
    {
        Scene first = CreateScene(enable: true);
        Scene second = CreateScene(enable: true);
        WindZone zone = first.Create("Wind").AddComponent<WindZone>();
        Volume volume = first.Create("Volume").AddComponent<Volume>();
        Camera camera = second.Create("Camera").AddComponent<Camera>();

        Assert.Equal([zone], first.WindZones);
        Assert.Empty(second.WindZones);
        Assert.Equal([volume], first.Volumes);
        Assert.Empty(second.Volumes);
        Assert.Same(camera, second.MainCamera);
        Assert.Null(first.MainCamera);

        first.Deactivate();
        Assert.Empty(first.WindZones);
        Assert.Empty(first.Volumes);

        first.Activate();
        Assert.Equal([zone], first.WindZones);
    }

    // A component's Scene is its world, and reading it with none throws instead of handing back null.
    [Fact]
    public void ComponentScene_IsItsWorld_AndThrowsWhileDetached()
    {
        GameObject go = CreateGameObject("Loose");
        TickCounter comp = go.AddComponent<TickCounter>();

        Assert.False(comp.IsInWorld);
        Assert.Throws<InvalidOperationException>(() => comp.Scene);

        Scene world = CreateScene(enable: true);
        go.MoveTo(world);

        Assert.True(comp.IsInWorld);
        Assert.Same(world, comp.Scene);
    }

    private sealed class SectionWatcher : Component
    {
        public readonly List<(SceneSection? from, SceneSection? to)> Changes = [];
        public override void OnSectionChanged(SceneSection previous) => Changes.Add((previous, GameObject.Section));
    }

    [Fact]
    public void MovingToAnotherSection_TellsEveryComponentInTheTree()
    {
        Scene world = CreateScene(enable: true);
        SceneSection start = world.ActiveSection;
        SceneSection other = world.CreateSection("Other");
        GameObject root = world.Create("Root");
        SectionWatcher onRoot = root.AddComponent<SectionWatcher>();
        SectionWatcher onChild = world.Create("Child", root).AddComponent<SectionWatcher>();

        root.MoveTo(other);

        Assert.Equal([(start, other)], onRoot.Changes);
        Assert.Equal([(start, other)], onChild.Changes);
    }

    [Fact]
    public void ParentingIntoAnotherSection_TellsTheMovedTree()
    {
        Scene world = CreateScene(enable: true);
        SceneSection start = world.ActiveSection;
        SceneSection other = world.CreateSection("Other");
        SectionWatcher mover = world.Create("Mover").AddComponent<SectionWatcher>();
        GameObject anchor = world.Create(other, "Anchor");
        SectionWatcher stays = anchor.AddComponent<SectionWatcher>();

        mover.GameObject.SetParent(anchor);
        mover.GameObject.SetParent(null);
        mover.GameObject.SetParent(anchor);

        Assert.Equal([(start, other)], mover.Changes);
        Assert.Empty(stays.Changes);
    }

    [Fact]
    public void MovingWithinTheSameSection_OrToAnotherWorld_DoesNotReportASectionChange()
    {
        Scene world = CreateScene(enable: true);
        GameObject parent = world.Create("Parent");
        SectionWatcher mover = world.Create("Mover").AddComponent<SectionWatcher>();

        mover.GameObject.SetParent(parent);
        parent.MoveTo(world.ActiveSection);
        parent.MoveTo(CreateScene(enable: true));

        Assert.Empty(mover.Changes);
    }
}
