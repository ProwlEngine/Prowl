// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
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
    public override bool SuppressTransformGizmo => Selection.GetSelected<GameObject>().All(go =>
        go.Children.Count == 0 && go.GetComponents<Component>().All(component => component is TerrainStampBase stamp && TerrainStampCommands.IsPlaceless(stamp)));

    /// <summary>Outlines every selected stamp, and the one under the cursor that a click would select.</summary>
    public override void OnSceneInput(SceneToolContext ctx)
    {
        TerrainStampPreview preview = ctx.State<TerrainStampPreview>();
        preview.Begin();
        foreach (GameObject go in ctx.SelectedObjects)
        {
            if (go.IsNotValid()) continue;
            TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
            foreach (TerrainStampBase stamp in go.GetComponents<TerrainStampBase>())
                if (stamp is not TerrainSplineStamp)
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
        TerrainStampBase? under = FindUnderCursor(ctx, out TerrainComponent? terrain, out _);
        return under.IsValid() && terrain.IsValid() && ReferenceEquals(picked, terrain.GameObject) ? under.GameObject : null;
    }

    // Outlines the stamp a plain click would select, unless it is selected and so has its outline already
    private void PreviewUnderCursor(SceneToolContext ctx, TerrainStampPreview preview)
    {
        HandleContext handles = ctx.Handles;
        if (handles.Hot.IsValid || !handles.ViewportHovered || handles.Blocked || handles.Ctrl || handles.Shift)
            return;
        TerrainStampBase? under = FindUnderCursor(ctx, out TerrainComponent? terrain, out Float3 hit);
        if (under.IsNotValid() || terrain.IsNotValid() || Selection.IsSelected(under.GameObject) || !SceneViewPanel.IsPickable(terrain.GameObject))
            return;
        if (!HasCloserRenderer(ctx, terrain.GameObject, Float3.Distance(handles.MouseRay.Origin, hit)))
            preview.Draw(ctx.Draw, terrain, under, null);
    }

    // The stamp under the cursor on the active one's terrain, and where the cursor meets that ground. None while the terrain's
    // own object is active, which is left to TerrainSceneEditor, whose brush and picking cover the same ground.
    private TerrainStampBase? FindUnderCursor(SceneToolContext ctx, out TerrainComponent? terrain, out Float3 hit)
    {
        terrain = null;
        hit = default;
        GameObject? active = ctx.ActiveObject;
        if (active.IsNotValid() || active.GetComponent<TerrainComponent>().IsValid())
            return null;
        TerrainStampBase? selected = active.GetComponent<TerrainStampBase>();
        terrain = TerrainStampCommands.FindTerrain(active);
        if (selected.IsNotValid() || terrain.IsNotValid() || !terrain.Raycast(ctx.Handles.MouseRay, out hit, out _))
            return null;
        terrain.GetStamps(_stamps);
        return FindStampAt(_stamps, hit, selected.Identifier);
    }

    // Whether a click would land on something in front of the ground it meets some distance from the camera
    private static bool HasCloserRenderer(SceneToolContext ctx, GameObject ground, float distance)
    {
        foreach (GameObject go in ctx.Scene.Objects)
        {
            if (ReferenceEquals(go, ground) || !go.EnabledInHierarchy || go.HideFlags.HasFlag(HideFlags.Hide) || !SceneViewPanel.IsPickable(go))
                continue;
            foreach (Component component in go.GetComponents())
                if (component is IRaycastRenderer renderer && component.EnabledInHierarchy && renderer.Raycast(ctx.Handles.MouseRay, out float at) && at < distance)
                    return true;
        }
        return false;
    }

    /// <summary>
    /// The last to apply of the enabled stamps over a place, or the one before it where that is selected already, so that
    /// clicking again goes on through those that overlap. Passes over stamps the scene view hides or keeps from being
    /// picked. Null for bare ground.
    /// </summary>
    internal static TerrainStampBase? FindStampAt(List<TerrainStampBase> stamps, Float3 at, Guid selected)
    {
        TerrainStampBase? last = null;
        bool passed = false;
        for (int i = stamps.Count - 1; i >= 0; i--)
        {
            TerrainStampBase stamp = stamps[i];
            if (!stamp.EnabledInHierarchy || !SceneViewPanel.IsPickable(stamp.GameObject) || !TerrainStampPreview.IsOver(stamp, at))
                continue;
            if (passed)
                return stamp;
            if (last.IsNotValid())
                last = stamp;
            passed = stamp.Identifier == selected;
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
        foreach (TerrainStampBase stamp in go.GetComponents<TerrainStampBase>())
            if (TerrainStampPreview.BoundsOf(terrain, stamp) is { } reach)
                bounds = bounds is { } held ? held.Encapsulating(reach) : reach;
        return bounds;
    }
}
