// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

public class GameObjectCloneTests : RuntimeTestBase
{
    private class Marker : Component
    {
        public int Number;
        public string Text = "";
        public GameObject? TargetObject;
        public Marker? TargetComponent;
        public Material? Material;
        public List<GameObject> Many = [];
    }

    private sealed class Required : Component { }

    [RequireComponent(typeof(Required))]
    private sealed class Requires : Component { public int Value; }

    private sealed class Toggles : Component
    {
        [Echo.SerializeIgnore] public int Enables, Disables, Starts;
        public override void OnEnable() => Enables++;
        public override void OnDisable() => Disables++;
        public override void Start() => Starts++;
    }

    private static GameObject Build(string name, out Marker marker)
    {
        var go = new GameObject(name);
        marker = go.AddComponent<Marker>();
        return go;
    }

    #region Structure

    [Fact]
    public void Clone_CopiesComponentsAndValues()
    {
        GameObject source = Build("root", out Marker marker);
        marker.Number = 7;
        marker.Text = "hello";

        GameObject clone = ObjectCopy.Clone(source);

        Assert.NotSame(source, clone);
        Assert.Equal("root", clone.Name);

        Marker? cloned = clone.GetComponent<Marker>();
        Assert.NotNull(cloned);
        Assert.NotSame(marker, cloned);
        Assert.Equal(7, cloned!.Number);
        Assert.Equal("hello", cloned.Text);
    }

    [Fact]
    public void Clone_ComponentPointsAtItsOwnGameObject()
    {
        GameObject source = Build("root", out _);

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Same(clone, clone.GetComponent<Marker>()!.GameObject);
    }

    [Fact]
    public void Clone_CopiesChildren()
    {
        GameObject source = Build("root", out _);
        GameObject child = Build("child", out Marker childMarker);
        childMarker.Number = 3;
        child.SetParent(source);

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Single(clone.Children);
        Assert.NotSame(child, clone.Children[0]);
        Assert.Equal("child", clone.Children[0].Name);
        Assert.Same(clone, clone.Children[0].Parent);
        Assert.Equal(3, clone.Children[0].GetComponent<Marker>()!.Number);
    }

    [Fact]
    public void Clone_CopiesDeepHierarchy()
    {
        GameObject root = Build("root", out _);
        GameObject middle = Build("middle", out _);
        GameObject leaf = Build("leaf", out Marker leafMarker);
        leafMarker.Number = 9;
        middle.SetParent(root);
        leaf.SetParent(middle);

        GameObject clone = ObjectCopy.Clone(root);

        Assert.Equal(9, clone.Children[0].Children[0].GetComponent<Marker>()!.Number);
        Assert.Equal("leaf", clone.Children[0].Children[0].Name);
    }

    [Fact]
    public void Clone_CopiesTransform()
    {
        GameObject source = Build("root", out _);
        source.Transform.LocalPosition = new Float3(1, 2, 3);
        source.Transform.LocalScale = new Float3(2, 2, 2);

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Equal(new Float3(1, 2, 3), clone.Transform.LocalPosition);
        Assert.Equal(new Float3(2, 2, 2), clone.Transform.LocalScale);
        Assert.NotSame(source.Transform, clone.Transform);
        Assert.Same(clone, clone.Transform.GameObject);
    }

    [Fact]
    public void Clone_CopiesTagLayerAndEnabled()
    {
        GameObject source = Build("root", out _);
        source.LayerIndex = 3;
        source.TagIndex = 2;
        source.Enabled = false;
        source.IsStatic = true;

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Equal(3, clone.LayerIndex);
        Assert.Equal(2, clone.TagIndex);
        Assert.False(clone.Enabled);
        Assert.True(clone.IsStatic);
    }

    [Fact]
    public void Clone_MultipleComponentsOfTheSameType()
    {
        var source = new GameObject("root");
        source.AddComponent<Marker>().Number = 1;
        source.AddComponent<Marker>().Number = 2;

        GameObject clone = ObjectCopy.Clone(source);

        List<Marker> markers = [.. clone.GetComponents<Marker>()];
        Assert.Equal(2, markers.Count);
        Assert.Equal(1, markers[0].Number);
        Assert.Equal(2, markers[1].Number);
    }

    #endregion

    #region Identity

    [Fact]
    public void Clone_GetsItsOwnIdentifiers()
    {
        GameObject source = Build("root", out Marker marker);

        GameObject clone = ObjectCopy.Clone(source);

        Assert.NotEqual(source.Identifier, clone.Identifier);
        Assert.NotEqual(source.InstanceID, clone.InstanceID);
        Assert.NotEqual(marker.Identifier, clone.GetComponent<Marker>()!.Identifier);
    }

    [Fact]
    public void AClonedAsset_IsARuntimeAsset()
    {
        var source = new Material { Name = "Rock" };
        source.SetIdentity(Guid.NewGuid(), "Rock.mat");

        Material clone = ObjectCopy.Clone(source);

        Assert.Equal(Guid.Empty, clone.AssetID);
        Assert.Equal(string.Empty, clone.AssetPath);
        Assert.True(clone.IsLoaded);
    }

    #endregion

    #region References

    [Fact]
    public void Clone_ReferenceIntoTheTreePointsAtTheCopy()
    {
        GameObject source = Build("root", out Marker marker);
        GameObject child = Build("child", out Marker childMarker);
        child.SetParent(source);

        marker.TargetObject = child;
        marker.TargetComponent = childMarker;

        GameObject clone = ObjectCopy.Clone(source);
        Marker cloned = clone.GetComponent<Marker>()!;

        Assert.Same(clone.Children[0], cloned.TargetObject);
        Assert.Same(clone.Children[0].GetComponent<Marker>(), cloned.TargetComponent);
    }

    [Fact]
    public void Clone_ReferenceOutsideTheTreeIsShared()
    {
        GameObject outsider = Build("outsider", out Marker outsiderMarker);
        GameObject source = Build("root", out Marker marker);
        marker.TargetObject = outsider;
        marker.TargetComponent = outsiderMarker;

        GameObject clone = ObjectCopy.Clone(source);
        Marker cloned = clone.GetComponent<Marker>()!;

        Assert.Same(outsider, cloned.TargetObject);
        Assert.Same(outsiderMarker, cloned.TargetComponent);
    }

    [Fact]
    public void Clone_ReferenceToItsOwnRootPointsAtTheCopy()
    {
        GameObject source = Build("root", out Marker marker);
        marker.TargetObject = source;

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Same(clone, clone.GetComponent<Marker>()!.TargetObject);
    }

    [Fact]
    public void Clone_ListOfReferencesIsRemapped()
    {
        GameObject source = Build("root", out Marker marker);
        GameObject a = Build("a", out _);
        GameObject b = Build("b", out _);
        a.SetParent(source);
        b.SetParent(source);
        marker.Many.Add(a);
        marker.Many.Add(b);

        GameObject clone = ObjectCopy.Clone(source);
        Marker cloned = clone.GetComponent<Marker>()!;

        Assert.Equal(2, cloned.Many.Count);
        Assert.Same(clone.Children[0], cloned.Many[0]);
        Assert.Same(clone.Children[1], cloned.Many[1]);
    }

    [Fact]
    public void Clone_AssetReferencesAreShared()
    {
        var material = new Material { Name = "mat" };
        GameObject source = Build("root", out Marker marker);
        marker.Material = material;

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Same(material, clone.GetComponent<Marker>()!.Material);
    }

    #endregion

    #region Independence

    [Fact]
    public void Clone_IsDetachedFromAnyScene()
    {
        Scene scene = CreateScene();
        GameObject source = Build("root", out _);
        scene.Add(source);

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Null(clone.Scene);
        Assert.Null(clone.Parent);
    }

    #endregion

    #region CopyTo

    [Fact]
    public void CopyTo_KeepsTheTargetObjectsAndTheirComponents()
    {
        GameObject source = Build("source", out Marker sourceMarker);
        sourceMarker.Number = 5;

        GameObject target = Build("target", out Marker targetMarker);

        ObjectCopy.CopyTo(source, target);

        Assert.Same(targetMarker, target.GetComponent<Marker>());
        Assert.Equal(5, targetMarker.Number);
        Assert.Equal("source", target.Name);
    }

    [Fact]
    public void CopyTo_KeepsTheTargetsIdentity()
    {
        GameObject source = Build("source", out _);
        GameObject target = Build("target", out Marker targetMarker);

        Guid objectId = target.Identifier;
        Guid componentId = targetMarker.Identifier;

        ObjectCopy.CopyTo(source, target);

        Assert.Equal(objectId, target.Identifier);
        Assert.Equal(componentId, targetMarker.Identifier);
    }

    [Fact]
    public void CopyTo_AddsWhatTheTargetLacks()
    {
        GameObject source = Build("source", out _);
        GameObject sourceChild = Build("child", out _);
        sourceChild.SetParent(source);

        var target = new GameObject("target");

        ObjectCopy.CopyTo(source, target);

        Assert.NotNull(target.GetComponent<Marker>());
        Assert.Single(target.Children);
        Assert.Equal("child", target.Children[0].Name);
        Assert.Same(target, target.Children[0].Parent);
    }

    [Fact]
    public void CopyTo_SeededPairsAreUsed()
    {
        GameObject source = Build("source", out Marker sourceMarker);
        GameObject sourceChild = Build("child", out _);
        sourceChild.SetParent(source);

        GameObject target = Build("target", out Marker targetMarker);
        GameObject targetChild = Build("existing", out _);
        targetChild.SetParent(target);

        var context = new CopyMap();
        context.Fill(sourceChild, targetChild);
        context.Fill(sourceMarker, targetMarker);

        ObjectCopy.CopyTo(source, target, context);

        Assert.Same(targetChild, target.Children[0]);
        Assert.Same(targetMarker, target.GetComponent<Marker>());
        Assert.Equal("child", targetChild.Name);
    }

    [Fact]
    public void CopyTo_ReferencesLandOnTheTargetsObjects()
    {
        GameObject source = Build("source", out Marker sourceMarker);
        GameObject sourceChild = Build("child", out _);
        sourceChild.SetParent(source);
        sourceMarker.TargetObject = sourceChild;

        GameObject target = Build("target", out _);
        GameObject targetChild = Build("existing", out _);
        targetChild.SetParent(target);

        ObjectCopy.CopyTo(source, target);

        Assert.Same(targetChild, target.GetComponent<Marker>()!.TargetObject);
    }

    [Fact]
    public void CopyTo_FillsAMissingScript_RatherThanAddingAnother()
    {
        var holder = new GameObject("holder");
        holder.AddComponent<Marker>().Number = 3;
        Echo.EchoObject echo = Echo.Serializer.Serialize(typeof(object), holder);
        echo["Components"][0]["$type"] = new Echo.EchoObject("Gone.Script, Gone");
        GameObject source = Echo.Serializer.Deserialize<GameObject>(echo)!;
        GameObject target = ObjectCopy.Clone(source);

        ObjectCopy.CopyTo(source, target);
        ObjectCopy.CopyTo(source, target);

        Assert.Single(target.GetComponents<Component>());
        Assert.IsType<MissingComponent>(target.GetComponents<Component>().Single());
    }

    [Fact]
    public void CopyTo_LeavesTheTargetInItsScene()
    {
        Scene scene = CreateScene();
        GameObject source = Build("source", out _);
        GameObject target = Build("target", out _);
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.Same(scene, target.Scene);
    }

    private static GameObject BuildToggled(string name, bool enabled, out Toggles toggles, out WindZone zone)
    {
        var go = new GameObject(name);
        toggles = go.AddComponent<Toggles>();
        zone = go.AddComponent<WindZone>();
        toggles.Enabled = enabled;
        zone.Enabled = enabled;
        return go;
    }

    [Fact]
    public void CopyTo_DisablingAComponent_RunsItsDisable()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", false, out _, out _);
        GameObject target = BuildToggled("target", true, out Toggles toggles, out WindZone zone);
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.False(toggles.EnabledInHierarchy);
        Assert.Equal(1, toggles.Disables);
        Assert.DoesNotContain(zone, scene.WindZones);
    }

    [Fact]
    public void CopyTo_EnablingAComponent_RunsItsEnable()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        GameObject target = BuildToggled("target", false, out Toggles toggles, out WindZone zone);
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.True(toggles.EnabledInHierarchy);
        Assert.Equal(1, toggles.Enables);
        Assert.Contains(zone, scene.WindZones);
    }

    [Fact]
    public void CopyTo_DisablingTheGameObject_DisablesItsComponentsAndChildren()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        BuildToggled("child", true, out _, out _).SetParent(source);
        source.Enabled = false;
        GameObject target = BuildToggled("target", true, out Toggles toggles, out WindZone zone);
        GameObject targetChild = BuildToggled("child", true, out Toggles childToggles, out WindZone childZone);
        targetChild.SetParent(target);
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.False(target.EnabledInHierarchy);
        Assert.False(targetChild.EnabledInHierarchy);
        Assert.Equal(1, toggles.Disables);
        Assert.Equal(1, childToggles.Disables);
        Assert.DoesNotContain(zone, scene.WindZones);
        Assert.DoesNotContain(childZone, scene.WindZones);
    }

    [Fact]
    public void CopyTo_UnderADisabledParent_StaysDisabledInHierarchy()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        BuildToggled("child", true, out _, out _).SetParent(source);
        var parent = new GameObject("parent");
        GameObject target = BuildToggled("target", true, out Toggles toggles, out WindZone zone);
        target.SetParent(parent);
        parent.Enabled = false;
        scene.Add(parent);

        ObjectCopy.CopyTo(source, target);

        Assert.False(target.EnabledInHierarchy);
        Assert.False(toggles.EnabledInHierarchy);
        Assert.Equal(0, toggles.Enables);
        Assert.DoesNotContain(zone, scene.WindZones);

        // The copy adds the child outside the scene, and adding it must not enable it under the disabled parent
        GameObject addedChild = target.Children.Single();
        Toggles addedToggles = Assert.IsType<Toggles>(addedChild.GetComponent<Toggles>());
        Assert.False(addedChild.EnabledInHierarchy);
        Assert.False(addedToggles.EnabledInHierarchy);
        scene.Add(addedChild);
        Assert.Equal(0, addedToggles.Enables);
        Assert.DoesNotContain(Assert.IsType<WindZone>(addedChild.GetComponent<WindZone>()), scene.WindZones);
    }

    [Fact]
    public void CopyTo_AddingAComponentUnderADisabledParent_RunsNoEnable()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        var parent = new GameObject("parent");
        var target = new GameObject("target");
        target.SetParent(parent);
        parent.Enabled = false;
        scene.Add(parent);

        ObjectCopy.CopyTo(source, target);

        Toggles added = Assert.IsType<Toggles>(target.GetComponent<Toggles>());
        Assert.False(added.EnabledInHierarchy);
        Assert.Equal(0, added.Enables);
        Assert.DoesNotContain(Assert.IsType<WindZone>(target.GetComponent<WindZone>()), scene.WindZones);
    }

    [Fact]
    public void CopyTo_AddingAComponentToAnObjectItDisables_RunsNoTransitions()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        source.Enabled = false;
        var target = new GameObject("target");
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Toggles added = Assert.IsType<Toggles>(target.GetComponent<Toggles>());
        Assert.False(added.EnabledInHierarchy);
        Assert.Equal((0, 0), (added.Enables, added.Disables));
    }

    [Fact]
    public void CopyTo_UnchangedEnabledState_RunsNoTransitions()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        BuildToggled("child", false, out _, out _).SetParent(source);
        GameObject target = BuildToggled("target", true, out Toggles toggles, out WindZone zone);
        GameObject targetChild = BuildToggled("child", false, out Toggles childToggles, out _);
        targetChild.SetParent(target);
        scene.Add(target);
        int enables = toggles.Enables;

        ObjectCopy.CopyTo(source, target);

        Assert.Equal((enables, 0), (toggles.Enables, toggles.Disables));
        Assert.Equal((0, 0), (childToggles.Enables, childToggles.Disables));
        Assert.Contains(zone, scene.WindZones);
    }

    [Fact]
    public void CopyTo_DetachedTarget_TakesTheSourcesEnabledState()
    {
        GameObject source = BuildToggled("source", false, out _, out _);
        GameObject target = BuildToggled("target", true, out Toggles toggles, out _);

        ObjectCopy.CopyTo(source, target);

        Assert.False(toggles.Enabled);
        Assert.False(toggles.EnabledInHierarchy);
        Assert.Equal(0, toggles.Disables);
    }

    [Fact]
    public void CopyTo_EnablingTheGameObject_EnablesItsComponentsAndChildren()
    {
        Scene scene = CreateScene(enable: true);
        GameObject source = BuildToggled("source", true, out _, out _);
        BuildToggled("child", true, out _, out _).SetParent(source);
        GameObject target = BuildToggled("target", true, out Toggles toggles, out WindZone zone);
        GameObject targetChild = BuildToggled("child", true, out Toggles childToggles, out WindZone childZone);
        targetChild.SetParent(target);
        target.Enabled = false;
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.True(target.EnabledInHierarchy);
        Assert.True(targetChild.EnabledInHierarchy);
        Assert.Equal(1, toggles.Enables);
        Assert.Equal(1, childToggles.Enables);
        Assert.Contains(zone, scene.WindZones);
        Assert.Contains(childZone, scene.WindZones);
    }

    [Fact]
    public void CopyTo_DormantScene_DefersCallbacksUntilActivate()
    {
        Scene scene = CreateScene(enable: false);
        GameObject source = BuildToggled("source", true, out _, out WindZone sourceZone);
        sourceZone.Enabled = false;
        GameObject target = BuildToggled("target", false, out Toggles toggles, out WindZone zone);
        zone.Enabled = true;
        scene.Add(target);

        ObjectCopy.CopyTo(source, target);

        Assert.True(toggles.EnabledInHierarchy);
        Assert.False(zone.EnabledInHierarchy);
        Assert.Equal((0, 0), (toggles.Enables, toggles.Disables));
        Assert.DoesNotContain(zone, scene.WindZones);

        scene.Activate();

        Assert.Equal((1, 0), (toggles.Enables, toggles.Disables));
        Assert.DoesNotContain(zone, scene.WindZones);
    }

    [Fact]
    public void ComponentSerialization_OmitsEnabledInHierarchy_AndPreservesDetachedAndLegacyDeserialize()
    {
        var detached = new Toggles { Enabled = false };
        Echo.EchoObject echo = Echo.Serializer.Serialize(detached);
        Assert.False(echo.TryGet("_enabledInHierarchy", out _));

        Toggles cloned = ObjectCopy.Clone(detached);
        Assert.False(cloned.Enabled);
        Assert.False(cloned.EnabledInHierarchy);

        // Legacy data carrying _enabledInHierarchy must not clobber a live disabled component
        Scene scene = CreateScene(enable: true);
        GameObject go = BuildToggled("go", false, out Toggles live, out _);
        scene.Add(go);
        echo["_enabled"] = new Echo.EchoObject(true);
        echo["_enabledInHierarchy"] = new Echo.EchoObject(true);
        Echo.Serializer.DeserializeInto(echo, live);

        Assert.True(live.Enabled);
        Assert.False(live.EnabledInHierarchy);
    }

    #endregion

    #region Many roots

    [Fact]
    public void CloneAll_ReferencesBetweenRootsLandOnTheCopies()
    {
        GameObject a = Build("a", out Marker markerA);
        GameObject b = Build("b", out Marker markerB);
        markerA.TargetObject = b;
        markerB.TargetObject = a;

        List<GameObject> clones = ObjectCopy.CloneAll([a, b]);

        Assert.Same(clones[1], clones[0].GetComponent<Marker>()!.TargetObject);
        Assert.Same(clones[0], clones[1].GetComponent<Marker>()!.TargetObject);
    }

    #endregion

    #region Transform cache

    [Fact]
    public void CopyTo_RefreshesAStaleWorldTransform()
    {
        var source = new GameObject("s");
        source.Transform.LocalPosition = new Float3(10, 0, 0);

        var target = new GameObject("t");
        target.Transform.LocalPosition = new Float3(1, 2, 3);
        _ = target.Transform.Position;

        ObjectCopy.CopyTo(source, target);

        Assert.Equal(new Float3(10, 0, 0), target.Transform.Position);
    }

    [Fact]
    public void CopyTo_RefreshesAStaleWorldTransformOnChildren()
    {
        var source = new GameObject("s");
        source.Transform.LocalPosition = new Float3(100, 0, 0);
        var sourceChild = new GameObject("sc");
        sourceChild.SetParent(source);
        sourceChild.Transform.LocalPosition = new Float3(5, 0, 0);

        var target = new GameObject("t");
        var targetChild = new GameObject("tc");
        targetChild.SetParent(target);
        _ = targetChild.Transform.Position;

        ObjectCopy.CopyTo(source, target);

        Assert.Equal(new Float3(105, 0, 0), target.Children[0].Transform.Position);
    }

    #endregion

    #region Components and hierarchy

    [Fact]
    public void Clone_DoesNotAddRequiredComponentsAgain()
    {
        var source = new GameObject("s");
        source.AddComponent<Requires>().Value = 4;
        int before = source.GetComponents<Component>().Count();

        GameObject clone = ObjectCopy.Clone(source);

        Assert.Equal(before, clone.GetComponents<Component>().Count());
        Assert.NotNull(clone.GetComponent<Required>());
        Assert.Equal(4, clone.GetComponent<Requires>()!.Value);
    }

    [Fact]
    public void Clone_CopiesTheEnabledState()
    {
        var source = new GameObject("s");
        source.AddComponent<Marker>().Enabled = false;
        source.Enabled = false;

        GameObject clone = ObjectCopy.Clone(source);

        Assert.False(clone.Enabled);
        Assert.False(clone.GetComponent<Marker>()!.Enabled);
    }

    [Fact]
    public void Clone_KeepsSiblingOrder()
    {
        var root = new GameObject("root");
        foreach (string name in new[] { "a", "b", "c", "d" })
            new GameObject(name).SetParent(root);

        GameObject clone = ObjectCopy.Clone(root);

        Assert.Equal("a,b,c,d", string.Join(",", clone.Children.Select(c => c.Name)));
    }

    [Fact]
    public void Clone_OfAChildComesBackDetached()
    {
        var root = new GameObject("root");
        var child = new GameObject("child");
        child.SetParent(root);

        GameObject clone = ObjectCopy.Clone(child);

        Assert.Null(clone.Parent);
        Assert.Single(root.Children);
    }

    [Fact]
    public void Instantiate_RunsTheLifecycleOnTheCopy()
    {
        Scene scene = CreateScene();
        Bind(scene);

        var original = new GameObject("orig");
        original.AddComponent<Toggles>();
        scene.Add(original);
        Tick(scene);

        GameObject? copy = GameObject.Instantiate(original);
        Tick(scene);

        Toggles copied = Assert.IsType<Toggles>(copy?.GetComponent<Toggles>());
        Assert.Equal(1, copied.Enables);
        Assert.Equal(1, copied.Starts);
    }

    [Fact]
    public void Instantiate_IntoAParentPlacesItRelativeToThatParent()
    {
        Scene scene = CreateScene();
        Bind(scene);

        var parent = new GameObject("parent");
        parent.Transform.LocalPosition = new Float3(10, 0, 0);
        scene.Add(parent);

        var original = new GameObject("orig");
        original.Transform.LocalPosition = new Float3(1, 0, 0);
        scene.Add(original);

        GameObject? copy = GameObject.Instantiate(original, parent, worldPositionStays: false);

        Assert.Same(parent, copy!.Parent);
        Assert.NotNull(copy.Scene);
        Assert.Equal(new Float3(11, 0, 0), copy.Transform.Position);
    }

    #endregion
    private sealed class ParentAtEnable : Component
    {
        public GameObject? Seen;
        public SceneSection? Section;
        public override void OnEnable()
        {
            Seen = GameObject.Parent;
            Section = GameObject.Section;
        }
    }

    [Fact]
    public void InstantiateUnderAParent_JoinsTheParentsSection_WithTheParentInOnEnable()
    {
        Scene world = CreateScene(enable: true);
        GameObject player = world.Create("Player");
        player.Persistent = true;
        var weapon = new GameObject("Weapon");
        weapon.AddComponent<ParentAtEnable>();

        GameObject clone = GameObject.Instantiate(weapon, player)!;

        ParentAtEnable probe = clone.GetComponent<ParentAtEnable>()!;
        Assert.Same(player, probe.Seen);
        Assert.Same(world.Persistent, probe.Section);
    }
}
