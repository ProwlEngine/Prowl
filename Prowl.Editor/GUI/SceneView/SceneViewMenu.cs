// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>
/// The scene view's right click menu. Besides its own commands it has the items of every
/// <see cref="ContextMenuItemsAttribute"/> method that takes a <see cref="SceneViewMenuTarget"/>, so anything can add to it,
/// and a live <see cref="SceneTool"/> can add items or replace it with its own. The main menu bar's Edit menu offers
/// the same editing commands, with the same labels and icons, acting on the focused panel.
/// </summary>
public static class SceneViewMenu
{
    /// <summary>The camera of the scene view the menu was opened in.</summary>
    public static EditorCamera? Camera { get; internal set; }

    /// <summary>The scene being edited in that view.</summary>
    public static Scene? Scene { get; private set; }

    /// <summary>Where the right click landed on a surface, or on the ground plane when it missed everything.</summary>
    public static Float3 Point { get; private set; }

    /// <summary>Opens the menu at the cursor. The object under the cursor is selected first unless it already is.</summary>
    internal static void Open(SceneToolContext ctx, Scene scene, EditorCamera camera, Float2 pointer, Float2 mouseLocal, Float2 panelSize)
    {
        Camera = camera;
        Scene = scene;
        Point = SceneViewPanel.GetDropPosition(scene, camera, mouseLocal, panelSize);

        SceneTool? picking = SceneToolManager.Live.FirstOrDefault(t => t.ReplacesSceneContextMenu);
        if (picking != null) ctx.CurrentTool = picking;
        if (picking == null || !picking.OnSceneContextPick(ctx, camera.ScreenPointToRay(mouseLocal, panelSize)))
        {
            GameObject? hit = SceneViewPanel.PickObjectAt(scene, camera, mouseLocal, panelSize, selecting: true);
            if (hit.IsValid() && !Selection.IsSelected(hit!)) Selection.Select(hit!);
        }
        // Scene items act on the selection themselves, and new objects go to the scene root rather than under it
        MenuContext.Set(null);

        Origami.ContextMenu(pointer.X, pointer.Y, builder =>
        {
            SceneTool? replacing = SceneToolManager.Live.FirstOrDefault(t => t.ReplacesSceneContextMenu);
            if (replacing != null)
            {
                ctx.CurrentTool = replacing;
                replacing.OnSceneContextMenu(ctx, builder);
                builder.Separator();
                builder.Submenu("Scene", sub => BuildScene(sub));
                return;
            }

            BuildScene(builder);
            foreach (SceneTool tool in SceneToolManager.Live)
            {
                ctx.CurrentTool = tool;
                tool.OnSceneContextMenu(ctx, builder);
            }
        });
    }

    private static void BuildScene(ContextBuilder builder)
    {
        bool any = AnySelected();
        builder.Submenu(Loc.Get("hierarchy.create"), sub => MenuItemAttribute.BuildContextMenu(sub, "GameObject", AtPoint));
        builder.Separator();

        Item(builder, "menu.edit.cut", Cut, any);
        Item(builder, "menu.edit.copy", Copy, any);
        Item(builder, "menu.edit.paste_here", PasteHere, GameObjectClipboard.HasContent);
        builder.Separator();

        Item(builder, "menu.edit.duplicate", Duplicate, any);
        Item(builder, "menu.edit.rename", Rename, any);
        Item(builder, "menu.edit.delete", Delete, any);
        builder.Separator();

        Item(builder, "menu.edit.select_parent", SelectParent, any);
        Item(builder, "menu.edit.select_children", SelectChildren, any);
        Item(builder, "menu.edit.deselect_all", Deselect, any);
        ContextMenus.AddItems(builder, new SceneViewMenuTarget([.. Selection.GetSelected<GameObject>()]));
        builder.Separator();

        Submenu(builder, "menu.edit.transform", sub =>
        {
            Item(sub, "menu.edit.snap_to_grid", SnapToGrid, any);
            Item(sub, "menu.edit.drop_to_ground", DropToGround, any);
            sub.Separator();
            Item(sub, "menu.edit.move_here", MoveHere, any);
            Item(sub, "menu.edit.move_to_view", MoveToView, any);
            Item(sub, "menu.edit.align_with_view", AlignWithView, any);
            sub.Separator();
            Item(sub, "menu.edit.reset_position", ResetPosition, any);
            Item(sub, "menu.edit.reset_rotation", ResetRotation, any);
            Item(sub, "menu.edit.reset_scale", ResetScale, any);
        });
        builder.Separator();

        Submenu(builder, "menu.view", sub =>
        {
            if (Camera != null) AddViewpointSubmenu(sub, Camera);
            Item(sub, "menu.edit.frame_selected", FrameSelected, any);
            sub.Separator();
            Item(sub, "scene.camera_orthographic", ToggleOrthographic, enabled: Camera is { Is2D: false }, on: Camera is { IsOrthographic: true });
            Item(sub, "menu.view.mode_2d", Toggle2D, on: Camera is { Is2D: true });
            sub.Separator();
            Item(sub, "menu.view.grid", ToggleGrid, on: Camera is { ShowGrid: true });
            Item(sub, "menu.view.gizmos", ToggleGizmos, on: Camera is { ShowGizmos: true });
        });
    }

    /// <summary>
    /// Runs a create item, then moves what it made onto the point that was right clicked, so it lands where the menu
    /// was opened rather than in front of the camera. Objects keep their places relative to each other.
    /// </summary>
    private static Action AtPoint(Action create) => () =>
    {
        Scene? scene = Scene;
        if (scene.IsNotValid())
        {
            create();
            return;
        }

        var before = new HashSet<GameObject>(scene!.Objects);
        create();

        List<GameObject> made = scene.Objects.Where(go => !before.Contains(go) && (go.Parent.IsNotValid() || before.Contains(go.Parent!))).ToList();
        if (made.Count == 0) return;

        Float3 offset = Point - made[0].Transform.Position;
        foreach (GameObject go in made) go.Transform.Position += offset;
    };

    // ================================================================
    //  Utilities
    // ================================================================

    private static List<GameObject> Selected() => HierarchyPanel.ExcludeNestedSelections([.. Selection.GetSelected<GameObject>()]);

    /// <summary>Whether any GameObject is selected.</summary>
    internal static bool AnySelected() =>Selection.GetSelected<GameObject>().Any();

    private static void Each(string name, Action<GameObject> change)
    {
        foreach (GameObject go in Selected())
        {
            Undo.RecordObject(go, name);
            change(go);
        }
    }

    /// <summary>Duplicates the selected objects.</summary>
    internal static void Duplicate()
    {
        foreach (GameObject copy in GameObjectClipboard.Duplicate(Selected())) Undo.RegisterCreatedObjectUndo(copy, "Duplicate");
    }

    /// <summary>Copies the selected objects to the clipboard, then deletes them.</summary>
    internal static void Cut()
    {
        Copy();
        Delete();
    }

    /// <summary>Copies the selected objects to the clipboard.</summary>
    internal static void Copy() => GameObjectClipboard.Copy(Selected());

    /// <summary>Starts renaming the selected objects in the Hierarchy, opening it first if it is not showing.</summary>
    internal static void Rename()
    {
        if (Selection.GetSelected<GameObject>().FirstOrDefault() is not { } first || !first.IsValid()) return;
        EditorApplication.Instance?.OpenPanel<HierarchyPanel>();
        HierarchyPanel.StartRenameGO(first, Selection.GetSelected<GameObject>());
    }

    /// <summary>Pastes the clipboard's objects where they were copied from.</summary>
    internal static void Paste()
    {
        foreach (GameObject go in GameObjectClipboard.Paste()) Undo.RegisterCreatedObjectUndo(go, "Paste");
    }

    /// <summary>Pastes the clipboard's objects, centred on the point that was right clicked.</summary>
    private static void PasteHere()
    {
        List<GameObject> pasted = GameObjectClipboard.Paste();
        if (pasted.Count == 0) return;

        Float3 centre = pasted.Aggregate(Float3.Zero, (sum, go) => sum + go.Transform.Position) / pasted.Count;
        foreach (GameObject go in pasted)
        {
            go.Transform.Position += Point - centre;
            Undo.RegisterCreatedObjectUndo(go, "Paste");
        }
    }

    /// <summary>Deletes the selected objects.</summary>
    internal static void Delete()
    {
        HierarchyPanel.DeleteGameObjects(Selected());
        Selection.Clear();
    }

    // ================================================================
    //  Main menu
    // ================================================================

    /// <summary>
    /// Adds the selection commands to the main Edit menu, after Undo and Redo. They go to
    /// <see cref="EditorApplication.EditTarget"/>, the focused panel, so they act on scene objects or assets depending
    /// on where the user is working.
    /// </summary>
    internal static void RegisterEditMenu(string edit)
    {
        // Each command's shortcut is registered as "Edit/" and the command's name; those with none show no keys.
        void Command(string key, EditCommand command) => Register(edit, key,
            () => { if (EditorApplication.Instance?.EditTarget is { } target && target.CanExecute(command)) target.Execute(command); },
            () => EditorApplication.Instance?.EditTarget?.CanExecute(command) ?? false,
            shortcut: $"Edit/{command}");

        Command("menu.edit.cut", EditCommand.Cut);
        Command("menu.edit.copy", EditCommand.Copy);
        Command("menu.edit.paste", EditCommand.Paste);
        MenuRegistry.RegisterSeparator(edit);

        Command("menu.edit.duplicate", EditCommand.Duplicate);
        Command("menu.edit.rename", EditCommand.Rename);
        Command("menu.edit.delete", EditCommand.Delete);
        MenuRegistry.RegisterSeparator(edit);

        Command("menu.edit.frame_selected", EditCommand.FrameSelected);
        MenuRegistry.RegisterSeparator(edit);

        Command("menu.edit.select_all", EditCommand.SelectAll);
        Register(edit, "menu.edit.deselect_all", Deselect, () => Selection.Count > 0);
        Command("menu.edit.select_parent", EditCommand.SelectParent);
        Command("menu.edit.select_children", EditCommand.SelectChildren);
    }

    /// <summary>Whether an Edit command can run on the selected scene objects.</summary>
    internal static bool CanExecute(EditCommand command) => command switch
    {
        EditCommand.Paste => GameObjectClipboard.HasContent,
        EditCommand.SelectAll => true,
        EditCommand.FrameSelected => HasView() && AnySelected(),
        _ => AnySelected(),
    };

    /// <summary>
    /// Runs an Edit command on the selected scene objects. Paste puts the objects back where they were copied from, and
    /// Frame Selected frames them in the active scene view.
    /// </summary>
    internal static void Execute(EditCommand command)
    {
        switch (command)
        {
            case EditCommand.Cut: Cut(); break;
            case EditCommand.Copy: Copy(); break;
            case EditCommand.Paste: Paste(); break;
            case EditCommand.Duplicate: Duplicate(); break;
            case EditCommand.Rename: Rename(); break;
            case EditCommand.Delete: Delete(); break;
            case EditCommand.FrameSelected: SceneViewPanel.ActiveCamera?.FocusSelection(); break;
            case EditCommand.SelectAll: SelectAll(); break;
            case EditCommand.SelectParent: SelectParent(); break;
            case EditCommand.SelectChildren: SelectChildren(); break;
        }
    }

    // ================================================================
    //  Labels and icons, shared by the main menu and the right click menu
    // ================================================================

    // Each command's icon, keyed by the locale key of its label. Toggles have none, as a menu shows a check mark in
    // place of the icon while the toggle is on.
    private static readonly Dictionary<string, string> s_icons = new(StringComparer.Ordinal)
    {
        ["menu.edit.duplicate"] = EditorIcons.Clone,
        ["menu.edit.cut"] = EditorIcons.Scissors,
        ["menu.edit.copy"] = EditorIcons.Copy,
        ["menu.edit.rename"] = EditorIcons.PenToSquare,
        ["menu.edit.paste"] = EditorIcons.Paste,
        ["menu.edit.paste_here"] = EditorIcons.Paste,
        ["menu.edit.delete"] = EditorIcons.Trash,
        ["menu.edit.select_all"] = EditorIcons.SquareCheck,
        ["menu.edit.select_parent"] = EditorIcons.TurnUp,
        ["menu.edit.select_children"] = EditorIcons.Sitemap,
        ["menu.edit.deselect_all"] = EditorIcons.SquareMinus,
        ["menu.edit.transform"] = EditorIcons.RulerCombined,
        ["menu.edit.snap_to_grid"] = EditorIcons.TableCells,
        ["menu.edit.drop_to_ground"] = EditorIcons.ArrowsDownToLine,
        ["menu.edit.move_here"] = EditorIcons.LocationDot,
        ["menu.edit.move_to_view"] = EditorIcons.LocationCrosshairs,
        ["menu.edit.align_with_view"] = EditorIcons.Camera,
        ["menu.edit.frame_selected"] = EditorIcons.MagnifyingGlassPlus,
        ["menu.view.viewpoint"] = EditorIcons.Eye,
        ["menu.view.top"] = EditorIcons.CircleArrowUp,
        ["menu.view.bottom"] = EditorIcons.CircleArrowDown,
        ["menu.view.front"] = EditorIcons.CircleDot,
        ["menu.view.back"] = EditorIcons.CircleXmark,
        ["menu.view.left"] = EditorIcons.CircleArrowLeft,
        ["menu.view.right"] = EditorIcons.CircleArrowRight,
    };

    private static string IconOf(string key) => s_icons.GetValueOrDefault(key, "");

    /// <summary>Adds a command to a main menu.</summary>
    private static void Register(string parent, string key, Action action, Func<bool>? isEnabled = null, Func<bool>? isChecked = null,
        string shortcut = "") =>
        MenuRegistry.Register($"{parent}/{Loc.Get(key)}", action, isEnabled: isEnabled, isChecked: isChecked, icon: IconOf(key),
            shortcut: shortcut);

    /// <summary>Adds a command to a right click menu.</summary>
    private static void Item(ContextBuilder builder, string key, Action action, bool enabled = true, bool on = false) =>
        builder.Item(Loc.Get(key), action, enabled, icon: IconOf(key), on: on);

    /// <summary>Adds the Viewpoint submenu, whose items turn a scene view's camera to look along one of the axes.</summary>
    internal static void AddViewpointSubmenu(ContextBuilder builder, EditorCamera camera)
    {
        void Look(ContextBuilder sub, string key, Action view) => Item(sub, key, () => { Camera = camera; view(); });

        Submenu(builder, "menu.view.viewpoint", viewpoint =>
        {
            Look(viewpoint, "menu.view.top", ViewTop);
            Look(viewpoint, "menu.view.bottom", ViewBottom);
            Look(viewpoint, "menu.view.front", ViewFront);
            Look(viewpoint, "menu.view.back", ViewBack);
            Look(viewpoint, "menu.view.left", ViewLeft);
            Look(viewpoint, "menu.view.right", ViewRight);
        });
    }

    /// <summary>Adds a submenu to a right click menu.</summary>
    private static void Submenu(ContextBuilder builder, string key, Action<ContextBuilder> build) =>
        builder.Submenu(Loc.Get(key), build, IconOf(key));

    private static bool HasView() => SceneViewPanel.ActiveCamera != null;



    /// <summary>Selects every object in the scenes being edited that the Hierarchy shows.</summary>
    internal static void SelectAll()
    {
        if (EditorSceneManager.EditedWorld is not { } world) return;
        Selection.ReplaceSelection(world.Objects.Where(go => !HierarchyPanel.IsHiddenInHierarchy(go)));
    }

    /// <summary>Selects the parents of the selected objects in their place.</summary>
    internal static void SelectParent()
    {
        List<GameObject> parents = Selected().Select(go => go.Parent).Where(p => p.IsValid()).Distinct().ToList()!;
        if (parents.Count == 0) return;
        Selection.Clear();
        foreach (GameObject parent in parents) Selection.AddToSelection(parent);
    }

    /// <summary>Selects the children of the selected objects in their place.</summary>
    internal static void SelectChildren()
    {
        List<GameObject> children = Selected().SelectMany(go => go.Children).ToList();
        if (children.Count == 0) return;
        Selection.Clear();
        foreach (GameObject child in children) Selection.AddToSelection(child);
    }

    internal static void Deselect() => Selection.Clear();

    /// <summary>Moves the selected objects, centred on the point that was right clicked.</summary>
    private static void MoveHere()
    {
        List<GameObject> selected = Selected();
        if (selected.Count == 0) return;
        Float3 centre = selected.Aggregate(Float3.Zero, (sum, go) => sum + go.Transform.Position) / selected.Count;
        Each("Move Here", go => go.Transform.Position += Point - centre);
    }

    /// <summary>Moves each selected object down onto the first surface below it.</summary>
    internal static void DropToGround()
    {
        Each("Drop to Ground", go =>
        {
            if (GroundBelow(go) is Float3 ground) go.Transform.Position = ground;
        });
    }

    /// <summary>Rounds each selected object's position to the move snap grid.</summary>
    internal static void SnapToGrid()
    {
        float step = SceneTools.MoveSnap;
        Each("Snap to Grid", go =>
        {
            Float3 p = go.Transform.Position;
            go.Transform.Position = new Float3(MathF.Round(p.X / step) * step, MathF.Round(p.Y / step) * step, MathF.Round(p.Z / step) * step);
        });
    }

    /// <summary>Moves the selected objects to the point the scene view is looking at.</summary>
    internal static void MoveToView()
    {
        if (Camera == null) return;
        Each("Move to View", go => go.Transform.Position = Camera.ViewFocusPoint);
    }

    /// <summary>Moves and turns the selected objects to match the scene view's camera.</summary>
    internal static void AlignWithView()
    {
        if (Camera == null) return;
        Transform view = Camera.Camera.GameObject.Transform;
        Each("Align With View", go => go.Transform.SetPositionAndRotation(view.Position, view.Rotation));
    }

    internal static void ResetPosition() => Each("Reset Position", go => go.Transform.LocalPosition = Float3.Zero);

    internal static void ResetRotation() => Each("Reset Rotation", go => go.Transform.LocalRotation = Quaternion.Identity);

    internal static void ResetScale() => Each("Reset Scale", go => go.Transform.LocalScale = Float3.One);

    internal static void FrameSelected() => Camera?.FocusSelection();

    internal static void ViewTop() => Look(new Float3(0, -1, 0));

    internal static void ViewBottom() => Look(new Float3(0, 1, 0));

    internal static void ViewFront() => Look(new Float3(0, 0, 1));

    internal static void ViewBack() => Look(new Float3(0, 0, -1));

    internal static void ViewLeft() => Look(new Float3(1, 0, 0));

    internal static void ViewRight() => Look(new Float3(-1, 0, 0));

    internal static void ToggleOrthographic() => Camera?.ToggleProjection();

    internal static void Toggle2D() => Camera?.Set2D(!Camera.Is2D);

    internal static void ToggleGrid()
    {
        if (Camera != null) Camera.ShowGrid = !Camera.ShowGrid;
    }

    internal static void ToggleGizmos()
    {
        if (Camera != null) Camera.ShowGizmos = !Camera.ShowGizmos;
    }

    /// <summary>Turns the camera to look along <paramref name="forward"/>, as the view cube does.</summary>
    private static void Look(Float3 forward)
    {
        if (Camera == null) return;
        float yaw = MathF.Atan2(forward.X, forward.Z) * (180f / MathF.PI);
        float pitch = MathF.Asin(-forward.Y) * (180f / MathF.PI);
        Camera.SetOrientation(yaw, pitch);
    }

    /// <summary>The first surface straight below an object that is not part of it.</summary>
    private static Float3? GroundBelow(GameObject go)
    {
        var ray = new Ray(go.Transform.Position + Float3.UnitY * 0.01f, -Float3.UnitY);
        float best = float.MaxValue;
        if (go.Scene is not { } scene) return null;
        foreach (GameObject other in scene.Objects)
        {
            if (IsWithin(other, go) || !other.EnabledInHierarchy || other.IsHiddenInSceneView) continue;
            MeshRenderer renderer = other.GetComponent<MeshRenderer>();
            if (renderer.IsValid() && renderer.Raycast(ray, out float distance) && distance < best) best = distance;
        }
        return best < float.MaxValue ? ray.Origin + ray.Direction * best : null;
    }

    private static bool IsWithin(GameObject candidate, GameObject root)
    {
        for (GameObject? current = candidate; current.IsValid(); current = current!.Parent)
            if (ReferenceEquals(current, root)) return true;
        return false;
    }
}
