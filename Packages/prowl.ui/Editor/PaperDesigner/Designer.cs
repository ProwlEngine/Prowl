// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Color = Prowl.Vector.Color;
using Gradient = Prowl.PaperUI.Gradient;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.PaperDesigner;

internal enum Tool { Select, Frame, Rectangle, Text, Image, Input, Hand }

internal static class Icons
{
    public static readonly IOrigamiIcon Move = new SvgIcon("M3.5 2.5l9 5-4 1.2-1.6 4z", fill: true);
    public static readonly IOrigamiIcon Frame = new SvgIcon("M5 2v12M11 2v12M2 5h12M2 11h12");
    public static readonly IOrigamiIcon Rect = new SvgIcon("M3 3.5h10v9H3z");
    public static readonly IOrigamiIcon Text = new SvgIcon("M3.5 4.5V3h9v1.5M8 3v10M6 13h4");
    public static readonly IOrigamiIcon Image = OrigamiIconSet.Image;
    public static readonly IOrigamiIcon Input = new SvgIcon("M2 4.5h12v7H2zM5 6.5v3");
    public static readonly IOrigamiIcon Hand = new SvgIcon("M5 8V4a1 1 0 0 1 2 0v3M7 7V3a1 1 0 0 1 2 0v4M9 7V4a1 1 0 0 1 2 0v5M5 8a1 1 0 0 0-2 0v1c0 3 2 5 4.5 5S12 12 12 9.5V6a1 1 0 0 0-1 0");
    public static readonly IOrigamiIcon Play = new SvgIcon("M5 3l8 5-8 5z", fill: true);
    public static readonly IOrigamiIcon Stop = new SvgIcon("M4 4h8v8H4z", fill: true);
    public static readonly IOrigamiIcon Restart = new SvgIcon("M3 8a5 5 0 1 0 1.5-3.5M3 2.5V5h2.5");
    public static readonly IOrigamiIcon Lock = new SvgIcon("M4 7.5h8v6H4zM6 7.5V5.5a2 2 0 0 1 4 0v2");
    public static readonly IOrigamiIcon Unlock = new SvgIcon("M4 7.5h8v6H4zM6 7.5V5.5a2 2 0 0 1 3.8-.9");
    public static readonly IOrigamiIcon Eye = OrigamiIconSet.Eye;
    public static readonly IOrigamiIcon EyeOff = OrigamiIconSet.EyeOff;
    public static readonly IOrigamiIcon Plus = OrigamiIconSet.Plus;
    public static readonly IOrigamiIcon Trash = OrigamiIconSet.Trash;
    public static readonly IOrigamiIcon Duplicate = OrigamiIconSet.Duplicate;
    public static readonly IOrigamiIcon Screen = new SvgIcon("M2 3h12v8H2zM6 14h4M8 11v3");
    public static readonly IOrigamiIcon Row = new SvgIcon("M2 8h11M10 5l3 3-3 3");
    public static readonly IOrigamiIcon Column = new SvgIcon("M8 2v11M5 10l3 3 3-3");
    public static readonly IOrigamiIcon Grid = OrigamiIconSet.Grid;
    public static readonly IOrigamiIcon Overlay = OrigamiIconSet.Layers;
    public static readonly IOrigamiIcon AlignLeft = new SvgIcon("M2.5 2v12M5 5h8M5 10h5");
    public static readonly IOrigamiIcon AlignHCenter = new SvgIcon("M8 2v12M4 5h8M5.5 10h5");
    public static readonly IOrigamiIcon AlignRight = new SvgIcon("M13.5 2v12M3 5h8M6 10h5");
    public static readonly IOrigamiIcon AlignTop = new SvgIcon("M2 2.5h12M5 5v8M10 5v5");
    public static readonly IOrigamiIcon AlignVCenter = new SvgIcon("M2 8h12M5 4v8M10 5.5v5");
    public static readonly IOrigamiIcon AlignBottom = new SvgIcon("M2 13.5h12M5 3v8M10 6v5");
    public static readonly IOrigamiIcon Component = new SvgIcon("M8 2l3 3-3 3-3-3zM8 8l3 3-3 3-3-3z");
    public static readonly IOrigamiIcon Reset = new SvgIcon("M4 4l8 8M12 4l-8 8");

    public static IOrigamiIcon For(NodeKind kind) => kind switch
    {
        NodeKind.Text => Text,
        NodeKind.Image => Image,
        NodeKind.Input => Input,
        _ => Frame,
    };
}

internal sealed class Clip
{
    public readonly List<DesignNode> Nodes = new();
    public readonly HashSet<string> SourceIds = new();
    /// <summary>The component assets the copied instances copy, so a paste into another screen can load them.</summary>
    public readonly List<UIComponent> Components = new();
}

/// <summary>A Figma style WYSIWYG editor for Paper game UI.</summary>
internal sealed partial class Designer
{
    private Paper _ui;
    private readonly UIAsset _design;
    private int _componentsSeen;
    private readonly DesignAssets _assets = new();
    private readonly DesignRenderer _renderer;

    public DesignDocument Doc;
    private readonly List<string> _selection = new();
    private Tool _tool = Tool.Select;

    private string _editBreakpoint;
    private bool _docDirty = true;
    private UiState _editState = UiState.Normal;

    private bool _preview;
    private readonly UiRuntime _runtime = new();
    private int _previewDevice;

    private float _leftWidth = 300, _rightWidth = 370;
    private float _width, _height;
    private string _status = "";
    private float _statusTime;

    private DesignEdit _edit;
    // True from an edit recorded here while a mouse button is held until it is let go, the drags that change values every frame
    private bool _dragging;
    private string _historyKey;
    private double _historyTime;
    private static Clip s_clipboard;

    private static OrigamiTheme T => Origami.Current;

    /// <summary>An editor theme colour as a canvas colour.</summary>
    private static Color Th(System.Drawing.Color color) => EditorTheme.ToColor32(color);

    /// <summary>A text size written against a 13 pixel body, scaled to the editor's small font.</summary>
    private static float Fs(float size) => size * EditorTheme.FontSizeSmall / 13f;
    private static Color Accent => Th(EditorTheme.Accent);
    private static Color OverrideTint => Th(EditorTheme.Amber400);
    private static Color StateTint => Th(EditorTheme.Purple300);
    private const float TopBarHeight = 46, StatusHeight = 26;

    private static FontFile UiFont => T.Font;
    private static FontFile UiMedium => T.FontMedium ?? T.Font;
    private static FontFile UiSemi => T.FontSemiBold ?? T.Font;
    private static FontFile UiMono => T.FontMono ?? T.Font;

    public Designer(UIAsset asset)
    {
        _design = asset;
        _renderer = new DesignRenderer(_assets);
        RefreshAssets();
        Doc = BuildLive();
        _componentsSeen = _design.ComponentsFingerprint();
        _runtime.CanNavigate = id => id == Screen.Id || FindScreenAsset(id).IsValid();
        _runtime.OnEvent += name =>
        {
            _events.Add($"{DateTime.Now:T}  {name}");
            Status($"Event sent: {name}");
        };
    }

    public DesignScreen Screen => Doc.Screens[0];

    /// <summary>True while a component asset is open, whose root is the one frame on the canvas.</summary>
    private bool EditingComponent => _design is UIComponent;

    private static UISettings Settings => EditorRegistries.GetSettings<UISettings>();
    private static PaperDesignerPreferences Prefs => Preferences.Get<PaperDesignerPreferences>();

    // The asset's own tree and variables, the project's breakpoints and the designer's devices, all edited in place
    private DesignDocument BuildLive()
    {
        DesignDocument doc = _design.BuildDocument(live: true);
        doc.Breakpoints = Settings.Breakpoints;
        doc.Devices = Prefs.Devices;
        return doc;
    }

    public IEnumerable<DesignNode> Selected
    {
        get
        {
            foreach (var id in _selection)
            {
                var n = Doc.FindNode(id);
                if (n != null) yield return n;
            }
        }
    }

    public DesignNode Primary => _selection.Count > 0 ? Doc.FindNode(_selection[^1]) : null;

    private void Status(string text)
    {
        _status = text;
        _statusTime = 3f;
    }

    #region Frame

    public void Render(Paper paper, float width, float height, bool shortcuts)
    {
        _ui = paper;
        _width = width;
        _height = height;
        _statusTime -= _ui.DeltaTime;
        int components = _design.ComponentsFingerprint();
        if (components != _componentsSeen)
        {
            _componentsSeen = components;
            Reload();
        }
        // The project's breakpoints and the designer's devices can be replaced from outside, so the document always reads the live lists
        Doc.Breakpoints = Settings.Breakpoints;
        Doc.Devices = Prefs.Devices;
        if (!ReferenceEquals(ScreenBreakpoints.All, Settings.Breakpoints)) Settings.Apply();
        // A drag records once and keeps changing values every frame it is held
        if (_dragging && !_ui.IsPointerDown(PaperMouseBtn.Left)) _dragging = false;
        bool edited = _docDirty;
        if (_docDirty || _dragging)
        {
            ComponentSync.Sync(Doc);
            _runtime.Variables.Touch();
            _design.WriteBack(Doc);
            _design.MarkChanged();
            if (_sharedDirty) SaveShared();
            _docDirty = false;
        }
        if (edited)
        {
            Doc.Reindex();
            _selection.RemoveAll(id => Doc.FindNode(id) == null);
        }

        if (shortcuts) HandleShortcuts();

        using (_ui.Column("app").Width(width).Height(height).Enter())
        {
            TopBar();
            using (_ui.Row("body").Height(UnitValue.Stretch()).Enter())
            {
                if (!_preview) LeftPanel();
                CanvasArea();
                if (_preview) PreviewPanel();
                if (!_preview) RightPanel();
            }
            StatusBar();
        }
    }

    private ElementBuilder Label(string id, string text, float size = 12, Color? color = null, FontFile font = null, int intId = 0)
    {
        return _ui.Box(id, intId)
            .Width(UnitValue.Auto).Height(UnitValue.Auto)
            .Text(text, font ?? UiFont).FontSize(Fs(size)).TextColor(color ?? T.Ink.C500)
            .Alignment(TextAlignment.MiddleLeft).IsNotInteractable();
    }

    private void Divider(string id, bool vertical, int intId = 0)
    {
        var b = _ui.Box(id, intId).BackgroundColor(Th(EditorTheme.BorderSoft)).IsNotInteractable();
        if (vertical) b.Width(1).Height(UnitValue.Stretch());
        else b.Height(1).Width(UnitValue.Stretch());
    }

    private void OptionButtons()
    {
        Origami.IconButton(_ui, "viewOptions", OrigamiGlyphs.Sliders, () => Origami.ContextMenu(_ui.PointerPos.X, _ui.PointerPos.Y, ViewMenu))
            .Tooltip("View options").Ghost().Height(30).Show();
    }

    private void ViewMenu(ContextBuilder m)
    {
        m.Item("Zoom to fit", ZoomToFit, shortcut: Keys("ZoomToFit"))
         .Item("Zoom to selection", ZoomToSelection, enabled: _selection.Count > 0, shortcut: Keys("ZoomToSelection"))
         .Item("Zoom to 100%", () => SetZoom(1f), shortcut: Keys("ZoomReset"))
         .Separator()
         .Header("Devices");
        foreach (var d in Doc.Devices)
        {
            var device = d;
            m.Toggle($"{device.Name}  {device.Width:0}x{device.Height:0}", () => { RecordShared("devices"); device.Shown = !device.Shown; }, () => device.Shown);
        }
        m.Separator()
         .Toggle("Show layout padding", () => _showPadding = !_showPadding, () => _showPadding)
         .Toggle("Snapping", () => _snapping = !_snapping, () => _snapping)
         .Toggle("Play idle animations", () => _animateInEditor = !_animateInEditor, () => _animateInEditor)
         .Toggle("Scroll pans, Ctrl scroll zooms", () => _scrollPans = !_scrollPans, () => _scrollPans)
         .Toggle("Show safe areas", () => _showSafeArea = !_showSafeArea, () => _showSafeArea);
    }

    private void TopBar()
    {
        using (_ui.Row("topbar").Height(TopBarHeight).Padding(10, 0).Gap(8)
            .AlignItems(LayoutAlignment.Center).Enter())
        {
            if (!_preview)
            {
                Origami.IconToolbar(_ui, "tools", (int)_tool, i => SetTool((Tool)i))
                    .Item(Icons.Move, ShortcutManager.GetTooltip("Move", "PaperDesigner/ToolSelect"))
                    .Item(Icons.Frame, ShortcutManager.GetTooltip("Frame", "PaperDesigner/ToolFrame"))
                    .Item(Icons.Rect, ShortcutManager.GetTooltip("Rectangle", "PaperDesigner/ToolRectangle"))
                    .Item(Icons.Text, ShortcutManager.GetTooltip("Text", "PaperDesigner/ToolText"))
                    .Item(Icons.Image, ShortcutManager.GetTooltip("Image", "PaperDesigner/ToolImage"))
                    .Item(Icons.Input, ShortcutManager.GetTooltip("Text input", "PaperDesigner/ToolInput"))
                    .Item(Icons.Hand, ShortcutManager.GetTooltip("Hand", "PaperDesigner/ToolHand"))
                    .ButtonSize(30)
                    .Show();

                _ui.Box("sp1").Width(UnitValue.Stretch()).IsNotInteractable();
                ContextBar();
                _ui.Box("sp2").Width(UnitValue.Stretch()).IsNotInteractable();

                Origami.Dropdown(_ui, "zoom", -1, i => SetZoom(new[] { 0.1f, 0.25f, 0.5f, 1f, 2f }[i]),
                        new[] { "10%", "25%", "50%", "100%", "200%" })
                    .Placeholder($"{_zoom * 100:0}%").Width(80).Height(30).Show();
                OptionButtons();
                Origami.Button(_ui, "preview", "Preview", StartPreview).LeadingIcon(Icons.Play).Primary().Height(30).Show();
            }
            else
            {
                Label("previewTitle", "Prototype preview", 13, T.Ink.C600, UiSemi);
                _ui.Box("sp1").Width(UnitValue.Stretch()).IsNotInteractable();
                var devices = CanvasDevices;
                Origami.Dropdown(_ui, "pdev", _previewDevice, i => _previewDevice = i, devices.Select(d => $"{d.Name}  {d.Width:0}x{d.Height:0}").ToArray())
                    .Width(240).Height(30).Show();
                Origami.Button(_ui, "restart", "Restart", () => _runtime.Reset(Screen.Id)).LeadingIcon(Icons.Restart).Height(30).Show();
                OptionButtons();
                Origami.Button(_ui, "exitPreview", "Exit preview", () => _preview = false).LeadingIcon(Icons.Stop).Height(30).Show();
            }
        }
        Divider("topLine", false);
    }

    private void ContextBar()
    {
        using (_ui.Row("context").Width(UnitValue.Auto).Height(32).Gap(6).AlignItems(LayoutAlignment.Center).Enter())
        {
            Label("ctxLabel", "Editing", 13, T.Ink.C300);

            var names = new List<string> { "All sizes" };
            names.AddRange(Doc.Breakpoints.Select(b => string.IsNullOrWhiteSpace(b.Name) ? "Unnamed" : b.Name));
            var ids = new List<string> { null };
            ids.AddRange(Doc.Breakpoints.Select(b => b.Id));
            int index = ids.IndexOf(_editBreakpoint);
            Origami.Dropdown(_ui, "ctxBp", Math.Max(0, index), i => _editBreakpoint = ids[i], names)
                .Width(130).Height(30).Show();

            Origami.ButtonGroup(_ui, "ctxState", (int)_editState, i => _editState = (UiState)i)
                .Item("Normal").Item("Hover").Item("Pressed").Item("Focus")
                .Height(30).Show();

            if (_editBreakpoint != null || _editState != UiState.Normal)
            {
                var tint = _editState != UiState.Normal ? StateTint : OverrideTint;
                Label("ctxBadge", "Overrides", 12, Color.White, UiSemi)
                    .Padding(8, 3).Rounded(10).BackgroundColor(tint);
            }
        }
    }

    private void StatusBar()
    {
        Divider("statusLine", false);
        using (_ui.Row("status").Height(StatusHeight).Padding(12, 0).Gap(16).AlignItems(LayoutAlignment.Center).Enter())
        {
            string left = _statusTime > 0 ? _status : _preview
                ? "Interact with the screen like a player would. Esc exits the preview."
                : ToolHint();
            Label("statusText", left, 12, T.Ink.C300);
            _ui.Box("statusSp").Width(UnitValue.Stretch()).IsNotInteractable();
            var screen = Screen;
            Label("statusScreen", $"{screen.Name}  |  reference {screen.ReferenceWidth:0}x{screen.ReferenceHeight:0}  |  {(screen.ScaleMode == ScaleMode.ScaleWithScreen ? $"scale with screen, match {screen.Match:0.00}" : "constant pixel size")}", 12, T.Ink.C300);
            Label("statusSel", _selection.Count == 0 ? "Nothing selected" : $"{_selection.Count} selected", 12, T.Ink.C300);
        }
    }

    private string ToolHint() => _tool switch
    {
        Tool.Frame or Tool.Rectangle => "Drag on a screen to draw. Drawing inside an auto layout frame adds to its flow.",
        Tool.Text => "Click to place text, or drag to make a fixed width text box.",
        Tool.Image => "Drag to place an image. Drop png files onto the window to import them.",
        Tool.Input => "Drag to place a text input that works in the preview.",
        Tool.Hand => "Drag to pan. Scroll to zoom.",
        _ => "Click to select, double click to go inside, Ctrl click for deep select. Space or middle drag pans, scroll zooms.",
    };

    #endregion

    #region History

    /// <summary>Snapshots the document before a change. Calls sharing a key within a short window merge into one undo step.</summary>
    public void Record(string key = null)
    {
        _docDirty = true;
        _dragging = _ui != null && _ui.IsPointerDown(PaperMouseBtn.Left);
        _design.MarkChanged();
        double now = _ui?.Time ?? 0;
        if (key != null && key == _historyKey && now - _historyTime < 0.8 && _edit is { Open: true })
        {
            _historyTime = now;
            return;
        }
        _historyKey = key;
        _historyTime = now;
        if (_edit != null) _edit.Open = false;
        _edit = new DesignEdit(_design, Snapshot());
        Undo.RegisterOperation(_edit);
        EditorUtility.SetDirty(_design);
    }

    /// <summary>
    /// Like <see cref="Record"/>, for an edit to the project's breakpoints or the designer's devices, which their own undo
    /// records keep, so undoing an edit to this asset never brings back an old list.
    /// </summary>
    private void RecordShared(string key = null)
    {
        Record(key);
        Undo.RecordObject(Settings, UndoOwner.OfSettings(typeof(UISettings)), "Edit Breakpoints");
        Undo.RecordObject(Prefs, UndoOwner.None, "Edit Preview Devices");
        _sharedDirty = true;
    }

    internal DesignSnapshot Snapshot() => new(Doc.CloneOwn(), new List<string>(_selection));

    internal void Restore(DesignSnapshot snapshot)
    {
        ReplaceDocument(snapshot.Doc.CloneOwn());
        // Components come from their assets as they are now, not as they were when the snapshot was taken
        Doc.ClearComponents();
        List<UIComponent> components = _design.AllComponents(out bool missing);
        foreach (UIComponent component in components)
        {
            Doc.AddComponent(component, component.Root.Clone(false));
            foreach (Variable variable in component.Variables) Doc.ComponentVariables.Add(variable.Clone());
        }
        Doc.HasMissingComponents = Doc.HasMissingComponents || missing;
        Doc.Reindex();
        _docDirty = true;
        _textEditId = null;
        _renamingId = null;
        _selection.Clear();
        _selection.AddRange(snapshot.Selection);
        _historyKey = null;
        _edit = null;
        _drag = DragMode.None;
    }

    /// <summary>Picks the document up again after the asset was refilled from disk.</summary>
    internal void Reload()
    {
        Doc = null;
        ReplaceDocument(BuildLive());
        _docDirty = true;
        _historyKey = null;
        _edit = null;
        _drag = DragMode.None;
        RefreshAssets();
    }

    /// <summary>Rebuilds the font and image lookup from the asset's tables.</summary>
    internal void RefreshAssets()
    {
        DesignAssets built = _design.BuildAssets();
        _assets.DefaultFont = built.DefaultFont;
        _assets.Fonts.Clear();
        _assets.Images.Clear();
        _assets.Fallbacks.Clear();
        _assets.Fallbacks.AddRange(built.Fallbacks);
        foreach (var (name, font) in built.Fonts) _assets.Fonts[name] = font;
        foreach (var (name, image) in built.Images) _assets.Images[name] = image;
    }

    // Swaps in another document, keeping the device being edited and dropping a breakpoint it no longer has
    private void ReplaceDocument(DesignDocument doc)
    {
        int device = Doc == null ? -1 : Doc.Devices.IndexOf(_activeDevice);
        doc.Breakpoints = Settings.Breakpoints;
        doc.Devices = Prefs.Devices;
        Doc = doc;
        _design.WriteBack(doc);
        _design.MarkChanged();
        _activeDevice = device >= 0 && device < Doc.Devices.Count ? Doc.Devices[device] : null;
        if (_editBreakpoint != null && Doc.FindBreakpoint(_editBreakpoint) == null) _editBreakpoint = null;
    }

    private bool _sharedDirty;

    /// <summary>Saves the breakpoints and devices after an edit made here changed them.</summary>
    private void SaveShared()
    {
        _sharedDirty = false;
        Settings.Apply();
        foreach (EditorRegistries.SettingsEntry entry in EditorRegistries.SettingsEntries)
            if (entry.Type == typeof(UISettings)) EditorRegistries.SaveSettings(entry);
        Preferences.Changed(Preferences.SectionOf(Prefs));
    }

    #endregion

    #region Properties

    public T Value<T>(DesignNode node, P p) => DesignRenderer.ResolveFor<T>(node, p, _editBreakpoint, _editState);

    public bool IsOverridden(DesignNode node, P p) =>
        (_editBreakpoint != null || _editState != UiState.Normal) && node.FindLayer(_editBreakpoint, _editState)?.Values.ContainsKey(p) == true;

    /// <summary>Writes a property into the layer for the current breakpoint and state.</summary>
    public void SetProp(DesignNode node, P p, object value)
    {
        node.GetOrCreateLayer(_editBreakpoint, _editState).Values[p] = value;
        MarkOverride(node, p);
        if (ComponentSync.InsideComponent(node)) _docDirty = true;
    }

    public void SetPropAll(P p, object value, string key = null)
    {
        Record(key ?? "prop:" + p + string.Join(",", _selection));
        foreach (var n in Selected) SetProp(n, p, value);
    }

    /// <summary>Changes part of a compound value on every selected layer, starting from each layer's own value.</summary>
    public void MutateAll<T>(P p, Func<T, T> change, string key)
    {
        Record(key + string.Join(",", _selection));
        foreach (var n in Selected) SetProp(n, p, change(Value<T>(n, p)));
    }

    public void ClearOverride(DesignNode node, P p) => ClearOverrides(node, new[] { p });

    /// <summary>Removes values from the layer being edited as one undo step, only when there is something to remove.</summary>
    public void ClearOverrides(DesignNode node, IEnumerable<P> props)
    {
        var layer = node.FindLayer(_editBreakpoint, _editState);
        if (layer == null || layer == node.Base) return;
        var present = props.Where(layer.Values.ContainsKey).ToList();
        if (present.Count == 0) return;
        Record();
        foreach (var p in present)
        {
            layer.Values.Remove(p);
            node.Overridden.Remove(new OverrideKey(layer.Breakpoint, layer.State, p));
        }
        if (layer.Values.Count == 0) node.Overrides.Remove(layer);
    }

    /// <summary>Removes a whole breakpoint or state layer, and the overrides that kept its values on an instance.</summary>
    public void ClearLayer(DesignNode node, StyleLayer layer)
    {
        Record();
        node.Overrides.Remove(layer);
        node.Overridden.RemoveWhere(k => k.Breakpoint == layer.Breakpoint && k.State == layer.State);
    }

    /// <summary>Empties Show, Hide, Toggle and Navigate targets left pointing at deleted layers or screen assets.</summary>
    private void ClearDeadTargets()
    {
        Doc.Reindex();
        var all = Screen.Root.Walk().ToList();
        // Component layers count too: overridden interactions inside instances aim at them
        var ids = Doc.Roots.SelectMany(r => r.Walk()).Select(n => n.Id).ToHashSet();
        foreach (var n in all)
            foreach (var i in n.Interactions)
            {
                if (string.IsNullOrEmpty(i.Target)) continue;
                bool dead = i.Action switch
                {
                    InteractionAction.Show or InteractionAction.Hide or InteractionAction.Toggle => !ids.Contains(i.Target),
                    InteractionAction.NavigateTo => FindScreenAsset(i.Target).IsNotValid(),
                    _ => false,
                };
                if (dead) i.Target = "";
            }
    }

    #endregion

    #region Commands

    private void SetTool(Tool tool)
    {
        _tool = tool;
        _drag = DragMode.None;
    }

    public void Select(DesignNode node, bool additive = false)
    {
        if (!additive) _selection.Clear();
        if (node == null) return;
        if (additive && _selection.Contains(node.Id)) _selection.Remove(node.Id);
        else if (!_selection.Contains(node.Id)) _selection.Add(node.Id);
        for (var n = node.Parent; n != null; n = n.Parent) n.Expanded = true;
    }

    private bool IsSelected(DesignNode node) => _selection.Contains(node.Id);

    /// <summary>The Screen asset an id names, null when there is none.</summary>
    private static Screen FindScreenAsset(string id)
        => Guid.TryParse(id, out Guid guid) && AssetDatabase.Load<Screen>(guid) is { } screen && screen.IsValid() ? screen : null;

    /// <summary>Every Screen asset in the project, for Go to screen targets.</summary>
    private static List<(string Id, string Name)> ProjectScreens()
    {
        var list = new List<(string, string)>();
        if (EditorAssetBackend.Instance is not { } backend) return list;
        foreach (AssetEntry entry in backend.FindAssetsOfType<Screen>())
            list.Add((entry.Guid.ToString(), Path.GetFileNameWithoutExtension(entry.Path)));
        list.Sort((x, y) => string.Compare(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase));
        return list;
    }

    /// <summary>Selected nodes with the screen roots and nodes inside other selected nodes removed.</summary>
    private List<DesignNode> TopSelection()
    {
        var nodes = Selected.Where(n => n.Parent != null).ToList();
        return nodes.Where(n => !nodes.Any(o => o != n && o.IsAncestorOf(n))).ToList();
    }

    private void DeleteSelection()
    {
        var nodes = TopSelection();
        if (nodes.RemoveAll(n => n.IsInstance && !ComponentSync.IsInstanceRoot(n, Doc)) > 0)
            Status("Layers inside an instance cannot be deleted. Hide them, or detach the instance.");
        if (nodes.RemoveAll(IsLocked) > 0) Status("Locked layers cannot be deleted. Unlock them first.");
        if (nodes.Count == 0) return;
        Record();
        int orphaned = DetachOrphans(nodes);
        var parent = nodes[0].Parent;
        foreach (var n in nodes) n.Parent.Children.Remove(n);
        _selection.Clear();
        if (parent?.Parent != null) _selection.Add(parent.Id);
        ClearDeadTargets();
        if (orphaned > 0) Status($"Deleted a main component. {orphaned} instance{(orphaned == 1 ? " was" : "s were")} detached and keep their current look. Undo brings it back.");
    }

    /// <summary>Detaches the instances of main components inside layers about to leave the document, keeping their nested links. Returns how many.</summary>
    private int DetachOrphans(IReadOnlyCollection<DesignNode> removed)
    {
        var components = removed.SelectMany(n => n.Walk()).Where(n => n.IsComponent).Select(n => n.Id).ToHashSet();
        if (components.Count == 0) return 0;
        var orphans = Doc.Screens.SelectMany(s => s.Root.Walk())
            .Where(n => n.SourceId != null && components.Contains(n.SourceId) && ComponentSync.IsInstanceRoot(n, Doc) && !removed.Any(d => d == n || d.IsAncestorOf(n)))
            .ToList();
        foreach (var n in orphans) ComponentSync.DetachInstance(n, Doc);
        return orphans.Count;
    }

    private void Copy()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0) return;
        s_clipboard = new Clip();
        foreach (var n in nodes)
        {
            s_clipboard.Nodes.Add(CopyOf(n));
            s_clipboard.SourceIds.Add(n.Id);
            foreach (var inner in n.Walk())
                if (Doc.OwnerOf(inner.SourceId) is { } owner && !s_clipboard.Components.Contains(owner))
                    s_clipboard.Components.Add(owner);
        }
        Status($"Copied {nodes.Count} layer{(nodes.Count == 1 ? "" : "s")}");
    }

    /// <summary>Whether an Edit command can run on the selected layers. Nothing runs while the prototype preview is showing.</summary>
    /// <param name="command">The command to check.</param>
    /// <returns><c>true</c> if the command can run; otherwise <c>false</c>.</returns>
    public bool CanEdit(EditCommand command)
    {
        if (_preview) return false;
        bool any = TopSelection().Count > 0;
        return command switch
        {
            EditCommand.Paste => s_clipboard != null,
            EditCommand.SelectAll => true,
            EditCommand.FrameSelected => _selection.Count > 0,
            EditCommand.Rename => Primary?.Parent != null,
            EditCommand.SelectParent => Primary?.Parent?.Parent != null,
            EditCommand.SelectChildren => Primary?.Children.Count > 0,
            _ => any,
        };
    }

    /// <summary>Runs an Edit command on the selected layers. Rename edits the primary layer's name in the Layers list.</summary>
    /// <param name="command">The command to run.</param>
    public void Edit(EditCommand command)
    {
        switch (command)
        {
            case EditCommand.Cut: Cut(); break;
            case EditCommand.Copy: Copy(); break;
            case EditCommand.Paste: Paste(); break;
            case EditCommand.Duplicate: Duplicate(); break;
            case EditCommand.Delete: DeleteSelection(); break;
            case EditCommand.SelectAll: SelectAll(); break;
            case EditCommand.FrameSelected: ZoomToSelection(); break;
            case EditCommand.Rename: if (Primary is { } node) _renamingId = node.Id; break;
            case EditCommand.SelectParent: if (Primary?.Parent?.Parent != null) Select(Primary.Parent); break;
            case EditCommand.SelectChildren:
                if (Primary is { Children.Count: > 0 } parent)
                {
                    _selection.Clear();
                    foreach (var c in parent.Children) _selection.Add(c.Id);
                }
                break;
        }
    }

    private void Cut()
    {
        Copy();
        DeleteSelection();
    }

    private void Paste()
    {
        if (s_clipboard == null) return;
        foreach (var component in s_clipboard.Components)
            if (component.IsValid() && ComponentRoot(component) == null)
            {
                Status($"Can't paste here: {component.Name} would contain itself");
                return;
            }
        var target = Primary;
        var parent = Screen.Root;
        if (target != null)
            parent = target.IsContainer && !s_clipboard.SourceIds.Contains(target.Id) ? target : target.Parent ?? target;
        while (parent.IsInstance && parent.Parent != null) parent = parent.Parent;
        if (s_clipboard.Nodes.Any(c => RejectCycle(parent, c))) return;
        Record();
        _selection.Clear();
        foreach (var c in s_clipboard.Nodes)
        {
            var copy = c.CloneFresh();
            if (parent.Children.Any(ch => s_clipboard.SourceIds.Contains(ch.Id)) && !InView<bool>(parent, P.AutoLayout)) Offset(copy, 16, 16);
            parent.Add(copy);
            _selection.Add(copy.Id);
        }
    }

    private void Duplicate()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0 || BlockedByInstance(nodes, "duplicate")) return;
        Record();
        _selection.Clear();
        foreach (var n in nodes)
        {
            var copy = CopyOf(n);
            if (!ParentAutoLayout(n)) Offset(copy, 16, 16);
            n.Parent.Add(copy, n.Parent.Children.IndexOf(n) + 1);
            _selection.Add(copy.Id);
        }
    }

    private static void Offset(DesignNode node, float dx, float dy)
    {
        node.Base.Values[P.PosLeft] = node.Get<float>(P.PosLeft) + dx;
        node.Base.Values[P.PosTop] = node.Get<float>(P.PosTop) + dy;
        node.Base.Values[P.PosRight] = node.Get<float>(P.PosRight) - dx;
        node.Base.Values[P.PosBottom] = node.Get<float>(P.PosBottom) - dy;
        node.Base.Values[P.CenterX] = node.Get<float>(P.CenterX) + dx;
        node.Base.Values[P.CenterY] = node.Get<float>(P.CenterY) + dy;
    }

    private void SelectAll()
    {
        var scope = Primary?.Parent ?? Screen.Root;
        _selection.Clear();
        foreach (var c in scope.Children) _selection.Add(c.Id);
    }

    private bool ParentAutoLayout(DesignNode node) => node.Parent != null && InView<bool>(node.Parent, P.AutoLayout);

    public bool IsAbsolute(DesignNode node) => node.Parent != null && (!Value<bool>(node.Parent, P.AutoLayout) || Value<bool>(node, P.Absolute));

    private void GroupSelection() => MakeGroup();

    /// <summary>Wraps the selection in a new frame and selects it. Null, with a status message, when it can't.</summary>
    private DesignNode MakeGroup()
    {
        var nodes = TopSelection();
        if (nodes.Count == 0 || BlockedByInstance(nodes, "group")) return null;
        var parent = nodes[0].Parent;
        if (nodes.Any(n => n.Parent != parent)) { Status("Group needs layers that share a parent"); return null; }
        var view = ActiveView;
        if (view == null || nodes.Any(n => !view.Pass.Layouts.ContainsKey(n.Id)) || !view.Pass.Layouts.TryGetValue(parent.Id, out var parentLayout))
        {
            Status("Show the layers on a device before grouping them");
            return null;
        }
        Record();

        var group = new DesignNode(NodeKind.Frame, "Group");
        int index = nodes.Min(n => parent.Children.IndexOf(n));
        var bounds = UnionRect(nodes.Select(n => view.Pass.Layouts[n.Id].Rect));
        if (InView<bool>(parent, P.AutoLayout, view))
        {
            group.Set(P.AutoLayout, true).Set(P.Direction, InView<LayoutType>(parent, P.Direction, view)).Set(P.Gap, InView<float>(parent, P.Gap, view))
                .Set(P.Width, UnitValue.Auto).Set(P.Height, UnitValue.Auto);
            parent.Add(group, index);
            foreach (var n in nodes.OrderBy(n => parent.Children.IndexOf(n))) group.Add(n);
        }
        else
        {
            parent.Add(group, index);
            var content = parentLayout.Content;
            group.Set(P.Width, UnitValue.Pixels(bounds.Size.X)).Set(P.Height, UnitValue.Pixels(bounds.Size.Y));
            WriteRectBase(group, new Rect(bounds.Min - content.Min, bounds.Max - content.Min), content.Size);
            var rects = nodes.ToDictionary(n => n, n => view.Pass.Layouts[n.Id].Rect);
            foreach (var n in nodes.OrderBy(n => parent.Children.IndexOf(n)))
            {
                var r = rects[n];
                group.Add(n);
                foreach (var layer in n.Overrides)
                    foreach (var pp in new[] { P.PosLeft, P.PosRight, P.PosTop, P.PosBottom, P.CenterX, P.CenterY })
                        layer.Values.Remove(pp);
                WriteRectBase(n, new Rect(r.Min - bounds.Min, r.Max - bounds.Min), bounds.Size);
            }
        }
        _selection.Clear();
        _selection.Add(group.Id);
        return group;
    }

    private void Ungroup()
    {
        var group = Primary;
        if (group == null || group.Parent == null || group.Children.Count == 0) return;
        if (group.IsInstance)
        {
            Status("Can't ungroup an instance. Detach it first.");
            return;
        }
        var view = ActiveView;
        if (view == null) return;
        Record();
        var parent = group.Parent;
        var children = group.Children.ToList();
        MoveInto(children, parent, group, view, n => view.Pass.Layouts.TryGetValue(n.Id, out var l) ? l.Rect : null);
        DetachOrphans(new[] { group });
        parent.Children.Remove(group);
        ClearDeadTargets();
        _selection.Clear();
        _selection.AddRange(children.Select(c => c.Id));
    }

    private void AddAutoLayout()
    {
        var nodes = TopSelection();
        if (BlockedByInstance(nodes, "wrap") || nodes.Count == 1 && nodes[0].IsInstance && !nodes[0].Get<bool>(P.AutoLayout) && nodes[0].Children.Count > 0)
        {
            if (nodes.Count == 1 && nodes[0].IsInstance) Status("Turn on auto layout in the main component instead, so the children order comes from there.");
            return;
        }
        if (nodes.Count == 1 && nodes[0].IsContainer && !nodes[0].Get<bool>(P.AutoLayout))
        {
            Record();
            var frame = nodes[0];
            var view = ActiveView;
            var rects = frame.Children.Select(c => view != null && view.Pass.Layouts.TryGetValue(c.Id, out var l) ? l.Rect : default).ToList();
            bool horizontal = rects.Count > 1 && (rects.Max(r => r.Max.X) - rects.Min(r => r.Min.X)) > (rects.Max(r => r.Max.Y) - rects.Min(r => r.Min.Y));
            var ordered = frame.Children.Zip(rects).OrderBy(t => horizontal ? t.Second.Min.X : t.Second.Min.Y).Select(t => t.First).ToList();
            frame.Children.Clear();
            frame.Children.AddRange(ordered);
            frame.Set(P.AutoLayout, true).Set(P.Direction, horizontal ? LayoutType.Row : LayoutType.Column).Set(P.Gap, 10f);
            Status("Added auto layout");
            return;
        }
        if (nodes.Count == 0) return;
        var group = MakeGroup();
        if (group == null) return;
        var v = ActiveView;
        var rs = group.Children.Select(c => v != null && v.Pass.Layouts.TryGetValue(c.Id, out var l) ? l.Rect : default).ToList();
        bool row = rs.Count > 1 && (rs.Max(r => r.Max.X) - rs.Min(r => r.Min.X)) > (rs.Max(r => r.Max.Y) - rs.Min(r => r.Min.Y));
        var sorted = group.Children.Zip(rs).OrderBy(t => row ? t.Second.Min.X : t.Second.Min.Y).Select(t => t.First).ToList();
        group.Children.Clear();
        group.Children.AddRange(sorted);
        group.Name = "Auto layout";
        group.Set(P.AutoLayout, true).Set(P.Direction, row ? LayoutType.Row : LayoutType.Column).Set(P.Gap, 10f)
            .Set(P.Width, UnitValue.Auto).Set(P.Height, UnitValue.Auto);
    }

    /// <summary>Moves the selection forward or back as a block within each parent, keeping its order.</summary>
    private void Reorder(int delta)
    {
        var nodes = TopSelection();
        if (nodes.Count == 0 || BlockedByInstance(nodes, "reorder")) return;
        Record();
        foreach (var group in nodes.GroupBy(n => n.Parent))
        {
            var list = group.Key.Children;
            var moving = group.OrderBy(n => list.IndexOf(n)).ToList();
            int first = list.IndexOf(moving[0]);
            int last = list.IndexOf(moving[^1]);
            var rest = list.Where(n => !moving.Contains(n)).ToList();
            int restBefore = list.Take(first).Count(n => !moving.Contains(n));
            int insertAt = delta switch
            {
                int.MaxValue => rest.Count,
                int.MinValue => 0,
                > 0 => Math.Min(rest.Count, list.Take(last + 1).Count(n => !moving.Contains(n)) + 1),
                _ => Math.Max(0, restBefore - 1),
            };
            rest.InsertRange(insertAt, moving);
            list.Clear();
            list.AddRange(rest);
        }
    }

    private void ToggleLock()
    {
        if (_selection.Count == 0) return;
        Record();
        bool locked = Primary?.Locked != true;
        foreach (var n in Selected) n.Locked = locked;
    }

    private void ToggleHidden()
    {
        if (_selection.Count == 0) return;
        Record();
        bool hidden = Primary?.EditorHidden != true;
        foreach (var n in Selected) n.EditorHidden = hidden;
    }

    private void Nudge(float dx, float dy)
    {
        var view = ActiveView;
        if (view == null) return;
        var moving = TopSelection().Where(n => !IsLocked(n) && IsAbsolute(n) && view.Pass.Layouts.ContainsKey(n.Id) && view.Pass.Layouts.ContainsKey(n.Parent.Id)).ToList();
        if (moving.Count == 0) return;
        Record("nudge" + string.Join(",", moving.Select(n => n.Id)));
        foreach (var n in moving)
        {
            var l = view.Pass.Layouts[n.Id];
            var pl = view.Pass.Layouts[n.Parent.Id];
            var r = l.Rect;
            WriteRect(n, new Rect(r.Min.X - pl.Content.Min.X + dx, r.Min.Y - pl.Content.Min.Y + dy, r.Max.X - pl.Content.Min.X + dx, r.Max.Y - pl.Content.Min.Y + dy), pl.Content.Size, false);
        }
    }

    /// <summary>Takes assets dropped from the Project panel: textures and fonts join the tables under their names, components are placed in the selection.</summary>
    public void AddAssets(IEnumerable<Guid> guids)
    {
        int count = 0;
        foreach (Guid guid in guids)
        {
            Asset asset = AssetDatabase.Load<Asset>(guid);
            if (asset is UIComponent component)
            {
                if (NewInstance(component) is { } instance)
                {
                    InsertPreset(instance, null, null);
                    count++;
                }
            }
            else if (asset is Texture2D texture && !_design.Images.Any(i => i.Texture == texture))
            {
                Record();
                _design.Images.Add(new UIAsset.NamedImage { Name = UniqueName(asset.Name, _design.Images.Select(i => i.Name)), Texture = texture });
                count++;
            }
            else if (asset is FontAsset font && !_design.Fonts.Any(f => f.Font == font))
            {
                Record();
                _design.Fonts.Add(new UIAsset.NamedFont { Name = UniqueName(asset.Name.Replace("-Regular", "").Replace('-', ' '), _design.Fonts.Select(f => f.Name)), Font = font });
                count++;
            }
        }
        RefreshAssets();
        Status(count > 0 ? $"Added {count} asset{(count == 1 ? "" : "s")}" : "Only textures, fonts and UI Components can be added");
    }

    private static string UniqueName(string name, IEnumerable<string> taken)
    {
        var set = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        string result = name;
        for (int i = 2; set.Contains(result); i++) result = $"{name} {i}";
        return result;
    }

    private void StartPreview()
    {
        _preview = true;
        _runtime.Reset(Screen.Id);
        _events.Clear();
        _previewDevice = Math.Max(0, CanvasDevices.FindIndex(d => d.Shown));
        _previewDocId = null;
        _drag = DragMode.None;
    }

    #endregion

    #region Shortcuts

    /// <summary>Arrow keys move focus like a d-pad, Enter or Space confirms, Backspace goes back a screen.</summary>
    private void PreviewNavigation()
    {
        Float2? dir = _ui.IsKeyPressedOrRepeating(PaperKey.Up) ? new Float2(0, -1)
            : _ui.IsKeyPressedOrRepeating(PaperKey.Down) ? new Float2(0, 1)
            : _ui.IsKeyPressedOrRepeating(PaperKey.Left) ? new Float2(-1, 0)
            : _ui.IsKeyPressedOrRepeating(PaperKey.Right) ? new Float2(1, 0)
            : null;
        if (_ui.IsPointerPressed(PaperMouseBtn.Left)) _runtime.KeyboardFocus = false;
        if (dir != null)
        {
            _runtime.KeyboardFocus = true;
            var next = FocusNavigation.Next(_previewView.Pass, _runtime.FocusedNode, dir.Value);
            if (next != null) _runtime.PendingFocus = next;
        }
        var target = PreviewTarget().Doc;
        if (_ui.IsKeyPressed(PaperKey.Enter) || _ui.IsKeyPressed(PaperKey.Space)) _runtime.Submit(target);
        if (_ui.IsKeyPressed(PaperKey.Backspace)) _runtime.Run(target, new Interaction { Action = InteractionAction.Back }, null);
    }

    private const string ShortcutPrefix = "PaperDesigner/";

    [InitializeOnLoad]
    private static void RegisterShortcuts()
    {
        foreach (var (id, name, key, ctrl, shift, alt) in s_bindings)
            ShortcutManager.Register(ShortcutPrefix + id, name, key, ctrl, shift, alt);
        ShortcutManager.RegisterGroup("PaperDesigner", "Paper Designer", 40);
        foreach (var (keys, action) in s_gestures)
            ShortcutManager.RegisterGesture("PaperDesigner", keys, action);
    }

    private static readonly (string id, string name, KeyCode key, bool ctrl, bool shift, bool alt)[] s_bindings =
    {
        ("ToolSelect", "Move Tool", KeyCode.V, false, false, false),
        ("ToolFrame", "Frame Tool", KeyCode.F, false, false, false),
        ("ToolRectangle", "Rectangle Tool", KeyCode.R, false, false, false),
        ("ToolText", "Text Tool", KeyCode.T, false, false, false),
        ("ToolImage", "Image Tool", KeyCode.I, false, false, false),
        ("ToolInput", "Text Input Tool", KeyCode.N, false, false, false),
        ("ToolHand", "Hand Tool", KeyCode.H, false, false, false),
        ("Group", "Group Selection", KeyCode.G, true, false, false),
        ("Ungroup", "Ungroup", KeyCode.G, true, true, false),
        ("AutoLayout", "Add Auto Layout", KeyCode.A, false, true, false),
        ("CreateComponent", "Create Component", KeyCode.K, true, false, true),
        ("DetachInstance", "Detach Instance", KeyCode.B, true, false, true),
        ("BringForward", "Bring Forward", KeyCode.RightBracket, true, false, false),
        ("SendBackward", "Send Backward", KeyCode.LeftBracket, true, false, false),
        ("BringToFront", "Bring To Front", KeyCode.RightBracket, true, true, false),
        ("SendToBack", "Send To Back", KeyCode.LeftBracket, true, true, false),
        ("Lock", "Lock Or Unlock", KeyCode.L, true, true, false),
        ("Hide", "Show Or Hide", KeyCode.H, true, true, false),
        ("ZoomToFit", "Zoom To Fit", KeyCode.Number1, false, true, false),
        ("ZoomToSelection", "Zoom To Selection", KeyCode.Number2, false, true, false),
        ("ZoomReset", "Zoom To 100%", KeyCode.Number0, true, false, false),
        ("ZoomIn", "Zoom In", KeyCode.Equal, true, false, false),
        ("ZoomOut", "Zoom Out", KeyCode.Minus, true, false, false),
        ("Preview", "Prototype Preview", KeyCode.P, false, false, false),
    };

    private static bool Pressed(string id) => ShortcutManager.IsPressed(ShortcutPrefix + id);

    private static string Keys(string id, string category = null)
    {
        string full = category != null ? $"{category}/{id}" : ShortcutPrefix + id;
        return ShortcutManager.GetBinding(full) is { IsBound: true } binding ? ShortcutManager.GetDisplayString(binding) : null;
    }

    /// <summary>Fixed keys and mouse gestures, listed in the editor's shortcuts window beside the rebindable ones.</summary>
    private static readonly (string keys, string action)[] s_gestures =
    {
        ("Space drag", "Pan"), ("Middle drag", "Pan"), ("Scroll", "Zoom"), ("Shift scroll", "Pan sideways"), ("Alt hover", "Measure distances"),
        ("Click", "Select at the current level"), ("Double click", "Go inside, or edit text"), ("Ctrl click", "Select the deepest layer"),
        ("Shift click", "Add to selection"), ("Enter", "Select children or edit text"), ("Shift Enter, Esc", "Select parent"), ("Tab", "Next sibling"),
        ("Alt drag", "Duplicate while moving"), ("Arrows", "Nudge 1, Shift for 10"), ("Shift drag handle", "Keep aspect ratio"),
        ("Alt drag handle", "Resize from the centre"), ("Ctrl drag", "Move without reparenting"),
    };

    private void HandleShortcuts()
    {
        if (_ui.WantsCaptureKeyboard || ShortcutManager.IsRebinding) return;
        bool shift = _ui.IsKeyDown(PaperKey.LeftShift) || _ui.IsKeyDown(PaperKey.RightShift);

        if (_preview)
        {
            if (_ui.IsKeyPressed(PaperKey.Escape)) _preview = false;
            PreviewNavigation();
            return;
        }

        if (Pressed("CreateComponent")) CreateComponent();
        else if (Pressed("DetachInstance")) DetachSelection();
        else if (Pressed("Group")) GroupSelection();
        else if (Pressed("Ungroup")) Ungroup();
        else if (Pressed("ZoomReset")) SetZoom(1f);
        else if (Pressed("ZoomIn")) SetZoom(_zoom * 1.25f);
        else if (Pressed("ZoomOut")) SetZoom(_zoom / 1.25f);
        else if (Pressed("BringForward")) Reorder(1);
        else if (Pressed("SendBackward")) Reorder(-1);
        else if (Pressed("BringToFront")) Reorder(int.MaxValue);
        else if (Pressed("SendToBack")) Reorder(int.MinValue);
        else if (Pressed("Lock")) ToggleLock();
        else if (Pressed("Hide")) ToggleHidden();
        else if (Pressed("ZoomToFit")) ZoomToFit();
        else if (Pressed("ZoomToSelection")) ZoomToSelection();
        else if (Pressed("AutoLayout")) AddAutoLayout();
        else if (Pressed("ToolSelect")) SetTool(Tool.Select);
        else if (Pressed("ToolFrame")) SetTool(Tool.Frame);
        else if (Pressed("ToolRectangle")) SetTool(Tool.Rectangle);
        else if (Pressed("ToolText")) SetTool(Tool.Text);
        else if (Pressed("ToolImage")) SetTool(Tool.Image);
        else if (Pressed("ToolInput")) SetTool(Tool.Input);
        else if (Pressed("ToolHand")) SetTool(Tool.Hand);
        else if (Pressed("Preview")) StartPreview();
        else if (_ui.IsKeyPressed(PaperKey.Escape))
        {
            if (_drag != DragMode.None) CancelDrag();
            else if (_tool != Tool.Select) SetTool(Tool.Select);
            else if (Primary?.Parent?.Parent != null) Select(Primary.Parent);
            else _selection.Clear();
        }
        else if (_ui.IsKeyPressed(PaperKey.Enter))
        {
            if (shift) { if (Primary?.Parent?.Parent != null) Select(Primary.Parent); }
            else if (Primary?.Kind == NodeKind.Text) StartTextEdit(Primary);
            else if (Primary?.Children.Count > 0) { var p = Primary; _selection.Clear(); foreach (var c in p.Children) _selection.Add(c.Id); }
        }
        else if (_ui.IsKeyPressed(PaperKey.Tab) && Primary?.Parent != null)
        {
            var list = Primary.Parent.Children;
            int i = list.IndexOf(Primary);
            Select(list[(i + (shift ? list.Count - 1 : 1)) % list.Count]);
        }

        if (_ui.FocusedElementId != 0 && _ui.FocusedElementId != _viewportId) return;
        float step = shift ? 10 : 1;
        if (_ui.IsKeyPressedOrRepeating(PaperKey.Left)) Nudge(-step, 0);
        if (_ui.IsKeyPressedOrRepeating(PaperKey.Right)) Nudge(step, 0);
        if (_ui.IsKeyPressedOrRepeating(PaperKey.Up)) Nudge(0, -step);
        if (_ui.IsKeyPressedOrRepeating(PaperKey.Down)) Nudge(0, step);
    }

    #endregion
}
