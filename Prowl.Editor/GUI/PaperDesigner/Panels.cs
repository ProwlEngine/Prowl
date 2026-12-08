// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Scribe;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

using Color = Prowl.Vector.Color;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.PaperDesigner;

internal sealed class PresetPayload : DragPayload
{
    public string Name;
    public Func<DesignNode> Create;
    public override string DisplayName => Name;
}

internal sealed partial class Designer
{
    private int _leftTab;
    private int _rightTab;
    private string _renamingId;
    private List<string> _layerDrag;
    private string _layerDropTarget;
    private bool _layerHoverSeen;
    private TreeDropPosition _layerDropPos;

    private static Color RowHover => Th(EditorTheme.Hover);
    private float BodyHeight => _height - TopBarHeight - StatusHeight - 2;

    private void Splitter(string id, bool left)
    {
        _ui.Box(id).Width(5).Height(UnitValue.Stretch())
            .BackgroundColor(Th(EditorTheme.BorderSoft))
            .Hovered.BackgroundColor(Accent).End()
            .Cursor(PaperCursor.ResizeHorizontal)
            .OnDragging(e =>
            {
                if (left) _leftWidth = Math.Clamp(_leftWidth + e.Delta.X, 200, 520);
                else _rightWidth = Math.Clamp(_rightWidth - e.Delta.X, 260, 560);
            });
    }

    private void SectionHeader(string id, string title, Action add = null, string addTip = null)
    {
        using (_ui.Row(id).Height(30).Padding(12, 8, 0, 0).AlignItems(LayoutAlignment.Center).Enter())
        {
            Label("t", title, 12, T.Ink.C300, UiSemi).LetterSpacing(0.5f);
            _ui.Box("sp").Width(UnitValue.Stretch()).IsNotInteractable();
            if (add != null)
                IconBox("add", Icons.Plus, T.Ink.C300, () => add(), addTip);
        }
    }

    private ElementBuilder IconBox(string id, IOrigamiIcon icon, Color color, Action onClick, string tip = null, int intId = 0, float size = 22)
    {
        var b = _ui.Box(id, intId).Size(size).Rounded(5)
            .Hovered.BackgroundColor(Color32.FromArgb(40, 255, 255, 255)).End()
            .Cursor(PaperCursor.Pointer)
            .Icon(_ui, icon, color, 1.4f, 14)
            .OnClick(e => { e.StopPropagation(); onClick(); });
        if (tip != null) b.Tooltip(tip);
        return b;
    }

    #region Left panel

    private void LeftPanel()
    {
        using (_ui.Column("left").Width(_leftWidth).Height(UnitValue.Stretch()).Enter())
        {
            using (_ui.Row("leftTabs").Height(38).Padding(8, 8, 4, 0).Enter())
                Origami.Tabs(_ui, "lt", _leftTab, i => _leftTab = i).Tab("Layers").Tab("Insert").Tab("Assets").Height(34).Show();

            float h = BodyHeight - 38;
            switch (_leftTab)
            {
                case 0: LayersTab(h); break;
                case 1: InsertTab(h); break;
                default: AssetsTab(h); break;
            }
        }
        Splitter("leftSplit", true);
    }

    private void LayersTab(float height)
    {
        SectionHeader("layersHeader", "LAYERS");

        float treeHeight = MathF.Max(80, height - 30);
        var nodes = new List<TreeNode>();
        BuildTree(Screen.Root, 0, nodes);

        bool overTree = _layerHoverSeen;
        _layerHoverSeen = false;
        Origami.Tree(_ui, "layers", _leftWidth, treeHeight)
            .Nodes(nodes)
            .RowHeight(30)
            .IndentSize(14)
            .MultiSelect()
            .IsSelected(n => _selection.Contains(n.Id))
            .OnSelectModified((e, ctrl, shift) => SelectFromLayers((DesignNode)e.Node.UserData, ctrl, shift, nodes))
            .OnDoubleClick(e => { var n = (DesignNode)e.Node.UserData; Select(n); _renamingId = n.Id; })
            .OnRightClick(e => { var n = (DesignNode)e.Node.UserData; if (!IsSelected(n)) Select(n); OpenCanvasMenu(_ui.PointerPos); })
            .OnExpandChanged((n, open) => ((DesignNode)n.UserData).Expanded = open)
            .CanDrag(n => ((DesignNode)n.UserData).Parent != null && !IsInstanceChild((DesignNode)n.UserData, Doc))
            .OnDragStart(StartLayerDrag)
            .OnHover(HoverLayerDrag)
            .CustomRowContent(LayerRow)
            .Show();

        if (_layerDrag != null && !_ui.IsPointerDown(PaperMouseBtn.Left))
        {
            if (_layerDropTarget != null && overTree) DropLayers();
            _layerDrag = null;
            _layerDropTarget = null;
        }
    }

    private void BuildTree(DesignNode node, int depth, List<TreeNode> list)
    {
        list.Add(new TreeNode
        {
            Id = node.Id,
            Label = node.Name,
            Depth = depth,
            HasChildren = node.Children.Count > 0,
            IsLeaf = node.Children.Count == 0,
            OverrideExpanded = node.Children.Count > 0 ? node.Expanded : null,
            UserData = node,
            DropIndicator = _layerDrag != null && node.Id == _layerDropTarget ? _layerDropPos : null,
        });
        foreach (var c in node.Children)
            BuildTree(c, depth + 1, list);
    }

    private void SelectFromLayers(DesignNode node, bool ctrl, bool shift, List<TreeNode> flat)
    {
        if (shift && Primary != null && Primary.Parent == node.Parent)
        {
            var siblings = node.Parent.Children;
            int a = siblings.IndexOf(Primary), b = siblings.IndexOf(node);
            for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++)
                if (!_selection.Contains(siblings[i].Id)) _selection.Add(siblings[i].Id);
            return;
        }
        Select(node, ctrl);
        _renamingId = null;
    }

    private void LayerRow(Paper paper, TreeNode tn, bool selected, bool expanded)
    {
        var node = (DesignNode)tn.UserData;
        bool root = node.Parent == null;
        bool hidden = node.EditorHidden;
        Color ink = selected ? Color.White : hidden ? T.Ink.C200 : T.Ink.C500;

        var icon = root ? Icons.Screen : node.IsComponent || ComponentSync.IsInstanceRoot(node, Doc) ? Icons.Component : node.IsContainer && node.Get<bool>(P.AutoLayout)
            ? node.Get<LayoutType>(P.Direction) switch { LayoutType.Row => Icons.Row, LayoutType.Grid => Icons.Grid, LayoutType.Overlay => Icons.Overlay, _ => Icons.Column }
            : Icons.For(node.Kind);
        bool component = node.IsComponent || node.IsInstance;
        using var content = _ui.Row("content").Height(UnitValue.Stretch()).AlignItems(LayoutAlignment.Center).Enter();
        _ui.Box("icon").Size(16).Icon(_ui, icon, selected ? Color.White : component ? ComponentTint : (Color)T.Ink.C300, 1.4f, 14).IsNotInteractable();
        _ui.Box("gap").Width(6).IsNotInteractable();

        if (_renamingId == node.Id)
        {
            Origami.TextField(_ui, "rename", node.Name, v => { Record("rename" + node.Id); node.Name = v; node.NameOverridden = node.IsInstance; })
                .AutoFocus().SelectAllOnFocus().Height(22).Width(UnitValue.Stretch()).Show();
            if (_ui.IsKeyPressed(PaperKey.Enter) || _ui.IsKeyPressed(PaperKey.Escape) || !_selection.Contains(node.Id)) _renamingId = null;
            return;
        }

        Label("name", node.Name, 13.5f, component && !selected ? ComponentTint : ink, root || node.IsComponent ? UiMedium : UiFont).TextTruncate().Width(UnitValue.Stretch());

        if (node.Overrides.Count > 0)
        {
            bool bp = node.Overrides.Any(o => o.Breakpoint != null);
            bool st = node.Overrides.Any(o => o.State != UiState.Normal);
            if (bp) _ui.Box("bpDot").Size(6).Rounded(3).Margin(3, 3, 0, 0).BackgroundColor(OverrideTint).Tooltip("Has breakpoint overrides");
            if (st) _ui.Box("stDot").Size(6).Rounded(3).Margin(3, 3, 0, 0).BackgroundColor(StateTint).Tooltip("Has hover, pressed or focus styles");
        }
        if (node.Interactions.Count > 0)
            _ui.Box("link").Size(16).Icon(_ui, OrigamiIconSet.Bolt, selected ? Color.White : Build.Hex("FBBF24"), 1.3f, 12).Tooltip("Has prototype interactions");

        if (root) return;
        bool rowHovered = _ui.IsParentHovered;
        if (node.Locked || rowHovered)
            IconBox("lock", node.Locked ? Icons.Lock : Icons.Unlock, node.Locked ? ink : T.Ink.C200, () => { Record(); node.Locked = !node.Locked; }, node.Locked ? "Unlock" : "Lock", size: 20);
        if (hidden || rowHovered)
            IconBox("eye", hidden ? Icons.EyeOff : Icons.Eye, hidden ? T.Ink.C200 : ink, () => { Record(); node.EditorHidden = !node.EditorHidden; }, hidden ? "Show" : "Hide in editor", size: 20);
    }

    private void StartLayerDrag(TreeNode tn)
    {
        var node = (DesignNode)tn.UserData;
        if (!IsSelected(node)) Select(node);
        _layerDrag = TopSelection().Select(n => n.Id).ToList();
        _layerDropTarget = null;
    }

    private void HoverLayerDrag(TreeNode tn, float y)
    {
        if (_layerDrag == null) return;
        _layerHoverSeen = true;
        var target = (DesignNode)tn.UserData;
        var dragged = _layerDrag.Select(Find).Where(n => n != null).ToList();
        if (dragged.Contains(target) || dragged.Any(d => d.IsAncestorOf(target)))
        {
            _layerDropTarget = null;
            return;
        }
        if (target.Parent?.IsInstance == true)
        {
            _layerDropTarget = null;
            return;
        }
        _layerDropTarget = target.Id;
        if (target.Parent == null) _layerDropPos = TreeDropPosition.Into;
        else if (target.IsInstance) _layerDropPos = y < 0.5f ? TreeDropPosition.Above : TreeDropPosition.Below;
        else if (target.IsContainer && y > 0.28f && y < 0.72f) _layerDropPos = TreeDropPosition.Into;
        else _layerDropPos = y < 0.5f ? TreeDropPosition.Above : TreeDropPosition.Below;
    }

    private void DropLayers()
    {
        var target = Find(_layerDropTarget);
        var nodes = _layerDrag.Select(Find).Where(n => n != null && n.Parent != null).ToList();
        if (target == null || nodes.Count == 0) return;
        var parent = _layerDropPos == TreeDropPosition.Into ? target : target.Parent;
        if (nodes.Any(n => RejectCycle(parent, n))) return;
        var view = ActiveView;
        if (view == null) return;
        Record();

        DesignNode anchor = _layerDropPos switch
        {
            TreeDropPosition.Into => null,
            TreeDropPosition.Above => target,
            _ => parent.Children.Skip(parent.Children.IndexOf(target) + 1).FirstOrDefault(c => !nodes.Contains(c)),
        };
        MoveInto(nodes, parent, anchor, view, n => view.Pass.Layouts.TryGetValue(n.Id, out var l) ? l.Rect : null);
        Status($"Moved {nodes.Count} layer{(nodes.Count == 1 ? "" : "s")} into {parent.Name}");
    }

    #endregion

    #region Insert

    private static readonly (string category, (string name, IOrigamiIcon icon, Func<DesignNode> make)[] items)[] s_presets =
    {
        ("BASICS", new (string, IOrigamiIcon, Func<DesignNode>)[]
        {
            ("Frame", Icons.Frame, () => Build.Frame("Frame").Size(240, 160).Fill(new Color(1, 1, 1, 0.08f))),
            ("Rectangle", Icons.Rect, () => Build.Frame("Rectangle").Size(200, 120).Fill(Build.Hex("546AFF"))),
            ("Circle", OrigamiIconSet.Sphere, () => Build.Frame("Circle").Size(120, 120).Radius(60).Fill(Build.Hex("A78BFA"))),
            ("Text", Icons.Text, () => Build.Text("Text", "Hello world", 32, Color.White)),
            ("Paragraph", OrigamiIconSet.Document, () => Build.Text("Paragraph", "Paragraphs wrap inside their width. Use them for descriptions, dialogue and tooltips.", 20, Build.Hex("C7D2FE", 0.8f)).Set(P.Width, UnitValue.Pixels(420)).Set(P.TextWrap, TextWrapMode.Wrap)),
            ("Image", Icons.Image, () => new DesignNode(NodeKind.Image, "Image").Set(P.Image, "Nebula").Size(320, 180).Radius(12)),
            ("Text input", Icons.Input, () => Presets.InputField("Text input", "Type here...").Set(P.Width, UnitValue.Pixels(320))),
        }),
        ("LAYOUT", new (string, IOrigamiIcon, Func<DesignNode>)[]
        {
            ("Row", Icons.Row, () => Build.Frame("Row").Auto(LayoutType.Row, 12, LayoutAlignment.Center).Hug().Pad(16, 16).Fill(new Color(1, 1, 1, 0.05f)).Radius(12)
                .With(Build.Frame("Item").Size(64, 64).Radius(8).Fill(Build.Hex("546AFF")), Build.Frame("Item").Size(64, 64).Radius(8).Fill(Build.Hex("7C3AED")), Build.Frame("Item").Size(64, 64).Radius(8).Fill(Build.Hex("EC4899")))),
            ("Column", Icons.Column, () => Build.Frame("Column").Auto(LayoutType.Column, 12).Size(280, UnitValue.Auto).Pad(16, 16).Fill(new Color(1, 1, 1, 0.05f)).Radius(12)
                .With(Build.Frame("Item").Size(UnitValue.Stretch(), 48).Radius(8).Fill(Build.Hex("546AFF")), Build.Frame("Item").Size(UnitValue.Stretch(), 48).Radius(8).Fill(Build.Hex("7C3AED")), Build.Frame("Item").Size(UnitValue.Stretch(), 48).Radius(8).Fill(Build.Hex("EC4899")))),
            ("Grid", Icons.Grid, () =>
            {
                var g = Build.Frame("Grid").Auto(LayoutType.Grid, 10).Set(P.Columns, 3).Set(P.LineGap, 10f).Size(360, UnitValue.Auto).Pad(14, 14).Fill(new Color(1, 1, 1, 0.05f)).Radius(12);
                for (int i = 0; i < 6; i++) g.Add(Build.Frame($"Cell {i + 1}").Size(UnitValue.Stretch(), 80).Radius(8).Fill(new Color(1, 1, 1, 0.1f)));
                return g;
            }),
            ("Stack", Icons.Overlay, () => Build.Frame("Stack").Auto(LayoutType.Overlay, 0, LayoutAlignment.Center).Size(240, 160).Radius(12).Fill(new Color(1, 1, 1, 0.05f))
                .With(Build.Frame("Back").Size(200, 120).Radius(10).Fill(Build.Hex("312E81")), Build.Text("Front", "Layered", 28, Color.White, "Geist SemiBold"))),
        }),
        ("GAME UI", new (string, IOrigamiIcon, Func<DesignNode>)[]
        {
            ("Button", OrigamiIconSet.Bolt, () => Presets.Button("Button", true).Size(260, 64)),
            ("Ghost button", Icons.Rect, () => Presets.Button("Button").Size(260, 64)),
            ("Card", OrigamiIconSet.Document, () => Presets.Card("Card")),
            ("Health bar", OrigamiIconSet.Star, () => Presets.ProgressBar("Health bar", 70, Build.Hex("F43F5E"), Build.Hex("FB923C"))),
            ("Toggle", OrigamiIconSet.CheckboxOn, () => Presets.Toggle(true)),
            ("Checkbox", OrigamiIconSet.Check, () => Presets.Checkbox(true)),
            ("Tabs", OrigamiIconSet.List, () => Presets.Tabs("First", "Second", "Third")),
            ("Slider", OrigamiIconSet.GripHorizontal, () => Presets.Slider(60)),
            ("Hotbar", OrigamiIconSet.List, () =>
            {
                var bar = Build.Frame("Hotbar").Auto(LayoutType.Row, 10).Hug();
                for (int i = 1; i <= 5; i++) bar.Add(Presets.Slot(i, i == 1));
                return bar;
            }),
            ("Dialog", OrigamiIconSet.Info, () => Build.Frame("Dialog").Auto(LayoutType.Column, 18).Size(520, UnitValue.Auto).Pad(32, 28).Radius(22)
                .Fill(Build.Hex("111827", 0.96f)).Stroke(new Color(1, 1, 1, 0.1f)).Shadow(24, 70, new Color(0, 0, 0, 0.6f))
                .With(
                    Build.Text("Title", "Leave the match?", 32, Color.White, "Geist SemiBold"),
                    Build.Text("Body", "Your progress in this round will be lost.", 19, Build.Hex("C7D2FE", 0.75f)).Set(P.Width, UnitValue.Stretch()).Set(P.TextWrap, TextWrapMode.Wrap),
                    Build.Frame("Actions").Auto(LayoutType.Row, 12, LayoutAlignment.Center, LayoutJustification.End).Size(UnitValue.Stretch(), UnitValue.Auto)
                        .With(Presets.Button("Stay").Size(150, 52), Presets.Button("Leave", true).Size(150, 52)))),
            ("Toast", OrigamiIconSet.Success, () => Build.Frame("Toast").Auto(LayoutType.Row, 14, LayoutAlignment.Center).Hug().Pad(20, 14).Radius(14)
                .Fill(Build.Hex("052E16", 0.92f)).Stroke(Build.Hex("22C55E", 0.5f))
                .With(Build.Frame("Dot").Size(12, 12).Radius(6).Fill(Build.Hex("22C55E")), Build.Text("Message", "Achievement unlocked: First flight", 19, Color.White, "Geist Medium"))),
            ("Crosshair", OrigamiIconSet.Expand, () => Build.Frame("Crosshair").Size(28, 28).With(
                Build.Frame("Horizontal").Size(28, 2).Fill(Color.White).Pin(HConstraint.Center, 0, VConstraint.Center, 0),
                Build.Frame("Vertical").Size(2, 28).Fill(Color.White).Pin(HConstraint.Center, 0, VConstraint.Center, 0))),
            ("Badge", OrigamiIconSet.Star, () => Build.Text("Badge", "NEW", 14, Color.White, "Geist Bold").Pad(10, 4).Radius(10).Fill(Build.Hex("EC4899")).Set(P.LetterSpacing, 1.5f)),
        }),
    };

    private void InsertTab(float height)
    {
        Origami.ScrollView(_ui, "insertScroll", _leftWidth, height).Padding(10, 10, 6, 10).Body(() =>
        {
            int index = 0;
            foreach (var (category, items) in s_presets)
            {
                Label("cat", category, 12, T.Ink.C300, UiSemi, index).Margin(2, 0, 8, 6);
                using (_ui.Box("grid", index).Height(UnitValue.Auto).LayoutType(LayoutType.Grid).Columns(2).Gap(8).LineGap(8).Enter())
                {
                    for (int i = 0; i < items.Length; i++)
                    {
                        var item = items[i];
                        var tile = _ui.Column("tile", i).Height(72).Rounded(10).Padding(10, 10, 10, 8).Gap(6)
                            .BackgroundColor(Th(EditorTheme.Glass)).BorderColor(Th(EditorTheme.Selected)).BorderWidth(1)
                            .Hovered.BackgroundColor(Th(EditorTheme.Hover)).BorderColor(Accent).End()
                            .Cursor(PaperCursor.Grab)
                            .OnClick(_ => InsertPreset(item.make(), null, null))
                            .OnDragStart(_ => DragDrop.StartDrag(new PresetPayload { Name = item.name, Create = item.make }))
                            .Tooltip(item.name, "Click to add to the selection, or drag onto a screen.");
                        using (tile.Enter())
                        {
                            _ui.Box("icon").Size(22).Icon(_ui, item.icon, T.Ink.C500, 1.4f, 18).IsNotInteractable();
                            Label("name", item.name, 13, T.Ink.C500);
                        }
                    }
                }
                index++;
            }
        });
    }

    /// <summary>Adds a new node into the selected frame, next to the selected layer, or at a dropped screen point.</summary>
    private void InsertPreset(DesignNode node, DesignNode parent, Float2? screenPoint)
    {
        DeviceView view = ActiveView;
        int index = -1;
        while (parent != null && parent.IsInstance) parent = parent.Parent;
        if (parent == null)
        {
            var sel = Primary;
            while (sel != null && sel.IsInstance && !ComponentSync.IsInstanceRoot(sel, Doc)) sel = sel.Parent;
            if (sel == null) parent = Screen.Root;
            else if (sel.IsContainer && (sel.Parent == null || InView<bool>(sel, P.AutoLayout) || sel.Children.Count > 0)) parent = sel;
            else
            {
                parent = sel.Parent ?? Screen.Root;
                index = parent.Children.IndexOf(sel) + 1;
            }
        }
        while (parent.IsInstance && parent.Parent != null)
        {
            index = parent.Parent.Children.IndexOf(parent) + 1;
            parent = parent.Parent;
        }
        if (RejectCycle(parent, node)) return;
        Record();

        if (InView<bool>(parent, P.AutoLayout, view))
        {
            if (screenPoint != null && view != null)
            {
                ComputeFlowDrop(parent, view, view.ToLayout(screenPoint.Value), new List<DesignNode>());
                var siblings = parent.Children.Where(c => !c.EditorHidden).ToList();
                index = _dropIndex >= siblings.Count ? parent.Children.Count : parent.Children.IndexOf(siblings[_dropIndex]);
                _dropParent = null;
            }
            parent.Add(node, index);
        }
        else
        {
            parent.Add(node, index);
            var w = node.Get<UnitValue>(P.Width);
            var h = node.Get<UnitValue>(P.Height);
            float nw = w.IsPixels ? w.Px : 200, nh = h.IsPixels ? h.Px : 60;
            if (view != null && view.Pass.Layouts.TryGetValue(parent.Id, out var pl))
            {
                var c = pl.Content;
                Float2 at = screenPoint != null ? view.ToLayout(screenPoint.Value) - new Float2(nw, nh) * 0.5f : c.Min + (c.Size - new Float2(nw, nh)) * 0.5f;
                if (w.IsStretch) node.Base.Values[P.Width] = UnitValue.Pixels(nw);
                if (h.IsStretch) node.Base.Values[P.Height] = UnitValue.Pixels(nh);
                WriteRectBase(node, new Rect(at - c.Min, at - c.Min + new Float2(nw, nh)), c.Size);
            }
        }
        Select(node);
        Status($"Added {node.Name} to {parent.Name}");
    }

    #endregion

    #region Assets

    private void AssetsTab(float height)
    {
        Origami.ScrollView(_ui, "assetsScroll", _leftWidth, height).Padding(10, 10, 6, 10).Body(() =>
        {
            ComponentsAssets();
            Label("imgHeader", "IMAGES", 12, T.Ink.C300, UiSemi).Margin(2, 0, 8, 6);
            using (_ui.Box("images").Height(UnitValue.Auto).LayoutType(LayoutType.Grid).Columns(2).Gap(8).LineGap(8).Enter())
            {
                int i = 0;
                foreach (var (name, tex) in _assets.Images)
                {
                    var imageName = name;
                    var tile = _ui.Column("img", i++).Height(UnitValue.Auto).Rounded(10).Padding(6, 6, 6, 6).Gap(6)
                        .BackgroundColor(Th(EditorTheme.Glass))
                        .Hovered.BackgroundColor(Th(EditorTheme.Hover)).End()
                        .Cursor(PaperCursor.Pointer)
                        .OnClick(_ => ApplyImage(imageName))
                        .OnDragStart(_ => DragDrop.StartDrag(new PresetPayload { Name = imageName, Create = () => new DesignNode(NodeKind.Image, imageName).Set(P.Image, imageName).Size(tex.Width, tex.Height) }))
                        .Tooltip(imageName, $"{tex.Width} x {tex.Height}. Click to apply to the selection, drag onto a screen to place.");
                    using (tile.Enter())
                    {
                        _ui.Box("thumb").Height(70).Rounded(6).BackgroundImage(tex.Texture).IsNotInteractable();
                        Label("name", imageName, 12.5f, T.Ink.C500).TextTruncate().Width(UnitValue.Stretch());
                    }
                }
            }
            Label("imgHint", "Drag textures and fonts from the Project panel onto the window to add them.", 12, T.Ink.C200).Margin(2, 0, 8, 14).Wrap(TextWrapMode.Wrap).Width(UnitValue.Stretch());

            Label("fontHeader", "FONTS", 12, T.Ink.C300, UiSemi).Margin(2, 0, 8, 6);
            int f = 0;
            foreach (var (name, font) in _assets.Fonts)
            {
                var fontName = name;
                var own = _design.Fonts.Find(n => string.Equals(n.Name, fontName, StringComparison.OrdinalIgnoreCase));
                using (_ui.Row("fontRow", f++).Height(UnitValue.Auto).AlignItems(LayoutAlignment.Center).Gap(6).Enter())
                {
                    using (_ui.Column("font").Width(UnitValue.Stretch()).Height(UnitValue.Auto).Padding(10, 10, 8, 8).Rounded(8).Gap(2)
                        .Hovered.BackgroundColor(RowHover).End()
                        .Cursor(PaperCursor.Pointer)
                        .OnClick(_ => SetFontOnSelection(fontName))
                        .Tooltip("Click to use on the selected text").Enter())
                    {
                        Label("sample", "Aa Bb 123", 20, T.Ink.C600, font);
                        Label("name", own is { Fallback: true } ? $"{fontName}  (fallback)" : fontName, 12, T.Ink.C300);
                    }
                    if (own != null)
                        Origami.Button(_ui, "fallback", own.Fallback ? "Not fallback" : "Fallback", () =>
                        {
                            Record();
                            own.Fallback = !own.Fallback;
                            RefreshAssets();
                        }).Small().Ghost().Tooltip("Fallback fonts draw characters other fonts lack, such as another script or emoji").Show();
                }
            }
        });
    }

    private void ApplyImage(string name)
    {
        var nodes = Selected.ToList();
        if (nodes.Count == 0)
        {
            var tex = _assets.Images[name];
            InsertPreset(new DesignNode(NodeKind.Image, name).Set(P.Image, name).Size(tex.Width, tex.Height), null, null);
            return;
        }
        Record();
        foreach (var n in nodes)
            SetProp(n, n.Kind == NodeKind.Image ? P.Image : P.BackgroundImage, name);
    }

    private void SetFontOnSelection(string font)
    {
        var texts = Selected.SelectMany(n => n.Walk()).Where(n => n.Kind is NodeKind.Text or NodeKind.Input).ToList();
        if (texts.Count == 0) { Status("Select text layers to change their font"); return; }
        Record();
        foreach (var n in texts) SetProp(n, P.Font, font);
    }

    #endregion
}
