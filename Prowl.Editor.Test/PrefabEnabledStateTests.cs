// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Prefabs;
using Prowl.Runtime;
using Prowl.Vector;
using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Counts the gameplay enables and disables it gets in an edit world.</summary>
[ExecuteAlways]
public abstract class CounterComp : Component
{
    [SerializeIgnore] public int Enables, Disables;

    public override void OnEnable() => Enables++;
    public override void OnDisable() => Disables++;
}

/// <summary>A counter the prefab starts with, with a field to override.</summary>
public sealed class EnableCounterComp : CounterComp
{
    public int Speed;
}

/// <summary>A second counter type, for a component the prefab gains after the instance was placed.</summary>
public sealed class AddedCounterComp : CounterComp { }

/// <summary>Captures the name, position and override state visible when OnEnable runs.</summary>
public sealed class ObservedPlacementComp : CounterComp
{
    [SerializeIgnore] public string NameOnEnable = "";
    [SerializeIgnore] public Float3 PositionOnEnable;
    [SerializeIgnore] public bool HadOverridesOnEnable;

    public override void OnEnable()
    {
        base.OnEnable();
        NameOnEnable = GameObject.Name;
        PositionOnEnable = Transform.LocalPosition;
        HadOverridesOnEnable = GameObject.HasPrefabOverrides;
    }
}

public partial class PrefabTests
{
    #region Enabled state

    [Fact]
    public void Refresh_DisabledInstanceRoot_RunsNoTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>();
        root.AddComponent<WindZone>();
        Guid g = CreatePrefabAsset(root, "EnabledRoot.prefab");

        GameObject instance = Inst(g);
        instance.Enabled = false;
        PrefabUtility.RecordGameObjectOverrides(instance);
        SetSceneCurrent(instance);
        EnableCounterComp counter = Assert.IsType<EnableCounterComp>(instance.GetComponent<EnableCounterComp>());

        PrefabUtility.RefreshAllInstances(g);

        GameObject refreshed = EditorSceneManager.EditedWorld.Roots.First();
        Assert.Same(instance, refreshed);
        Assert.False(refreshed.EnabledInHierarchy);
        Assert.DoesNotContain(Assert.IsType<WindZone>(refreshed.GetComponent<WindZone>()), EditorSceneManager.EditedWorld.WindZones);
        Assert.Equal((0, 0), (counter.Enables, counter.Disables));
    }

    [Fact]
    public void Refresh_DisabledComponentOverride_RunsNoTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>();
        Guid g = CreatePrefabAsset(root, "EnabledComp.prefab");

        GameObject instance = Inst(g);
        EnableCounterComp counter = Assert.IsType<EnableCounterComp>(instance.GetComponent<EnableCounterComp>());
        counter.Enabled = false;
        PrefabUtility.RecordComponentOverrides(instance, counter);
        SetSceneCurrent(instance);

        PrefabUtility.RefreshAllInstances(g);

        Assert.Same(counter, EditorSceneManager.EditedWorld.Roots.First().GetComponent<EnableCounterComp>());
        Assert.False(counter.EnabledInHierarchy);
        Assert.Equal((0, 0), (counter.Enables, counter.Disables));
    }

    [Fact]
    public void Refresh_ComponentAddedToADisabledInstance_RunsNoTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>();
        Guid g = CreatePrefabAsset(root, "EnabledAdded.prefab");

        GameObject instance = Inst(g);
        instance.Enabled = false;
        PrefabUtility.RecordGameObjectOverrides(instance);
        SetSceneCurrent(instance);
        EditPrefabSource(g, "EnabledAdded.prefab", s => s.AddComponent<AddedCounterComp>());

        PrefabUtility.RefreshAllInstances(g);

        AddedCounterComp added = Assert.IsType<AddedCounterComp>(EditorSceneManager.EditedWorld.Roots.First().GetComponent<AddedCounterComp>());
        Assert.False(added.EnabledInHierarchy);
        Assert.Equal((0, 0), (added.Enables, added.Disables));
    }

    [Fact]
    public void Refresh_DisabledComponentAddedByThePrefab_RunsNoTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>();
        Guid g = CreatePrefabAsset(root, "EnabledAddedOff.prefab");

        GameObject instance = Inst(g);
        SetSceneCurrent(instance);
        EditPrefabSource(g, "EnabledAddedOff.prefab", s => s.AddComponent<AddedCounterComp>().Enabled = false);

        PrefabUtility.RefreshAllInstances(g);

        AddedCounterComp added = Assert.IsType<AddedCounterComp>(EditorSceneManager.EditedWorld.Roots.First().GetComponent<AddedCounterComp>());
        Assert.False(added.Enabled);
        Assert.False(added.EnabledInHierarchy);
        Assert.Equal((0, 0), (added.Enables, added.Disables));
    }

    [Fact]
    public void Refresh_FieldOverrideOnAComponentThePrefabTurnsOn_UnderARootItTurnsOff_KeepsTheOverrideAndRunsNoTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>().Enabled = false;
        Guid g = CreatePrefabAsset(root, "EnabledField.prefab");

        GameObject instance = Inst(g);
        EnableCounterComp counter = Assert.IsType<EnableCounterComp>(instance.GetComponent<EnableCounterComp>());
        counter.Speed = 5;
        PrefabUtility.RecordComponentOverrides(instance, counter);
        SetSceneCurrent(instance);
        EditPrefabSource(g, "EnabledField.prefab", s =>
        {
            s.Enabled = false;
            Assert.IsType<EnableCounterComp>(s.GetComponent<EnableCounterComp>()).Enabled = true;
        });

        PrefabUtility.RefreshAllInstances(g);

        Assert.Same(counter, instance.GetComponent<EnableCounterComp>());
        Assert.Equal(5, counter.Speed);
        Assert.False(counter.EnabledInHierarchy);
        Assert.Equal((0, 0), (counter.Enables, counter.Disables));
    }

    [Fact]
    public void Refresh_ChildEnabledOverride_WithADisabledComponentOverride_RunsNoTransitions()
    {
        var root = new GameObject("Root");
        var child = new GameObject("Child");
        child.AddComponent<EnableCounterComp>();
        child.SetParent(root);
        child.Enabled = false;
        Guid g = CreatePrefabAsset(root, "EnabledChild.prefab");

        GameObject instance = Inst(g);
        GameObject instanceChild = instance.Children[0];
        EnableCounterComp counter = Assert.IsType<EnableCounterComp>(instanceChild.GetComponent<EnableCounterComp>());
        instanceChild.Enabled = true;
        PrefabUtility.RecordGameObjectOverrides(instanceChild);
        counter.Enabled = false;
        PrefabUtility.RecordComponentOverrides(instanceChild, counter);
        SetSceneCurrent(instance);

        PrefabUtility.RefreshAllInstances(g);

        Assert.True(instanceChild.EnabledInHierarchy);
        Assert.False(counter.EnabledInHierarchy);
        Assert.Equal((0, 0), (counter.Enables, counter.Disables));
    }

    [Fact]
    public void ResetComponentToDefaults_OnADisabledComponent_RunsItsEnable()
    {
        var go = new GameObject("Holder");
        WindZone zone = go.AddComponent<WindZone>();
        EnableCounterComp counter = go.AddComponent<EnableCounterComp>();
        zone.Enabled = false;
        counter.Enabled = false;
        SetSceneCurrent(go);

        PrefabUtility.ResetComponentToDefaults(go, zone);
        PrefabUtility.ResetComponentToDefaults(go, counter);

        Assert.True(zone.EnabledInHierarchy);
        Assert.Contains(zone, EditorSceneManager.EditedWorld.WindZones);
        Assert.True(counter.EnabledInHierarchy);
        Assert.Equal(1, counter.Enables);
    }

    [Fact]
    public void ResetComponentToDefaults_OnDisabledGameObject_RunsNoEnable()
    {
        var go = new GameObject("Holder");
        WindZone zone = go.AddComponent<WindZone>();
        EnableCounterComp counter = go.AddComponent<EnableCounterComp>();
        go.Enabled = false;
        zone.Enabled = false;
        counter.Enabled = false;
        SetSceneCurrent(go);

        PrefabUtility.ResetComponentToDefaults(go, zone);
        PrefabUtility.ResetComponentToDefaults(go, counter);

        Assert.True(zone.Enabled);
        Assert.False(zone.EnabledInHierarchy);
        Assert.DoesNotContain(zone, EditorSceneManager.EditedWorld.WindZones);
        Assert.True(counter.Enabled);
        Assert.False(counter.EnabledInHierarchy);
        Assert.Equal(0, counter.Enables);
    }

    [Fact]
    public void RevertOverrides_DisabledMovedInstance_EnablesAfterRestoringPlacement()
    {
        var root = new GameObject("PrefabRoot");
        root.AddComponent<ObservedPlacementComp>();
        root.AddComponent<WindZone>();
        Guid g = CreatePrefabAsset(root, "RevertPlacement.prefab");

        GameObject instance = Inst(g);
        instance.Name = "Hero_1";
        instance.Transform.LocalPosition = new Float3(10, 20, 30);
        instance.Enabled = false;
        PrefabUtility.RecordGameObjectOverrides(instance);
        SetSceneCurrent(instance);
        ObservedPlacementComp observer = Assert.IsType<ObservedPlacementComp>(instance.GetComponent<ObservedPlacementComp>());
        WindZone zone = Assert.IsType<WindZone>(instance.GetComponent<WindZone>());

        PrefabUtility.RevertOverrides(instance);

        Assert.True(instance.EnabledInHierarchy);
        Assert.Equal((1, 0), (observer.Enables, observer.Disables));
        Assert.Equal("Hero_1", observer.NameOnEnable);
        Assert.Equal(new Float3(10, 20, 30), observer.PositionOnEnable);
        Assert.False(observer.HadOverridesOnEnable);
        Assert.Contains(zone, EditorSceneManager.EditedWorld.WindZones);
    }

    [Fact]
    public void Refresh_PrefabTogglingAndAddingEnabledComponents_RunsRealTransitions()
    {
        var root = new GameObject("Root");
        root.AddComponent<EnableCounterComp>();
        root.AddComponent<WindZone>();
        Guid g = CreatePrefabAsset(root, "RealTransitions.prefab");

        GameObject instance = Inst(g);
        SetSceneCurrent(instance);
        EnableCounterComp counter = Assert.IsType<EnableCounterComp>(instance.GetComponent<EnableCounterComp>());
        WindZone zone = Assert.IsType<WindZone>(instance.GetComponent<WindZone>());
        int initialEnables = counter.Enables;

        EditPrefabSource(g, "RealTransitions.prefab", s =>
        {
            Assert.IsType<EnableCounterComp>(s.GetComponent<EnableCounterComp>()).Enabled = false;
            Assert.IsType<WindZone>(s.GetComponent<WindZone>()).Enabled = false;
        });
        PrefabUtility.RefreshAllInstances(g);

        Assert.False(counter.EnabledInHierarchy);
        Assert.Equal((initialEnables, 1), (counter.Enables, counter.Disables));
        Assert.DoesNotContain(zone, EditorSceneManager.EditedWorld.WindZones);

        EditPrefabSource(g, "RealTransitions.prefab", s =>
        {
            Assert.IsType<EnableCounterComp>(s.GetComponent<EnableCounterComp>()).Enabled = true;
            Assert.IsType<WindZone>(s.GetComponent<WindZone>()).Enabled = true;
            s.AddComponent<AddedCounterComp>();
        });
        PrefabUtility.RefreshAllInstances(g);

        AddedCounterComp added = Assert.IsType<AddedCounterComp>(instance.GetComponent<AddedCounterComp>());
        Assert.True(counter.EnabledInHierarchy);
        Assert.Equal((initialEnables + 1, 1), (counter.Enables, counter.Disables));
        Assert.Contains(zone, EditorSceneManager.EditedWorld.WindZones);
        Assert.True(added.EnabledInHierarchy);
        Assert.Equal((1, 0), (added.Enables, added.Disables));
    }

    #endregion
}
