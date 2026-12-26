// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>The terrain path tool's choices, kept between editor sessions.</summary>
public sealed class TerrainSplineToolSettings
{
    /// <summary>Whether a dragged point follows the ground rather than keeping its height.</summary>
    public bool SnapToGround { get; set; } = true;
}

/// <summary>
/// Draws the selected terrain paths on the ground and edits their points: click one to pick it, drag it to move it,
/// Shift+click the ground to add one, press Delete to remove the one picked and Escape to let go of it. The one picked has
/// move arrows of its own, in place of the object's.
/// </summary>
[ComponentSceneTool(typeof(TerrainSplineStamp))]
public class TerrainSplineSceneEditor : SceneTool
{
    private const string PointControl = nameof(TerrainSplineSceneEditor) + "/Point";
    private const string AddControl = nameof(TerrainSplineSceneEditor) + "/Add";
    private const string MoveControl = nameof(TerrainSplineSceneEditor) + "/Move";
    private const float GrabPixels = 9f;

    // How far a press moves before it drags the point rather than only picking it
    private const float ClickPixels = 3f;

    // The stamp whose point is picked and which, by identifier and index as an undo gives a stamp other points
    private static (Guid Stamp, int Point) s_picked;

    private readonly List<TerrainSplineStamp> _paths = [];

    // The point the move arrows stand at, as a pick, and whether there is one
    private (Guid Stamp, int Point) _moved;
    private bool _moves;

    private static TerrainSplineToolSettings Tool => SceneToolManager.Settings<TerrainSplineToolSettings>();

    /// <summary>The tool's name.</summary>
    public override string Name => "Terrain Path";

    /// <summary>The tool's icon.</summary>
    public override string Icon => EditorIcons.Road;

    /// <summary>The point of a path that is picked, -1 for none.</summary>
    internal static int PickedPoint(TerrainSplineStamp path) => s_picked.Stamp == path.Identifier && s_picked.Point < path.Points.Count ? s_picked.Point : -1;

    /// <summary>Picks a point of a path in the inspector and the scene view.</summary>
    internal static void Pick(TerrainSplineStamp path, int point) => s_picked = (path.Identifier, point);

    /// <summary>Hides the object's arrows while a point has some.</summary>
    public override bool SuppressTransformGizmo => _moves;

    /// <summary>Lets go of the picked point, so Delete goes back to deleting the object.</summary>
    public override void OnDeactivated()
    {
        s_picked = default;
        _moves = false;
        TransformHandles.Forget(MoveControl);
    }

    /// <summary>Adds the ground snapping toggle after the transform tools.</summary>
    public override void OnToolStripGUI(SceneToolContext ctx, Paper paper, string id)
    {
        using (EditorGUI.ToolStripGroup(paper, $"{id}_snap_grp"))
            EditorGUI.ToolStripButton(paper, $"{id}_snap", EditorIcons.Magnet_I, "Follow Ground While Dragging", Tool.SnapToGround, () => Tool.SnapToGround = !Tool.SnapToGround);
    }

    /// <summary>Edits the active object's paths and draws those of every selected one.</summary>
    public override void OnSceneInput(SceneToolContext ctx)
    {
        TerrainStampPreview preview = ctx.State<TerrainStampPreview>();
        preview.Begin();
        _moves = false;
        GameObject? active = ctx.ActiveObject;
        foreach (GameObject go in ctx.SelectedObjects)
        {
            if (go.IsNotValid()) continue;
            _paths.Clear();
            _paths.AddRange(go.GetComponents<TerrainSplineStamp>());
            if (_paths.Count == 0) continue;
            TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
            bool editing = ReferenceEquals(go, active);
            if (editing)
                Edit(ctx.Handles, terrain, _paths);
            foreach (TerrainSplineStamp path in _paths)
            {
                int picked = editing ? PickedPoint(path) : -1;
                preview.Draw(ctx.Draw, terrain, path, picked >= 0 ? TerrainStampCommands.PointOf(path, picked) : path.Transform.Position);
                if (editing)
                    DrawPoints(path);
            }
        }
    }

    /// <summary>Draws the picked point's arrows and labels the paths.</summary>
    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas)
    {
        ctx.Draw.Replay(canvas);
        TransformHandles.Draw(canvas);
        ctx.State<TerrainStampPreview>().DrawLabels(ctx, canvas);
    }

    private void Edit(HandleContext ctx, TerrainComponent? terrain, List<TerrainSplineStamp> paths)
    {
        TerrainSplineStamp target = paths[Math.Max(0, paths.FindIndex(path => PickedPoint(path) >= 0))];
        int picked = PickedPoint(target);

        // Taken even when the path has no point to spare, or the key would go on to delete the whole object
        if (picked >= 0 && !ctx.Hot.IsValid && (ctx.KeyDown(KeyCode.Delete) || ctx.KeyDown(KeyCode.Backspace)) && TerrainStampCommands.RemovePoint(target, picked))
            Pick(target, Math.Min(picked, target.Points.Count - 1));
        if (picked >= 0 && !ctx.Hot.IsValid && ctx.KeyDown(KeyCode.Escape))
            s_picked = default;

        picked = PickedPoint(target);
        if (_moved != (target.Identifier, picked))
        {
            _moved = (target.Identifier, picked);
            TransformHandles.Forget(MoveControl);
        }
        _moves = picked >= 0;
        if (_moves)
        {
            Float3 at = TerrainStampCommands.PointOf(target, picked);
            if (TransformHandles.PositionHandle(ctx, MoveControl, ref at, out _))
                TerrainStampCommands.MovePoint(target, picked, at);
        }

        int control = 0;
        foreach (TerrainSplineStamp path in paths)
        {
            for (int i = 0; i < path.Points.Count; i++)
            {
                ControlID id = ctx.GetControlID(PointControl, control++);
                Float3 place = TerrainStampCommands.PointOf(path, i);
                float distance = ctx.DistanceToPoint(place, GrabPixels);
                // The arrows start at the picked point, which goes on following the ground where it is dragged itself
                ctx.AddControl(id, i == PickedPoint(path) && distance < float.MaxValue ? 0f : distance, ctx.DepthOf(place));
                SetCursor(id, PaperCursor.Grab);
                if (ctx.TryBeginDrag(id))
                    Pick(path, i);
                Drag(ctx, id, terrain, path, i);
                ctx.TryEndDrag(id);
            }
        }

        // The press that adds a point also drags it
        ControlID add = ctx.GetControlID(AddControl);
        if (ctx.IsHot(add))
        {
            Drag(ctx, add, terrain, target, PickedPoint(target));
            ctx.TryEndDrag(add);
        }
        else if (ctx.Shift && !ctx.Blocked && FindUnder(ctx, terrain, target, target.Transform.Position.Y, onGround: true) is { } spot)
        {
            ctx.AddControl(add, HandleContext.BodyDistance, ctx.DepthOf(spot));
            if (ctx.IsActive(add))
                DrawHandleDot(spot, EditorTheme.WithAlpha(TerrainStampGUI.ColorOf(target), 160), 8f, HandleCap.Circle);
            if (ctx.TryBeginDrag(add))
                Pick(target, TerrainStampCommands.InsertPoint(target, spot));
        }
    }

    // Records only on frames that move the point, which the held mouse makes one undo step of
    private static void Drag(HandleContext ctx, ControlID id, TerrainComponent? terrain, TerrainSplineStamp path, int point)
    {
        if (point >= 0 && ctx.IsHot(id) && ctx.PrimaryHeld && ctx.DragExceededThreshold(id, ClickPixels)
            && FindUnder(ctx, terrain, path, TerrainStampCommands.PointOf(path, point).Y, Tool.SnapToGround) is { } at)
            TerrainStampCommands.MovePoint(path, point, at);
    }

    // The place under the cursor on the ground a path runs over, or level with a height away from the ground. The path's own
    // height is left out of that ground, or it would lead the points it follows.
    private static Float3? FindUnder(HandleContext ctx, TerrainComponent? terrain, TerrainSplineStamp path, float height, bool onGround)
    {
        if (onGround && terrain.IsValid() && terrain.RaycastBeneath(path, ctx.MouseRay, out Float3 hit))
            return hit;
        Plane level = Plane.FromNormalAndPoint(Float3.UnitY, new Float3(0f, height, 0f));
        // Toward the horizon the smallest move of the cursor would throw the point far away
        float furthest = terrain.IsValid() ? MathF.Max(terrain.TerrainSize * 2f, 100f) : 1000f;
        return ctx.MouseRay.Intersects(level, out float distance) && distance > 0f && distance < furthest ? ctx.MouseRay.GetPoint(distance) : null;
    }

    private void DrawPoints(TerrainSplineStamp path)
    {
        Color32 color = TerrainStampPreview.ColorOf(path);
        int picked = PickedPoint(path);
        for (int i = 0; i < path.Points.Count; i++)
        {
            Float3 at = TerrainStampCommands.PointOf(path, i);
            DrawHandleDot(at, i == picked ? EditorTheme.Accent : EditorTheme.WithAlpha(System.Drawing.Color.White, 235), i == picked ? 13f : 10f, HandleCap.Circle);
            DrawHandleDot(at, color, 6f, HandleCap.Circle);
        }
    }
}
