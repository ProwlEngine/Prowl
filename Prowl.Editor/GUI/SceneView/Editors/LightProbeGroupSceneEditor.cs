// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Color = Prowl.Vector.Color;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>
/// Scene-view editor for <see cref="LightProbeGroup"/>: click to
/// select probes (Shift adds, Ctrl toggles), drag the position handle to move the selection, and
/// Add / Delete / Duplicate / Select-All from the toolbar or keyboard. Built on the public
/// <see cref="TransformHandles"/> transform API (dogfooding it for a non-GameObject target).
/// </summary>
[ComponentSceneTool(typeof(LightProbeGroup))]
public class LightProbeGroupSceneEditor : SceneTool
{
    public override string Name => "Light Probes";
    public override string Icon => EditorIcons.Lightbulb;

    private const string MoveHandleId = "lightprobegroup_move";
    private const string ProbeControl = "lightprobegroup_probe";
    private const string BackgroundControl = "lightprobegroup_bg";

    /// <summary>Screen-space grab radius for a probe, in pixels.</summary>
    private const float ProbePickRadius = 8f;

    private LightProbeGroup? _group;
    private readonly List<int> _selection = [];
    private Camera? _cam;

    /// <summary> Called when the tool is activated. Resolves the LightProbeGroup from the active object, clears the selection, and resets the move handle state. </summary>
    public override void OnActivated(SceneToolContext ctx)
    {
        GameObject? target = ctx.ActiveObject;
        _group = target.IsValid() ? target.GetComponent<LightProbeGroup>() : null;
        _selection.Clear();
        TransformHandles.Forget(MoveHandleId);
    }

    /// <summary> Called when the tool is deactivated. Clears the group reference, selection, and move handle state. </summary>
    public override void OnDeactivated()
    {
        _group = null;
        _selection.Clear();
        TransformHandles.Forget(MoveHandleId);
    }

    /// <summary> Processes scene input each frame: keyboard shortcuts (Delete, Ctrl+D, Ctrl+A), the position-handle drag for the current selection, and per-probe click selection with Shift-add and Ctrl-toggle modifiers. </summary>
    public override void OnSceneInput(SceneToolContext toolCtx)
    {
        if (_group.IsNotValid()) return;
        HandleContext ctx = toolCtx.Handles;
        _cam = ctx.Camera;

        // --- Keyboard shortcuts (ctx.KeyDown claims the key, so the Edit menu's Delete and Duplicate don't also act on the group) ---
        if (_selection.Count > 0 && (ctx.KeyDown(KeyCode.Delete) || ctx.KeyDown(KeyCode.Backspace)))
        { DeleteSelected(); DrawProbes(); return; }
        if (ctx.Ctrl && _selection.Count > 0 && ctx.KeyDown(KeyCode.D)) { DuplicateSelected(); DrawProbes(); return; }
        if (ctx.Ctrl && ctx.KeyDown(KeyCode.A)) { SelectAll(); DrawProbes(); return; }

        // --- Move handle for the current selection ---
        bool handleHot = false;
        if (_selection.Count > 0)
        {
            Float3 centroid = SelectionCentroidWorld();
            Float3 before = centroid;
            bool moved = TransformHandles.PositionHandle(ctx, MoveHandleId, ref centroid, out handleHot);

            if (moved)
            {
                Undo.RecordObject(_group, "Move Light Probes");
                ApplyWorldDelta(centroid - before);
            }
        }

        // --- Per-probe click selection ---
        // Each probe registers its own control, so probes arbitrate against the move handle and
        // against every other handle in the viewport rather than the editor claiming the frame.
        Float4x4 l2w = _group.Transform.LocalToWorldMatrix;
        ControlID hitId = ControlID.None;
        int hitIndex = -1;
        for (int i = 0; i < _group.ProbePositions.Count; i++)
        {
            ControlID id = ctx.GetControlID(ProbeControl, i);
            Float3 world = Float4x4.TransformPoint(_group.ProbePositions[i], l2w);
            // World overload carries depth, so stacked probes resolve to the nearest one.
            ctx.AddControl(id, world, ProbePickRadius);
            ctx.RequestCursor(id, PaperUI.PaperCursor.Grab);
            if (ctx.IsNearest(id)) { hitId = id; hitIndex = i; }
        }

        if (hitIndex >= 0 && ctx.TryBeginDrag(hitId))
        {
            if (ctx.Shift) { if (!_selection.Contains(hitIndex)) _selection.Add(hitIndex); }
            else if (ctx.Ctrl) { if (!_selection.Remove(hitIndex)) _selection.Add(hitIndex); }
            else { _selection.Clear(); _selection.Add(hitIndex); }
        }
        else if (_selection.Count > 0 && !handleHot)
        {
            // While probes are selected, absorb clicks that hit nothing so a stray click deselects
            // probes and stays in edit mode instead of falling through to object picking.
            ControlID background = ctx.GetControlID(BackgroundControl);
            ctx.AddControl(background, HandleContext.BodyDistance);
            if (ctx.TryBeginDrag(background) && !ctx.Shift && !ctx.Ctrl)
                _selection.Clear();
        }

        DrawProbes();
    }

    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas) => TransformHandles.Draw(canvas);

    public override bool OverridesToolStrip => true;

    /// <summary> Draws the tool strip with Add, Duplicate, Delete, Select All, Select None buttons and a selection-count label. </summary>
    public override void OnToolStripGUI(SceneToolContext ctx, Paper paper, string id)
    {
        if (_group.IsNotValid()) return;
        Scribe.FontFile font = Theming.EditorTheme.DefaultFont!;

        using (EditorGUI.ToolStripGroup(paper, $"{id}_edit_grp"))
        {
            EditorGUI.ToolStripButton(paper, $"{id}_add", EditorIcons.Plus_I, "Add Probe", false, AddProbe);
            EditorGUI.ToolStripButton(paper, $"{id}_dup", EditorIcons.Clone_I, "Duplicate", false, () => { if (_selection.Count > 0) DuplicateSelected(); });
            EditorGUI.ToolStripButton(paper, $"{id}_del", EditorIcons.Trash_I, "Delete", false, () => { if (_selection.Count > 0) DeleteSelected(); });
        }

        using IDisposable select = EditorGUI.ToolStripGroup(paper, $"{id}_select_grp");
        EditorGUI.ToolStripButton(paper, $"{id}_all", EditorIcons.CheckDouble_I, "Select All", false, SelectAll);
        EditorGUI.ToolStripButton(paper, $"{id}_none", EditorIcons.Xmark_I, "Select None", false, () => _selection.Clear());

        paper.Box($"{id}_count").Height(24).Width(70)
            .Text($"{_selection.Count}/{_group.ProbePositions.Count}", font)
            .TextColor(EditorTheme.Ink400).FontSize(10f).Alignment(TextAlignment.MiddleCenter);

    }

    // --- probe ops ---

    private void AddProbe()
    {
        if (_group.IsNotValid()) return;
        Undo.RecordObject(_group, "Add Light Probe");
        Float3 world = _cam.IsValid()
            ? _cam.GameObject.Transform.Position + _cam.GameObject.Transform.Forward * 5f
            : _group.Transform.Position;
        _group.ProbePositions.Add(_group.Transform.InverseTransformPoint(world));
        _selection.Clear();
        _selection.Add(_group.ProbePositions.Count - 1);
    }

    private void DeleteSelected()
    {
        if (_group.IsNotValid() || _selection.Count == 0) return;
        Undo.RecordObject(_group, "Delete Light Probes");
        _selection.Sort();
        for (int k = _selection.Count - 1; k >= 0; k--)
        {
            int idx = _selection[k];
            if (idx >= 0 && idx < _group.ProbePositions.Count)
                _group.ProbePositions.RemoveAt(idx);
        }
        _selection.Clear();
    }

    private void DuplicateSelected()
    {
        if (_group.IsNotValid() || _selection.Count == 0) return;
        Undo.RecordObject(_group, "Duplicate Light Probes");
        var dup = new List<int>();
        var src = new List<int>(_selection);
        foreach (int i in src)
        {
            if (i < 0 || i >= _group.ProbePositions.Count) continue;
            _group.ProbePositions.Add(_group.ProbePositions[i]);
            dup.Add(_group.ProbePositions.Count - 1);
        }
        _selection.Clear();
        _selection.AddRange(dup);
    }

    private void SelectAll()
    {
        if (_group.IsNotValid()) return;
        _selection.Clear();
        for (int i = 0; i < _group.ProbePositions.Count; i++) _selection.Add(i);
    }

    // --- helpers ---

    private void ApplyWorldDelta(Float3 worldDelta)
    {
        Float4x4 l2w = _group!.Transform.LocalToWorldMatrix;
        Float4x4 w2l = _group.Transform.WorldToLocalMatrix;
        foreach (int i in _selection)
        {
            Float3 world = Float4x4.TransformPoint(_group.ProbePositions[i], l2w) + worldDelta;
            _group.ProbePositions[i] = Float4x4.TransformPoint(world, w2l);
        }
    }

    private Float3 SelectionCentroidWorld()
    {
        Float4x4 l2w = _group!.Transform.LocalToWorldMatrix;
        Float3 sum = Float3.Zero;
        foreach (int i in _selection) sum += Float4x4.TransformPoint(_group.ProbePositions[i], l2w);
        return sum / _selection.Count;
    }

    private void DrawProbes()
    {
        if (_group.IsNotValid()) return;
        Float4x4 l2w = _group.Transform.LocalToWorldMatrix;
        var selColor = new Color(0.3f, 0.6f, 1f, 1f);
        foreach (int i in _selection)
        {
            if (i < 0 || i >= _group.ProbePositions.Count) continue;
            Debug.DrawWireSphere(Float4x4.TransformPoint(_group.ProbePositions[i], l2w), 0.13f, selColor, 8);
        }
    }
}
