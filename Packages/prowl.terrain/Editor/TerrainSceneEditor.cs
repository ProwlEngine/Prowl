// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.OrigamiUI.Gizmo;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>
/// Scene view editor for terrain provides toolbar with terrain brush tools
/// and handles brush input (raycast, preview, application).
/// </summary>
[ComponentSceneTool(typeof(TerrainComponent))]
public class TerrainSceneEditor : SceneTool
{
    public override string Name => "Terrain";
    public override string Icon => EditorIcons.Mountain;

    private const string BrushControl = "terrain_brush";
    private const string MoveControl = "terrain_stamp_move";

    private TerrainComponent? _terrain;
    private bool _isPainting;
    private TerrainData? _strokeData;
    private bool _useTransformTool;
    private bool _strokeChanged;

    // The package's edits when the stroke began, page references only
    private TerrainSnapshot? _beforeStroke;

    private readonly List<TerrainStampBase> _stamps = [];
    private TerrainComponent? _stampsTerrain;
    private long _stampsFrame = -1;

    // The stamp edited in the terrain's place as of the last frame, empty for none
    private Guid _picked;

    /// <summary>Hides the terrain's arrows while a stamp of its stack is edited in its place.</summary>
    public override bool SuppressTransformGizmo => PickedStamp().IsValid();

    /// <summary>Keeps the commands that would act on the terrain from it while a stamp of its stack is edited in its place.</summary>
    public override bool BlocksEditCommand(EditCommand command) =>
        command is EditCommand.Cut or EditCommand.Copy or EditCommand.Duplicate or EditCommand.Delete or EditCommand.FrameSelected && PickedStamp().IsValid();

    public override void OnActivated(SceneToolContext ctx) => FollowSelection(ctx);

    public override void OnDeactivated()
    {
        Target(null);
        Follow(Guid.Empty);
    }

    // The tool stays active from one selected terrain to another, so nothing else tells it of the change
    private void FollowSelection(SceneToolContext ctx)
    {
        GameObject? active = ctx.ActiveObject;
        TerrainComponent? terrain = active.IsValid() ? active.GetComponent<TerrainComponent>() : null;
        if (!ReferenceEquals(terrain, _terrain))
            Target(terrain);
    }

    // Finishes with the terrain edited so far before taking up another
    private void Target(TerrainComponent? terrain)
    {
        EndStroke();
        if (!ReferenceEquals(_terrain, null))
            _terrain.BrushVisible = false;
        _terrain = terrain;
        _useTransformTool = false;
    }

    // Takes up another stamp of the stack, leaving behind the arrows and the picked point of the one before
    private void Follow(Guid stamp)
    {
        if (_picked == stamp) return;
        _picked = stamp;
        TransformHandles.Forget(MoveControl);
        TerrainSplineSceneEditor.LetGo(except: stamp);
    }

    private void EndStroke()
    {
        if (!_isPainting) return;
        _isPainting = false;
        if (_terrain.IsValid() && _strokeData.IsValid() && _beforeStroke != null && _strokeChanged)
            Register(StrokeName(), _terrain, _strokeData, _beforeStroke);
        _strokeData = null;
        _beforeStroke = null;
        _strokeChanged = false;
    }

    private static string StrokeName() => TerrainEditor.ActiveTab switch
    {
        TerrainTab.Paint => "Terrain Paint",
        TerrainTab.Holes => "Terrain Holes",
        TerrainTab.Details => "Terrain Detail",
        _ => "Terrain Height",
    };

    // Records an edit already made, from the capture taken before it to the package as it stands
    private static void Register(string name, TerrainComponent terrain, TerrainData data, TerrainSnapshot before)
    {
        TerrainSnapshot after = data.Capture();
        TerrainDataUndo.Register(name, terrain, data, d => d.Restore(before), d => d.Restore(after));
    }

    /// <summary>Leaves the usual transform tools to the Stamps tab, where they act on the picked stamp.</summary>
    public override bool OverridesToolStrip => TerrainEditor.ActiveTab != TerrainTab.Stamps;

    public override void OnToolStripGUI(SceneToolContext ctx, Paper paper, string id)
    {
        if (_terrain.IsNotValid()) return;
        if (TerrainEditor.ActiveTab == TerrainTab.Stamps)
        {
            if (PickedStamp() is TerrainSplineStamp)
                TerrainSplineSceneEditor.DrawSnapToolStripButton(paper, id);
            return;
        }
        using (EditorGUI.ToolStripGroup(paper, $"{id}_xform_grp"))
            EditorGUI.ToolStripButton(paper, $"{id}_xform", EditorIcons.ArrowsUpDownLeftRight_I, "Move", _useTransformTool,
                ChooseMove);

        // Terrain-specific tools based on active tab
        using IDisposable tools = EditorGUI.ToolStripGroup(paper, $"{id}_tools_grp");
        if (TerrainEditor.ActiveTab == TerrainTab.Height)
        {
            foreach ((string suffix, IOrigamiIcon icon, string tip, HeightTool tool) in s_heightTools)
                EditorGUI.ToolStripButton(paper, $"{id}_{suffix}", icon, tip, !_useTransformTool && TerrainEditor.ActiveHeightTool == tool, () =>
                {
                    _useTransformTool = false;
                    TerrainEditor.ActiveHeightTool = tool;
                });
        }
        else if (TerrainEditor.ActiveTab switch
        {
            TerrainTab.Paint => ("paint", EditorIcons.Paintbrush_I, "Paint"),
            TerrainTab.Holes => ("holes", EditorIcons.CircleXmark_I, "Holes"),
            TerrainTab.Details => ("grass", EditorIcons.Seedling_I, "Details"),
            TerrainTab.Trees => ("tplace", EditorIcons.Leaf_I, "Trees"),
            _ => default,
        } is { Item1: not null } simple)
        {
            EditorGUI.ToolStripButton(paper, $"{id}_{simple.Item1}", simple.Item2, simple.Item3, !_useTransformTool, () => _useTransformTool = false);
        }
    }

    private static readonly (string Suffix, IOrigamiIcon Icon, string Tooltip, HeightTool Tool)[] s_heightTools =
    [
        ("raise", EditorIcons.ArrowUp_I, "Raise", HeightTool.Raise),
        ("lower", EditorIcons.ArrowDown_I, "Lower", HeightTool.Lower),
        ("flat", EditorIcons.GripLines_I, "Flatten", HeightTool.Flatten),
        ("smooth", EditorIcons.WaveSquare_I, "Smooth", HeightTool.Smooth),
    ];

    // The usual tools are hidden here, so a gizmo left turning or scaling could not be changed back
    internal void ChooseMove() => (_useTransformTool, SceneTools.Transform) = (true, TransformTool.Translate);

    public override void OnSceneInput(SceneToolContext toolCtx)
    {
        HandleContext ctx = toolCtx.Handles;
        FollowSelection(toolCtx);
        EditStamps(toolCtx);

        bool paints = TerrainEditor.ActiveTab is not (TerrainTab.Settings or TerrainTab.Stamps);
        if (_isPainting && (!ctx.PrimaryHeld || _useTransformTool || !paints))
            EndStroke();

        if (_terrain.IsNotValid() || _useTransformTool)
        {
            if (_terrain.IsValid()) _terrain.BrushVisible = false;
            return;
        }

        // Skip brush input on the tabs without a brush
        if (!paints)
        {
            _terrain.BrushVisible = false;
            return;
        }

        // Raycast against terrain
        if (!ctx.ViewportHovered || !_terrain.Raycast(ctx.MouseRay, out Float3 hitPoint, out Float2 terrainUV))
        {
            _terrain.BrushVisible = false;
            return;
        }

        // Update brush preview
        TerrainData? terrainData = _terrain.Data;
        if (terrainData.IsNotValid())
        {
            _terrain.BrushVisible = false;
            return;
        }

        // Set brush preview based on active tab
        bool isTreeTab = TerrainEditor.ActiveTab == TerrainTab.Trees;
        float brushSize = isTreeTab ? TerrainEditor.TreeBrushSize : TerrainEditor.BrushSize;

        _terrain.BrushPosition = terrainUV;
        _terrain.BrushRadius = brushSize / terrainData.Size;
        _terrain.BrushFalloff = isTreeTab ? 0.01f : 0.3f;
        _terrain.BrushVisible = true;

        // The brush covers the whole terrain surface rather than a point, so it registers as a body:
        // far enough to lose to any real handle the cursor is near, near enough to beat object picking.
        ControlID brush = ctx.GetControlID(BrushControl);
        ctx.AddControl(brush, HandleContext.BodyDistance, ctx.DepthOf(hitPoint));
        if (!ctx.IsNearest(brush) && !ctx.IsHot(brush))
            return;

        // Don't act while the camera is being driven
        if (ctx.Blocked)
            return;

        bool leftPressed = ctx.TryBeginDrag(brush);
        bool leftDown = ctx.IsHot(brush) && ctx.PrimaryHeld;
        bool leftReleased = ctx.PrimaryUp;
        bool shiftHeld = ctx.Shift;
        ctx.TryEndDrag(brush);

        if (_isPainting && (isTreeTab || !ReferenceEquals(_strokeData, terrainData)))
            EndStroke();

        if (isTreeTab)
        {
            // Trees: click to place/erase (not continuous drag)
            if (leftPressed)
            {
                TerrainSnapshot before = terrainData.Capture();
                int changed = shiftHeld ? TerrainEditor.RemoveTrees(terrainData, terrainUV) : TerrainEditor.PlaceTrees(terrainData, terrainUV);
                if (changed > 0)
                {
                    Register(shiftHeld ? "Remove Trees" : "Place Trees", _terrain, terrainData, before);
                    TerrainEditor.ActiveInstance?.MarkDirty();
                }
            }
        }
        else
        {
            // Height/Paint/Details: continuous brush drag
            if (leftPressed && !_isPainting)
            {
                _isPainting = true;
                _strokeData = terrainData;
                _beforeStroke = terrainData.Capture();
            }

            if (_isPainting && leftDown && TerrainEditor.ApplyBrush(terrainData, terrainUV, Time.DeltaTime, shiftHeld))
            {
                _strokeChanged = true;
                TerrainEditor.ActiveInstance?.MarkDirty();
            }

            if (_isPainting && (leftReleased || !leftDown))
                EndStroke();
        }
    }

    private List<TerrainStampBase> Stamps()
    {
        if (_terrain.IsNotValid())
        {
            _stamps.Clear();
            _stampsTerrain = null;
            return _stamps;
        }
        if (!ReferenceEquals(_stampsTerrain, _terrain) || _stampsFrame != Time.FrameCount)
        {
            _terrain.GetStamps(_stamps);
            (_stampsTerrain, _stampsFrame) = (_terrain, Time.FrameCount);
        }
        return _stamps;
    }

    // The stamp picked in the inspector's stack while the tool edits it in the terrain's place, null for none
    private TerrainStampBase? PickedStamp() =>
        _terrain.IsNotValid() || TerrainEditor.ActiveTab != TerrainTab.Stamps
            ? null
            : Stamps().Find(stamp => stamp.Identifier == TerrainEditor.SelectedStamp);

    // Edits the stamp picked in the inspector's stack, previews hovered ones, and keeps handles in sync
    private void EditStamps(SceneToolContext toolCtx)
    {
        HandleContext ctx = toolCtx.Handles;
        TerrainStampPreview preview = toolCtx.State<TerrainStampPreview>();
        preview.Begin();
        bool shows = _terrain.IsValid() && TerrainEditor.ActiveTab == TerrainTab.Stamps;
        Follow(shows ? TerrainEditor.SelectedStamp : Guid.Empty);
        if (_terrain.IsNotValid() || !shows)
            return;

        _terrain.GetStamps(_stamps);
        (_stampsTerrain, _stampsFrame) = (_terrain, Time.FrameCount);

        TerrainStampBase? picked = _stamps.Find(stamp => stamp.Identifier == TerrainEditor.SelectedStamp);
        if (picked.IsValid() && !ctx.Hot.IsValid && TakeKeys(ctx, picked))
            return;
        // The arrows are the picked point's where a path has one
        TerrainSplineStamp? path = picked as TerrainSplineStamp;
        Float3? handles = null;
        if (path.IsValid() && TerrainSplineSceneEditor.PickedPoint(path) >= 0)
            TransformHandles.Forget(MoveControl);
        else if (picked.IsValid() && !TerrainStampCommands.IsPlaceless(picked))
            handles = MoveStamp(ctx, picked);
        if (path.IsValid() && TerrainSplineSceneEditor.EditPoints(ctx, _terrain, new ReadOnlySpan<TerrainSplineStamp>(in path)))
            handles = TerrainStampCommands.PointOf(path, TerrainSplineSceneEditor.PickedPoint(path));

        // Shift+click adds a point to the picked path instead; defer picking/hover to the scene view so props and gizmos win
        Guid under = Guid.Empty;
        if (!ctx.Hot.IsValid && !ctx.Blocked && !ctx.Ctrl && !ctx.Shift && ctx.ViewportHovered
            && ReferenceEquals(SceneViewPanel.PickUnderCursor(toolCtx), _terrain.GameObject)
            && _terrain.Raycast(ctx.MouseRay, out Float3 hit, out _)
            && TerrainStampSceneEditor.FindStampAt(_stamps, hit, picked.IsValid() ? picked.GameObject : null) is { } hovered && hovered.IsValid())
            under = hovered.Identifier;
        foreach (TerrainStampBase stamp in _stamps)
            if (stamp.Identifier == TerrainEditor.SelectedStamp)
                preview.Draw(ctx.Draw, _terrain, stamp, handles);
            else if (stamp.Identifier == TerrainEditor.HoveredStamp || stamp.Identifier == under)
                preview.Draw(ctx.Draw, _terrain, stamp, null);
        if (path.IsValid())
            TerrainSplineSceneEditor.DrawPointHandles(ctx, _terrain, path, preview);
    }

    /// <summary>Picks a stamp on click while keeping the terrain selected, deferring foreground objects and multi-select to the scene view.</summary>
    public override GameObject? PickObject(SceneToolContext ctx, GameObject? picked)
    {
        if (_terrain.IsNotValid() || TerrainEditor.ActiveTab != TerrainTab.Stamps || ctx.Handles.Ctrl || ctx.Handles.Shift
            || !ReferenceEquals(picked, _terrain.GameObject))
            return null;
        TerrainStampBase? current = PickedStamp();
        if (current is TerrainSplineStamp && ctx.Handles.Shift)
            return null;
        if (!_terrain.Raycast(ctx.Handles.MouseRay, out Float3 hit, out _))
            return _terrain.GameObject;
        TerrainStampBase? stamp = TerrainStampSceneEditor.FindStampAt(Stamps(), hit, current.IsValid() ? current.GameObject : null);
        TerrainEditor.SelectedStamp = stamp.IsValid() ? stamp.Identifier : Guid.Empty;
        return _terrain.GameObject;
    }

    // Moves, turns or scales a stamp by the gizmo of the transform tool chosen in the tool strip, and returns where that
    // stands. One on the terrain's own object only moves, as the ground neither turns nor scales with it.
    private static Float3 MoveStamp(HandleContext ctx, TerrainStampBase stamp)
    {
        Float3 at = stamp.Transform.Position, scale = stamp.Transform.LocalScale;
        Quaternion rotation = stamp.Transform.Rotation;
        bool onlyMoves = stamp.GameObject.GetComponent<TerrainComponent>().IsValid();
        TransformTool tool = onlyMoves ? TransformTool.Translate : SceneTools.Transform;
        TransformGizmo.GizmoOrientation orientation = SceneTools.Orientation == PivotOrientation.Global ? TransformGizmo.GizmoOrientation.Global : TransformGizmo.GizmoOrientation.Local;
        if (!TransformHandles.TransformHandle(ctx, MoveControl, onlyMoves ? TransformGizmoMode.Translate : SceneTools.GizmoMode, orientation, ref at, ref rotation, ref scale, snapMove: true, out _))
            return at;
        TerrainStampCommands.SetTransform(stamp, at, rotation, scale, tool switch
        {
            TransformTool.Rotate => "Rotate Stamp",
            TransformTool.Scale => "Scale Stamp",
            TransformTool.Universal => "Transform Stamp",
            _ => "Move Stamp",
        });
        return at;
    }

    // Has the Edit shortcuts act on the picked stamp instead of the terrain, true when that leaves another one picked or none.
    // The picked point of a path takes its keys first.
    private bool TakeKeys(HandleContext ctx, TerrainStampBase picked)
    {
        if (picked is TerrainSplineStamp path && TerrainSplineSceneEditor.HandlePointKeys(ctx, path))
            return false;
        if (ctx.IsPressed("Edit/Delete"))
        {
            TerrainStampCommands.RunBreakingDelete([picked], () => { if (picked.IsValid()) TerrainStampCommands.Delete(picked); });
            return true;
        }
        if (ctx.IsPressed("Edit/Duplicate"))
        {
            if (TerrainStampCommands.CanDuplicate(picked) && TerrainStampCommands.Duplicate(picked) is { } copy && copy.IsValid())
                TerrainEditor.SelectedStamp = copy.Identifier;
            return true;
        }
        if ((ctx.IsPressed("Edit/FrameSelected") || ctx.IsPressed("Scene/FrameSelected"))
            && TerrainStampPreview.BoundsOf(_terrain, picked) is { } bounds && SceneViewPanel.ActiveCamera is { } view)
            view.Frame(bounds.Center, MathF.Max(0.5f, Float3.Length(bounds.Max - bounds.Min) * 0.5f));
        return false;
    }

    /// <summary>
    /// A texture dropped on the ground becomes a height stamp there. A mesh becomes a mesh stamp with the Stamps tab open, and
    /// is left to be placed as an object with any other.
    /// </summary>
    public override bool OnAssetDropped(SceneToolContext ctx, AssetDragPayload payload)
    {
        TerrainStampPreset? preset = typeof(Texture2D).IsAssignableFrom(payload.AssetType) ? TerrainStampPreset.Texture
            : TerrainEditor.ActiveTab == TerrainTab.Stamps && typeof(Mesh).IsAssignableFrom(payload.AssetType) ? TerrainStampPreset.Mesh : null;
        if (_terrain.IsNotValid() || preset == null)
            return false;
        Asset? asset = AssetDatabase.Get(payload.AssetGuid);
        if (asset.IsNotValid() || !_terrain.Raycast(ctx.Handles.MouseRay, out Float3 hit, out _))
            return false;

        TerrainStampBase stamp = TerrainStampCommands.Add(_terrain, preset, asset.Name, hit);
        if (stamp is TerrainMeshStamp mesh)
            mesh.Mesh = asset as Mesh;
        else if (stamp is TerrainHeightStamp height)
            height.Heightmap = asset as Texture2D;
        TerrainEditor.ActiveTab = TerrainTab.Stamps;
        TerrainEditor.SelectedStamp = stamp.Identifier;
        return true;
    }

    /// <summary>Draws the picked stamp's gizmo, labels the previewed stamps and numbers the points of a picked path.</summary>
    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas)
    {
        ctx.Draw.Replay(canvas);
        TransformHandles.Draw(canvas);
        ctx.State<TerrainStampPreview>().DrawLabels(ctx, canvas);
    }

    /// <summary>The terrain's ground.</summary>
    public override AABB? BoundsOf(GameObject go) => TerrainStampPreview.BoundsOf(go.GetComponent<TerrainComponent>());
}

/// <summary>
/// An undo step that changes terrain data. Owned by the TerrainData asset, or by the open scene when the
/// data is embedded. Finds the data again by asset id or by the terrain's identifier.
/// </summary>
internal sealed class TerrainDataUndo : IUndoOperation
{
    private readonly Guid _assetId;
    private readonly Guid _terrainId;
    private readonly Action<TerrainData> _undo;
    private readonly Action<TerrainData> _redo;

    public string Name { get; }
    public IReadOnlyList<UndoOwner> Owners { get; }

    private TerrainDataUndo(string name, TerrainComponent terrain, TerrainData data, UndoOwner[] owners, Action<TerrainData> undo, Action<TerrainData> redo)
    {
        Name = name;
        _terrainId = terrain.Identifier;
        _assetId = data.IsFromDatabase ? data.AssetID : Guid.Empty;
        Owners = owners;
        _undo = undo;
        _redo = redo;
    }

    /// <summary>Records a change already made to <paramref name="data"/>.</summary>
    public static void Register(string name, TerrainComponent terrain, TerrainData data, Action<TerrainData> undo, Action<TerrainData> redo) =>
        Register(name, terrain, data, [data.IsFromDatabase ? UndoOwner.Of(data) : UndoOwner.Of(terrain)], undo, redo);

    /// <summary>Records a change already made to <paramref name="data"/> and to objects of the terrain's scene.</summary>
    public static void RegisterWithScene(string name, TerrainComponent terrain, TerrainData data, Action<TerrainData> undo, Action<TerrainData> redo) =>
        Register(name, terrain, data, data.IsFromDatabase ? [UndoOwner.Of(terrain), UndoOwner.Of(data)] : [UndoOwner.Of(terrain)], undo, redo);

    private static void Register(string name, TerrainComponent terrain, TerrainData data, UndoOwner[] owners, Action<TerrainData> undo, Action<TerrainData> redo)
    {
        TerrainEditor.CommitBuild();
        Core.Undo.RegisterOperation(new TerrainDataUndo(name, terrain, data, owners, undo, redo));
    }

    public void Undo() { if (Resolve() is { } data && data.IsValid()) _undo(data); }

    public void Redo() { if (Resolve() is { } data && data.IsValid()) _redo(data); }

    private TerrainData? Resolve()
    {
        if (_assetId != Guid.Empty)
            return AssetDatabase.TryGetExisting(_assetId, out Asset asset) && asset is TerrainData { IsLoaded: true } loaded ? loaded : null;

        Scene scene = EditorSceneManager.EditedWorld;
        if (scene.IsNotValid()) return null;
        TerrainComponent? terrain = scene.FindObject<TerrainComponent>(_terrainId);
        return terrain.IsValid() ? terrain.Data : null;
    }
}
