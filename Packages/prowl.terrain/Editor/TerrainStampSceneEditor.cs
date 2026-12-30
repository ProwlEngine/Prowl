// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>
/// Outlines the selected terrain stamps on the ground, beside the usual transform gizmo, and selects another stamp of the
/// same terrain where its ground is clicked. Outlines and points of selected paths are left to <see cref="TerrainSplineSceneEditor"/>.
/// </summary>
[ComponentSceneTool(typeof(TerrainStampBase))]
public class TerrainStampSceneEditor : SceneTool
{
    private readonly List<TerrainStampBase> _stamps = [];

    public override string Name => "Terrain Stamp";

    public override string Icon => EditorIcons.Stamp;

    /// <summary>Hides the move arrows where nothing selected would change by being moved: rules over a whole terrain, on objects of their own.</summary>
    public override bool SuppressTransformGizmo
    {
        get
        {
            IReadOnlyList<object> selected = Selection.Selected;
            for (int i = 0; i < selected.Count; i++)
                if (selected[i] is GameObject go && go.IsValid() && !HoldsOnlyPlaceless(go))
                    return false;
            return true;
        }
    }

    // Looked at every frame, and asking for the components of one type or walking them all as an enumerable allocates
    private static bool HoldsOnlyPlaceless(GameObject go)
    {
        if (go.Children.Count > 0 || go.GetComponents() is not IReadOnlyList<Component> components || components.Count == 0)
            return false;
        for (int i = 0; i < components.Count; i++)
            if (components[i] is not TerrainStampBase stamp || !TerrainStampCommands.IsPlaceless(stamp))
                return false;
        return true;
    }

    /// <summary>Outlines every selected stamp, and the one under the cursor that a click would select.</summary>
    public override void OnSceneInput(SceneToolContext ctx)
    {
        TerrainStampPreview preview = ctx.State<TerrainStampPreview>();
        preview.Begin();
        foreach (GameObject go in ctx.SelectedObjects)
        {
            if (go.IsNotValid()) continue;
            TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
            if (go.GetComponents() is not IReadOnlyList<Component> components) continue;
            for (int i = 0; i < components.Count; i++)
                if (components[i] is TerrainStampBase stamp and not TerrainSplineStamp)
                    preview.Draw(ctx.Draw, terrain, stamp, TerrainStampCommands.IsPlaceless(stamp) ? null : stamp.Transform.Position);
        }
        PreviewUnderCursor(ctx, preview);
    }

    /// <summary>Selects the stamp whose ground is clicked in place of its terrain. Bare ground keeps the terrain, and anything in front of it keeps the click.</summary>
    public override GameObject? PickObject(SceneToolContext ctx, GameObject? picked)
    {
        GameObject? active = ctx.ActiveObject;
        // Shift+click adds a point to a selected path instead
        if (ctx.Handles.Shift && active.IsValid() && active.GetComponent<TerrainSplineStamp>().IsValid())
            return null;
        TerrainStampBase? under = FindUnderCursor(ctx, out TerrainComponent? terrain);
        return under.IsValid() && terrain.IsValid() && ReferenceEquals(picked, terrain.GameObject) ? under.GameObject : null;
    }

    // Outlines the stamp a plain click would select, unless it is selected and so has its outline already
    private void PreviewUnderCursor(SceneToolContext ctx, TerrainStampPreview preview)
    {
        HandleContext handles = ctx.Handles;
        if (handles.Hot.IsValid || !handles.ViewportHovered || handles.Blocked || handles.Ctrl || handles.Shift)
            return;
        TerrainStampBase? under = FindUnderCursor(ctx, out TerrainComponent? terrain);
        if (under.IsNotValid() || terrain.IsNotValid() || Selection.IsSelected(under.GameObject))
            return;
        if (ReferenceEquals(SceneViewPanel.PickUnderCursor(ctx), terrain.GameObject))
            preview.Draw(ctx.Draw, terrain, under, null);
    }

    // The stamp under the cursor on the active one's terrain. None while the terrain's own object is active, which is left
    // to TerrainSceneEditor, whose brush and picking cover the same ground.
    private TerrainStampBase? FindUnderCursor(SceneToolContext ctx, out TerrainComponent? terrain)
    {
        terrain = null;
        GameObject? active = ctx.ActiveObject;
        if (active.IsNotValid() || active.GetComponent<TerrainComponent>().IsValid() || active.GetComponent<TerrainStampBase>().IsNotValid())
            return null;
        terrain = TerrainStampCommands.FindTerrain(active);
        if (terrain.IsNotValid() || !terrain.Raycast(ctx.Handles.MouseRay, out Float3 hit, out _))
            return null;
        terrain.GetStamps(_stamps);
        // Ctrl and Shift add or remove the stamp on top, so one that is selected already can be let go of
        return FindStampAt(_stamps, hit, ctx.Handles.Ctrl || ctx.Handles.Shift ? null : active);
    }

    /// <summary>
    /// The last to apply of the enabled stamps over a place, or the next one down on another object where the selected
    /// object has one there, so that clicking again goes on through those that overlap. Passes over stamps the scene view
    /// hides or keeps from being picked. Null for bare ground.
    /// </summary>
    internal static TerrainStampBase? FindStampAt(List<TerrainStampBase> stamps, Float3 at, GameObject? selected)
    {
        TerrainStampBase? last = null;
        bool passed = false;
        for (int i = stamps.Count - 1; i >= 0; i--)
        {
            TerrainStampBase stamp = stamps[i];
            if (!stamp.EnabledInHierarchy || (stamp.GameObject.HideFlags & HideFlags.Hide) != 0 || !SceneViewPanel.IsPickable(stamp.GameObject) || !TerrainStampPreview.IsOver(stamp, at))
                continue;
            bool isSelected = ReferenceEquals(stamp.GameObject, selected);
            if (passed && !isSelected)
                return stamp;
            if (last.IsNotValid())
                last = stamp;
            passed |= isSelected;
        }
        return last;
    }

    /// <summary>Labels the outlines.</summary>
    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas) => ctx.State<TerrainStampPreview>().DrawLabels(ctx, canvas);

    /// <summary>The ground under every stamp of an object, paths included.</summary>
    public override AABB? BoundsOf(GameObject go)
    {
        TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
        AABB? bounds = null;
        if (go.GetComponents() is IReadOnlyList<Component> components)
            for (int i = 0; i < components.Count; i++)
                if (components[i] is TerrainStampBase stamp && TerrainStampPreview.BoundsOf(terrain, stamp) is { } reach)
                    bounds = bounds is { } held ? held.Encapsulating(reach) : reach;
        return bounds;
    }
}
