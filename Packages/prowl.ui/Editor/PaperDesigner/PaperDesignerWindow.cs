// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.Inspector;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

using Color = System.Drawing.Color;

namespace Prowl.Editor.PaperDesigner;

/// <summary>The design editor for one <see cref="Screen"/> or <see cref="UIComponent"/> asset, editing it in place through the editor's undo.</summary>
public sealed class PaperDesignerWindow : DockPanel, IEditCommandTarget
{
    private static readonly List<PaperDesignerWindow> s_open = [];

    private Guid _guid;
    private UIAsset? _design;
    private Designer? _designer;
    private int _seenContent = -1;
    private Rect _rect;

    public PaperDesignerWindow() => s_open.Add(this);

    [MenuItem("Window/Paper Designer", priority: 14)]
    private static void OpenEmpty() => EditorApplication.Instance?.TogglePanel<PaperDesignerWindow>();

    public override string Title => _design.IsValid()
        ? $"Paper Designer: {_design!.Name}{(EditorUtility.IsDirty(_design) ? " *" : "")}"
        : "Paper Designer";

    /// <summary>Whether an Edit command can run on the selected layers of the design being edited.</summary>
    /// <param name="command">The command to check.</param>
    /// <returns><c>true</c> if the command can run; otherwise <c>false</c>.</returns>
    public bool CanExecute(EditCommand command) => _designer?.CanEdit(command) ?? false;

    /// <summary>Runs an Edit command on the selected layers of the design being edited.</summary>
    /// <param name="command">The command to run.</param>
    public void Execute(EditCommand command) => _designer?.Edit(command);

    public override string Icon => EditorIcons.PenRuler;

    /// <summary>Shows a design in the window already editing it, or in a new one.</summary>
    public static void OpenFor(Guid guid)
    {
        PaperDesignerWindow? window = s_open.Find(w => w._guid == guid) ?? s_open.Find(w => w._guid == Guid.Empty);
        if (window != null)
        {
            if (window._guid != guid) window.Load(guid);
            EditorApplication.Instance?.FocusPanelInstance(window);
            return;
        }

        window = new PaperDesignerWindow();
        window.Load(guid);
        EditorApplication.Instance?.OpenPanelInstance(window, 1400, 860);
    }

    /// <summary>The editor of a design in an open window, for undo steps that land on it.</summary>
    internal static Designer? DesignerFor(UIAsset design)
        => s_open.Find(w => ReferenceEquals(w._design, design))?._designer;

    public override bool SerializeState(JsonObject state)
    {
        if (_guid == Guid.Empty) return false;
        state["design"] = _guid.ToString();
        return true;
    }

    public override void RestoreState(JsonObject state)
    {
        if (state["design"]?.GetValue<string>() is { } text && Guid.TryParse(text, out Guid guid)) Load(guid);
    }

    public override void OnClosed() => s_open.Remove(this);

    /// <summary>An unsaved design asks first: Save writes it, Don't Save puts the file's version back and drops its undo steps, Cancel keeps the window.</summary>
    public override bool OnCloseRequested(Action close)
    {
        if (_design.IsNotValid() || !EditorUtility.IsDirty(_design)) return true;
        UIAsset design = _design!;
        SaveManager.AskToSave([design.Name], null,
            save: () =>
            {
                EditorUtility.SaveAsset(design);
                close();
            },
            discard: () =>
            {
                EditorUtility.RevertAsset(design);
                close();
            });
        return false;
    }

    private void Load(Guid guid)
    {
        _guid = guid;
        _design = null;
        _designer = null;
        _seenContent = -1;
        Resolve();
    }

    private void Resolve()
    {
        if (_guid == Guid.Empty) return;
        if (_design is { IsLoaded: true } current)
        {
            if (current.ContentVersion == _seenContent) return;
            _seenContent = current.ContentVersion;
            _designer?.Reload();
            return;
        }

        _design = AssetDatabase.Load<UIAsset>(_guid);
        if (_design is not { IsLoaded: true })
        {
            _design = null;
            _designer = null;
            return;
        }
        _seenContent = _design.ContentVersion;
        _designer = new Designer(_design);
    }

    public override void OnGUI(Paper paper, float width, float height)
    {
        Resolve();

        if (_designer == null)
        {
            paper.Box("pdw_empty").Width(UnitValue.Stretch()).Height(UnitValue.Stretch())
                .Text("Double click a Screen or UI Component asset to edit it here.", EditorTheme.DefaultFont!)
                .TextColor(Origami.Current.Ink.C300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
            return;
        }

        Float2 pointer = paper.PointerPos;
        bool hovered = pointer.X >= _rect.Min.X && pointer.Y >= _rect.Min.Y && pointer.X <= _rect.Max.X && pointer.Y <= _rect.Max.Y;

        using (paper.Box("pdw_root").Width(width).Height(height).OnPostLayout((_, r) => _rect = r).Enter())
            _designer.Render(paper, width, height, EditorApplication.IsFocused(this));

        if (hovered && DragDrop.AcceptDrop<AssetDragPayload>(true) is { } drop) _designer.AddAssets(drop.AssetGuids);
    }
}

internal sealed record DesignSnapshot(DesignDocument Doc, List<string> Selection);

/// <summary>One design edit in the editor's undo history. The state after it is taken when it is first undone.</summary>
internal sealed class DesignEdit(UIAsset design, DesignSnapshot before) : IUndoOperation
{
    private DesignSnapshot? _after;

    /// <summary>True until undone, while later changes under the same key may still join it.</summary>
    public bool Open = true;

    public string Name => $"Edit {design.Name}";

    public IReadOnlyList<UndoOwner> Owners { get; } = [UndoOwner.Of(design)];

    public void Undo()
    {
        Open = false;
        _after ??= Capture();
        Apply(before);
    }

    public void Redo()
    {
        Open = false;
        if (_after != null) Apply(_after);
    }

    private DesignSnapshot Capture()
        => PaperDesignerWindow.DesignerFor(design)?.Snapshot() ?? new DesignSnapshot(design.BuildDocument(live: false), []);

    private void Apply(DesignSnapshot snapshot)
    {
        if (PaperDesignerWindow.DesignerFor(design) is { } designer) designer.Restore(snapshot);
        else
        {
            design.WriteBack(snapshot.Doc.Clone());
            design.MarkChanged();
        }
    }
}

/// <summary>The designer's own settings: the preview devices its canvas shows every screen on.</summary>
[EditorPreferences("Paper Designer", EditorIcons.PenRuler, order: 40)]
public sealed class PaperDesignerPreferences : EditorPreferences
{
    public List<Device> Devices =
    [
        new Device { Name = "Desktop 16:9", Width = 1920, Height = 1080 },
        new Device { Name = "Ultrawide 21:9", Width = 3440, Height = 1440 },
        new Device { Name = "Phone portrait", Width = 1179, Height = 2556, SafeTop = 177, SafeBottom = 102 },
        new Device { Name = "Tablet 4:3", Width = 2048, Height = 1536, Shown = false },
        new Device { Name = "Steam Deck", Width = 1280, Height = 800, Shown = false },
        new Device { Name = "Laptop", Width = 1366, Height = 768, Shown = false },
        new Device { Name = "4K", Width = 3840, Height = 2160, Shown = false },
        new Device { Name = "Phone landscape", Width = 2556, Height = 1179, Shown = false, SafeLeft = 177, SafeRight = 177, SafeBottom = 63 },
    ];
}

/// <summary>The inspector for a screen or component: what it holds and a button to edit it.</summary>
public abstract class UIAssetEditor : AssetImporterEditor
{
    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;

        using (paper.Row($"{id}_open").Width(UnitValue.Stretch()).Height(34)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.Spacing, m.SpacingMedium).Enter())
        {
            paper.Box($"{id}_openBtn").Width(UnitValue.Stretch()).Height(30)
                .Rounded(m.SmallRounding).BackgroundColor(EditorTheme.Accent)
                .Hovered.BackgroundColor(EditorTheme.AccentBright).End()
                .Text("Open Designer", font).TextColor(Color.White)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter)
                .OnClick(0, (_, _) => PaperDesignerWindow.OpenFor(entry.Guid));
        }

        if (asset is not UIAsset design) return;
        EditorGUI.Note(paper, $"{id}_sum",
            $"{design.Root.Walk().Count() - 1} layers, {design.AllComponents().Count} components, {design.Images.Count} images, {design.Fonts.Count} fonts, {design.EventNames().Count} events");
    }
}

[CustomAssetEditor(typeof(Screen))]
public sealed class ScreenAssetEditor : UIAssetEditor
{
    [AssetDoubleClickHandler(".screen")]
    private static bool OnDoubleClick(string relativePath, Guid guid)
    {
        PaperDesignerWindow.OpenFor(guid);
        return true;
    }
}

[CustomAssetEditor(typeof(UIComponent))]
public sealed class UIComponentAssetEditor : UIAssetEditor
{
    [AssetDoubleClickHandler(".uicomponent")]
    private static bool OnDoubleClick(string relativePath, Guid guid)
    {
        PaperDesignerWindow.OpenFor(guid);
        return true;
    }
}
