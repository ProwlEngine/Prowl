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
using Gradient = Prowl.PaperUI.Gradient;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.PaperDesigner;

internal sealed partial class Designer
{
    private bool _focusText;
    private bool _independentCorners;
    private bool _independentPadding;
    private static float LabelWidth => Fs(74);

    #region Right panel

    private void RightPanel()
    {
        Splitter("rightSplit", false);
        using (_ui.Column("right").Width(_rightWidth).Height(UnitValue.Stretch()).Enter())
        {
            using (_ui.Row("rightTabs").Height(38).Padding(8, 8, 4, 0).Enter())
                Origami.Tabs(_ui, "rt", _rightTab, i => _rightTab = i).Tab("Design").Tab("Prototype").Height(34).Show();

            Origami.ScrollView(_ui, "inspector", _rightWidth, BodyHeight - 38).Padding(0, 0, 0, 24).Body(() =>
            {
                if (_rightTab == 1) PrototypeTab();
                else if (Primary == null) ScreenInspector();
                else NodeInspector();
            });
        }
    }

    private void Section(string id, string title, Action body, Action header = null)
    {
        using (_ui.Column(id).Height(UnitValue.Auto).Padding(14, 14, 12, 14).Gap(8).Enter())
        {
            using (_ui.Row("head").Height(22).AlignItems(LayoutAlignment.Center).Gap(6).Enter())
            {
                Label("title", title, 13, T.Ink.C600, UiSemi);
                _ui.Box("sp").Width(UnitValue.Stretch()).IsNotInteractable();
                header?.Invoke();
            }
            body();
        }
        Divider(id + "Line", false);
    }

    private IDisposable Row(string id, int intId = 0) => _ui.Row(id, intId).Height(UnitValue.Auto).MinHeight(28).Gap(8).AlignItems(LayoutAlignment.Center).Enter();

    /// <summary>A property label. It turns the override colour when the value lives in the current breakpoint or state layer, and clicking it then removes the override.</summary>
    private void PropLabel(string id, string text, params P[] props)
    {
        var node = Primary;
        bool overridden = node != null && props.Any(p => IsOverridden(node, p));
        bool fromComponent = !overridden && node != null && props.Any(p => IsComponentOverride(node, p));
        var bound = node == null ? null : BindingFor(node, props);
        Color color = bound != null ? BindTint : overridden ? (_editState != UiState.Normal ? StateTint : OverrideTint) : fromComponent ? ComponentTint : (Color)T.Ink.C300;
        var b = _ui.Box(id).Width(LabelWidth).Height(28)
            .Text(text, overridden || bound != null ? UiSemi : UiFont).FontSize(Fs(13.5f)).TextColor(color).Alignment(TextAlignment.MiddleLeft);
        if (bound != null)
        {
            b.Tooltip($"Bound to {bound.Variable}", "A binding drives this value while the UI runs. Edit it in the Bindings section.").IsNotInteractable();
            return;
        }
        if (overridden)
        {
            b.Cursor(PaperCursor.Pointer).Tooltip("Overridden here", "Click to remove the override and use the inherited value.")
                .OnClick(_ => ClearOverrides(node, props));
        }
        else if (fromComponent)
        {
            b.Cursor(PaperCursor.Pointer).Tooltip("Overridden on this instance", "Click to take the value from the main component again.")
                .OnClick(_ => ResetComponentOverrides(node, props));
        }
        else b.IsNotInteractable();
    }

    private void Hint(string id, string text) =>
        Label(id, text, 11.5f, T.Ink.C200).Wrap(TextWrapMode.Wrap).Width(UnitValue.Stretch());

    #endregion

    #region Field helpers

    private void Num(string id, string prefix, P p, float min = float.MinValue, float max = float.MaxValue, string format = "0.##", UnitValue? width = null)
    {
        var node = Primary;
        float value = Value<float>(node, p);
        var f = Origami.NumericField<float>(_ui, id, value, v => SetPropAll(p, Math.Clamp(v, min, max)))
            .Format(format).Height(28).Width(width ?? UnitValue.Stretch());
        if (prefix != null) f.DraggableLabel(prefix, T.Ink.C300, 1, true);
        f.Show();
    }

    private void NumValue(string id, string prefix, float value, Action<float> set, string format = "0.##", UnitValue? width = null)
    {
        var f = Origami.NumericField<float>(_ui, id, value, set).Format(format).Height(28).Width(width ?? UnitValue.Stretch());
        if (prefix != null) f.DraggableLabel(prefix, T.Ink.C300, 1, true);
        f.Show();
    }

    private void ColorProp(string id, P p)
    {
        Origami.ColorField(_ui, id, Value<Color>(Primary, p), v => SetPropAll(p, v)).Alpha(true).Width(UnitValue.Stretch()).Height(28).Show();
    }

    private void Toggle(string id, string label, P p)
    {
        Origami.Checkbox(_ui, id, Value<bool>(Primary, p), v => SetPropAll(p, v)).Label(label).Show();
    }

    private void Choice<TE>(string id, P p, string[] labels, UnitValue? width = null) where TE : struct, Enum
    {
        var values = Enum.GetValues<TE>();
        int index = Array.IndexOf(values, Value<TE>(Primary, p));
        Origami.Dropdown(_ui, id, Math.Max(0, index), i => SetPropAll(p, values[i]), labels).Width(width ?? UnitValue.Stretch()).Height(28).Show();
    }

    private void Segments<TE>(string id, P p, string[] labels) where TE : struct, Enum
    {
        var values = Enum.GetValues<TE>();
        int index = Array.IndexOf(values, Value<TE>(Primary, p));
        var g = Origami.ButtonGroup(_ui, id, index, i => SetPropAll(p, values[i])).Height(28).FullWidth();
        foreach (var l in labels) g.Item(l);
        g.Show();
    }

    /// <summary>A pixel bound where 0 means no limit for a maximum.</summary>
    private void PxField(string id, string prefix, P p, bool isMax)
    {
        float px = Value<UnitValue>(Primary, p).Px;
        if (px > 1e9f) px = 0;
        NumValue(id, prefix, px, v => SetPropAll(p, isMax && v <= 0 ? UnitValue.Pixels(float.MaxValue) : UnitValue.Pixels(MathF.Max(0, v))), "0.#");
    }

    private void IconSegments(string id, int selected, Action<int> onSelect, params (IOrigamiIcon icon, string tip)[] items)
    {
        using (_ui.Row(id).Height(28).Width(UnitValue.Stretch()).Gap(2).Padding(2).Rounded(7)
            .BackgroundColor(Th(EditorTheme.Glass)).Enter())
        {
            for (int i = 0; i < items.Length; i++)
            {
                int index = i;
                bool on = i == selected;
                _ui.Box("seg", i).Height(UnitValue.Stretch()).Rounded(5)
                    .BackgroundColor(on ? Th(EditorTheme.Neutral400) : Color.Transparent)
                    .Hovered.BackgroundColor(on ? Th(EditorTheme.Neutral500) : Th(EditorTheme.Hover)).End()
                    .Cursor(PaperCursor.Pointer)
                    .Icon(_ui, items[i].icon, on ? Color.White : (Color)T.Ink.C300, 1.4f, 14)
                    .Tooltip(items[i].tip)
                    .OnClick(_ => onSelect(index));
            }
        }
    }

    private enum SizeMode { Fixed, Fill, Hug, Percent }

    private static SizeMode ModeOf(UnitValue v) => v.IsAuto ? SizeMode.Hug : v.IsStretch ? SizeMode.Fill : v.IsPercentage ? SizeMode.Percent : SizeMode.Fixed;

    private void UnitField(string id, string prefix, P p, bool allowHug = true, bool allowFill = true)
    {
        var node = Primary;
        var v = Value<UnitValue>(node, p);
        var mode = ModeOf(v);
        if (mode == SizeMode.Hug && !allowHug)
        {
            mode = SizeMode.Fixed;
            v = UnitValue.ZeroPixels;
        }
        bool horizontal = p is P.Width or P.MinWidth or P.MaxWidth or P.PaddingLeft or P.PaddingRight or P.MarginLeft or P.MarginRight;

        using (_ui.Row(id).Height(28).Width(UnitValue.Stretch()).Gap(4).Enter())
        {
            if (mode is SizeMode.Fixed or SizeMode.Percent)
            {
                float shown = mode == SizeMode.Percent ? v.Pct : v.Px;
                if (shown > 1e9f) shown = 0;
                NumValue("n", prefix, shown, x => SetPropAll(p, mode == SizeMode.Percent ? UnitValue.Percentage(x) : UnitValue.Pixels(MathF.Max(0, x))));
            }
            else
            {
                using (_ui.Row("fixed").Height(28).Width(UnitValue.Stretch()).Rounded(6).Padding(8, 0).Gap(8).AlignItems(LayoutAlignment.Center)
                    .BackgroundColor(Th(EditorTheme.Glass)).Enter())
                {
                    Label("p", prefix, 13, T.Ink.C300);
                    Label("m", mode == SizeMode.Fill ? (v.Grow != 1 ? $"Fill x{v.Grow:0.#}" : "Fill") : "Hug", 13, T.Ink.C500, UiMedium);
                }
            }

            var modes = new List<SizeMode> { SizeMode.Fixed };
            if (allowFill) modes.Add(SizeMode.Fill);
            if (allowHug) modes.Add(SizeMode.Hug);
            modes.Add(SizeMode.Percent);
            string[] names = modes.Select(m => m switch { SizeMode.Fixed => "Fixed", SizeMode.Fill => "Fill", SizeMode.Hug => "Hug", _ => "%" }).ToArray();
            Origami.Dropdown(_ui, "mode", Math.Max(0, modes.IndexOf(mode)), i => SetMode(p, modes[i], horizontal), names)
                .Width(64).Height(28).PopoverWidth(110).Show();
        }
    }

    private void SetMode(P p, SizeMode mode, bool horizontal)
    {
        Record();
        foreach (var n in Selected) SetProp(n, p, SizeFor(n, mode, horizontal));
    }

    // A size value in the given mode matching what the node measures now on the active device
    private UnitValue SizeFor(DesignNode node, SizeMode mode, bool horizontal)
    {
        float size = 100, parentSize = 1000;
        if (ActiveView != null && ActiveView.Pass.Layouts.TryGetValue(node.Id, out var l))
        {
            size = horizontal ? l.Rect.Size.X : l.Rect.Size.Y;
            if (node.Parent != null && ActiveView.Pass.Layouts.TryGetValue(node.Parent.Id, out var pl))
                parentSize = MathF.Max(1, horizontal ? pl.Content.Size.X : pl.Content.Size.Y);
        }
        return mode switch
        {
            SizeMode.Fill => UnitValue.Stretch(),
            SizeMode.Hug => UnitValue.Auto,
            SizeMode.Percent => UnitValue.Percentage(MathF.Round(size / parentSize * 1000) / 10),
            _ => UnitValue.Pixels(MathF.Round(size)),
        };
    }

    #endregion

    #region Screen inspector

    private static readonly (string name, float w, float h, float l, float t, float r, float b)[] s_devicePresets =
    {
        ("Desktop 16:9", 1920, 1080, 0, 0, 0, 0), ("Desktop 1440p", 2560, 1440, 0, 0, 0, 0), ("4K", 3840, 2160, 0, 0, 0, 0), ("Ultrawide 21:9", 3440, 1440, 0, 0, 0, 0),
        ("Super ultrawide 32:9", 5120, 1440, 0, 0, 0, 0), ("Laptop", 1366, 768, 0, 0, 0, 0), ("Steam Deck", 1280, 800, 0, 0, 0, 0), ("Switch handheld", 1280, 720, 0, 0, 0, 0),
        ("TV with overscan", 1920, 1080, 96, 54, 96, 54), ("Tablet 4:3", 2048, 1536, 0, 60, 0, 40),
        ("Phone portrait", 1179, 2556, 0, 177, 0, 102), ("Phone landscape", 2556, 1179, 177, 0, 177, 63), ("Small phone", 750, 1334, 0, 40, 0, 0),
    };

    private void ScreenInspector()
    {
        var screen = Screen;
        Section("screen", EditingComponent ? "Component" : "Screen", () =>
        {
            using (Row("bg"))
            {
                PropLabel("l", "Background");
                Origami.ColorField(_ui, "c", screen.Root.Get<Color>(P.BackgroundColor), v => { Record("screenBg"); screen.Root.Base.Values[P.BackgroundColor] = v; })
                    .Alpha(true).Width(UnitValue.Stretch()).Height(28).Show();
            }
            Origami.Button(_ui, "editRoot", "Edit screen root layer", () => Select(screen.Root)).Height(28).FullWidth().Show();
        });

        if (!EditingComponent) Section("scaling", "UI scaling", () =>
        {
            Hint("hint", "Design at a reference resolution. In game the whole UI is scaled to the real screen, the same way every preview on the canvas is.");
            using (Row("ref"))
            {
                PropLabel("l", "Reference");
                NumValue("w", "W", screen.ReferenceWidth, v => { Record("refw"); screen.ReferenceWidth = MathF.Max(1, v); }, "0");
                NumValue("h", "H", screen.ReferenceHeight, v => { Record("refh"); screen.ReferenceHeight = MathF.Max(1, v); }, "0");
            }
            using (Row("mode"))
            {
                PropLabel("l", "Scale mode");
                Origami.Dropdown(_ui, "v", (int)screen.ScaleMode, i => { Record(); screen.ScaleMode = (ScaleMode)i; }, new[] { "Constant pixel size", "Scale with screen" })
                    .Width(UnitValue.Stretch()).Height(28).Show();
            }
            if (screen.ScaleMode == ScaleMode.ScaleWithScreen)
            {
                using (Row("match"))
                {
                    PropLabel("l", "Match");
                    Origami.Slider(_ui, "v", screen.Match, v => { Record("match"); screen.Match = v; }, 0f, 1f).Step(0.05f).ShowValue(true).Show();
                }
                using (Row("matchLabels"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Label("a", "Width", 12, T.Ink.C200);
                    _ui.Box("sp").Width(UnitValue.Stretch()).IsNotInteractable();
                    Label("b", "Height", 12, T.Ink.C200);
                }
            }
        });

        GlobalVariablesSection();

        Section("breakpoints", "Breakpoints", () =>
        {
            Hint("hint", "Named size ranges, tested against the scaled UI size. Pick one in the Editing bar at the top to override values only for screens that match it.");
            for (int i = 0; i < Doc.Breakpoints.Count; i++)
                BreakpointEditor(Doc.Breakpoints[i], i);
        }, () => IconBox("add", Icons.Plus, T.Ink.C300, () =>
        {
            RecordShared();
            Doc.Breakpoints.Add(new NamedBreakpoint { Name = $"Breakpoint {Doc.Breakpoints.Count + 1}", Range = Breakpoint.Width(0, 1280), Tint = Build.Hex("F472B6") });
        }, "Add breakpoint"));

        Section("devices", "Preview devices", () =>
        {
            Hint("hint", "Every shown device renders the screen side by side on the canvas.");
            for (int i = 0; i < Doc.Devices.Count; i++)
                DeviceEditor(Doc.Devices[i], i);
            Origami.Dropdown(_ui, "addPreset", -1, i =>
            {
                RecordShared();
                var preset = s_devicePresets[i];
                Doc.Devices.Add(new Device { Name = preset.name, Width = preset.w, Height = preset.h, SafeLeft = preset.l, SafeTop = preset.t, SafeRight = preset.r, SafeBottom = preset.b });
            }, s_devicePresets.Select(d => $"{d.name}  {d.w:0}x{d.h:0}").ToArray()).Placeholder("Add a device...").Width(UnitValue.Stretch()).Height(28).Show();
        });
    }

    private void BreakpointEditor(NamedBreakpoint bp, int index)
    {
        using (_ui.Column("bp", index).Height(UnitValue.Auto).Gap(6).Padding(10).Rounded(10)
            .BackgroundColor(Th(EditorTheme.Glass)).Enter())
        {
            using (Row("name"))
            {
                _ui.Box("dot").Size(10).Rounded(5).BackgroundColor(bp.Tint).IsNotInteractable();
                Origami.TextField(_ui, "n", bp.Name, v =>
                {
                    RecordShared("bpName" + bp.Id);
                    bp.Name = v;
                }).Placeholder("Breakpoint name").Height(28).Width(UnitValue.Stretch()).Show();
                IconBox("del", Icons.Trash, T.Ink.C300, () =>
                {
                    RecordShared();
                    Doc.Breakpoints.Remove(bp);
                    if (_editBreakpoint == bp.Id) _editBreakpoint = null;
                }, "Delete breakpoint");
            }
            var r = bp.Range;
            using (Row("w"))
            {
                Label("l", "Width", 12.5f, T.Ink.C300).Width(48);
                NumValue("min", "Min", r.MinWidth, v => { RecordShared("bp" + index); bp.Range.MinWidth = MathF.Max(0, v); }, "0");
                NumValue("max", "Max", r.MaxWidth >= float.MaxValue ? 0 : r.MaxWidth, v => { RecordShared("bp" + index); bp.Range.MaxWidth = v <= 0 ? float.MaxValue : v; }, "0");
            }
            using (Row("h"))
            {
                Label("l", "Height", 12.5f, T.Ink.C300).Width(48);
                NumValue("min", "Min", r.MinHeight, v => { RecordShared("bp" + index); bp.Range.MinHeight = MathF.Max(0, v); }, "0");
                NumValue("max", "Max", r.MaxHeight >= float.MaxValue ? 0 : r.MaxHeight, v => { RecordShared("bp" + index); bp.Range.MaxHeight = v <= 0 ? float.MaxValue : v; }, "0");
            }
            using (Row("a"))
            {
                Label("l", "Aspect", 12.5f, T.Ink.C300).Width(48);
                NumValue("min", "Min", r.MinAspect, v => { RecordShared("bp" + index); bp.Range.MinAspect = MathF.Max(0, v); }, "0.##");
                NumValue("max", "Max", r.MaxAspect >= float.MaxValue ? 0 : r.MaxAspect, v => { RecordShared("bp" + index); bp.Range.MaxAspect = v <= 0 ? float.MaxValue : v; }, "0.##");
            }
            var matching = _views.Where(vw => vw.Pass.MatchedBreakpoints.Contains(bp.Id)).Select(vw => vw.Device.Name).ToList();
            Hint("matches", matching.Count == 0 ? "No shown device matches. A max of 0 means no limit." : "Matches " + string.Join(", ", matching));
        }
    }

    private void DeviceEditor(Device device, int index)
    {
        using (Row("dev", index))
        {
            Origami.Checkbox(_ui, "shown", device.Shown, v => { RecordShared(); device.Shown = v; }).NoLabel().Show();
            Origami.TextField(_ui, "n", device.Name, v => { RecordShared("devName" + index); device.Name = v; }).Height(28).Width(UnitValue.Stretch()).Show();
            NumValue("w", null, device.Width, v => { RecordShared("dev" + index); device.Width = MathF.Max(64, v); }, "0", 62);
            NumValue("h", null, device.Height, v => { RecordShared("dev" + index); device.Height = MathF.Max(64, v); }, "0", 62);
            IconBox("del", Icons.Trash, T.Ink.C300, () => { if (Doc.Devices.Count > 1) { RecordShared(); Doc.Devices.Remove(device); } }, "Remove device");
        }
        using (Row("safe", index))
        {
            Label("l", "Safe", 12.5f, T.Ink.C300).Width(40).Tooltip("Pixels lost to notches, home bars or TV overscan. The screen root keeps its content inside them.");
            NumValue("t", "T", device.SafeTop, v => { RecordShared("safe" + index); device.SafeTop = MathF.Max(0, v); }, "0");
            NumValue("r", "R", device.SafeRight, v => { RecordShared("safe" + index); device.SafeRight = MathF.Max(0, v); }, "0");
            NumValue("b", "B", device.SafeBottom, v => { RecordShared("safe" + index); device.SafeBottom = MathF.Max(0, v); }, "0");
            NumValue("l", "L", device.SafeLeft, v => { RecordShared("safe" + index); device.SafeLeft = MathF.Max(0, v); }, "0");
        }
    }

    #endregion

    #region Node inspector

    private void NodeInspector()
    {
        var node = Primary;
        bool root = node.Parent == null;

        using (_ui.Column("header").Height(UnitValue.Auto).Padding(14, 12).Gap(8).Enter())
        {
            using (Row("name"))
            {
                _ui.Box("icon").Size(18).Icon(_ui, root ? Icons.Screen : Icons.For(node.Kind), Accent, 1.4f, 16).IsNotInteractable();
                Origami.TextField(_ui, "n", node.Name, v => { Record("name" + node.Id); node.Name = v; node.NameOverridden = node.IsInstance; }).Height(28).Width(UnitValue.Stretch()).Show();
                if (!root)
                {
                    IconBox("lock", node.Locked ? Icons.Lock : Icons.Unlock, T.Ink.C300, ToggleLock, node.Locked ? "Unlock" : "Lock");
                    IconBox("eye", node.EditorHidden ? Icons.EyeOff : Icons.Eye, T.Ink.C300, ToggleHidden, "Hide in editor");
                }
            }
            string kind = root ? "Screen root" : node.Kind switch { NodeKind.Frame => node.Get<bool>(P.AutoLayout) ? "Auto layout frame" : "Frame", NodeKind.Text => "Text", NodeKind.Image => "Image", _ => "Text input" };
            ComponentHeader(node);
            Label("kind", _selection.Count > 1 ? $"{kind}  |  editing {_selection.Count} layers" : kind, 12.5f, T.Ink.C300);

            if (_editBreakpoint != null || _editState != UiState.Normal)
            {
                var tint = _editState != UiState.Normal ? StateTint : OverrideTint;
                string bpName = _editBreakpoint == null ? null : Doc.BreakpointName(_editBreakpoint);
                string ctx = string.Join(" | ", new[] { bpName, _editState != UiState.Normal ? _editState.ToString() : null }.Where(s => s != null));
                using (_ui.Column("ctx").Height(UnitValue.Auto).Padding(10, 8).Gap(6).Rounded(8)
                    .BackgroundColor(new Color(tint.R, tint.G, tint.B, 0.14f)).BorderColor(new Color(tint.R, tint.G, tint.B, 0.5f)).BorderWidth(1).Enter())
                {
                    Label("t", $"Editing {ctx} overrides", 13, tint, UiSemi);
                    Hint("h", "Changes here only apply " + (_editState != UiState.Normal ? $"while {_editState.ToString().ToLowerInvariant()}" : "") + (_editBreakpoint != null ? $"{(_editState != UiState.Normal ? " and " : "")}on {bpName} sized screens" : "") + ". Coloured labels are overridden, click one to reset it.");
                    var layer = node.FindLayer(_editBreakpoint, _editState);
                    if (layer != null && layer.Values.Count > 0)
                        Origami.Button(_ui, "clear", $"Clear {layer.Values.Count} override{(layer.Values.Count == 1 ? "" : "s")}", () => ClearLayer(node, layer))
                            .Small().Danger().Ghost().Show();
                }
            }
        }
        Divider("headerLine", false);

        if (!root) PositionSection(node);
        if (!root) SizeSection(node);
        if (node.IsContainer) LayoutSection(node);
        if (node.Kind is NodeKind.Text or NodeKind.Input) TextSection(node);
        if (node.Kind == NodeKind.Image) ImageSection();
        FillSection();
        StrokeSection();
        EffectsSection();
        if (!root) TransformSection();
        VariablesSection(node);
        BindingsSection(node);
        BehaviourSection(node);
        StatesSection(node);
    }

    private void PositionSection(DesignNode node)
    {
        bool absolute = IsAbsolute(node);
        bool parentAuto = Value<bool>(node.Parent, P.AutoLayout);
        Section("position", "Position", () =>
        {
            if (parentAuto)
            {
                using (Row("abs"))
                {
                    PropLabel("l", "Placement", P.Absolute);
                    Origami.ButtonGroup(_ui, "v", absolute ? 1 : 0, i => SetPropAll(P.Absolute, i == 1)).Item("In flow").Item("Absolute").Height(28).FullWidth().Show();
                }
            }

            if (absolute)
            {
                using (Row("align"))
                {
                    PropLabel("l", "Align");
                    using (_ui.Row("btns").Height(28).Width(UnitValue.Stretch()).Gap(2).Enter())
                    {
                        IconBox("al", Icons.AlignLeft, T.Ink.C500, () => AlignToParent(0, -1), "Align left", size: 28);
                        IconBox("ac", Icons.AlignHCenter, T.Ink.C500, () => AlignToParent(0, 0), "Align horizontal centres", size: 28);
                        IconBox("ar", Icons.AlignRight, T.Ink.C500, () => AlignToParent(0, 1), "Align right", size: 28);
                        IconBox("at", Icons.AlignTop, T.Ink.C500, () => AlignToParent(1, -1), "Align top", size: 28);
                        IconBox("am", Icons.AlignVCenter, T.Ink.C500, () => AlignToParent(1, 0), "Align vertical centres", size: 28);
                        IconBox("ab", Icons.AlignBottom, T.Ink.C500, () => AlignToParent(1, 1), "Align bottom", size: 28);
                    }
                }

                TryLocalRect(node, out var local, out var parentSize);
                using (Row("xy"))
                {
                    PropLabel("l", "Position", P.PosLeft, P.PosRight, P.PosTop, P.PosBottom, P.CenterX, P.CenterY);
                    NumValue("x", "X", local.Min.X, v => MoveTo(node, v, null), "0.#");
                    NumValue("y", "Y", local.Min.Y, v => MoveTo(node, null, v), "0.#");
                }

                using (Row("ch"))
                {
                    PropLabel("l", "Pin X", P.ConstraintH);
                    var hValues = Enum.GetValues<HConstraint>();
                    Origami.Dropdown(_ui, "v", Array.IndexOf(hValues, Value<HConstraint>(node, P.ConstraintH)),
                        i => ChangeConstraint(node, hValues[i], null), new[] { "Left", "Right", "Left and right", "Centre" })
                        .Width(UnitValue.Stretch()).Height(28).Show();
                }
                using (Row("cv"))
                {
                    PropLabel("l", "Pin Y", P.ConstraintV);
                    var vValues = Enum.GetValues<VConstraint>();
                    Origami.Dropdown(_ui, "v", Array.IndexOf(vValues, Value<VConstraint>(node, P.ConstraintV)),
                        i => ChangeConstraint(node, null, vValues[i]), new[] { "Top", "Bottom", "Top and bottom", "Centre" })
                        .Width(UnitValue.Stretch()).Height(28).Show();
                }
                ConstraintPreview(node, parentSize);
            }
            else
            {
                using (Row("self"))
                {
                    PropLabel("l", "Align self", P.AlignSelf);
                    Choice<SelfAlign>("v", P.AlignSelf, new[] { "Auto", "Start", "Centre", "End", "Stretch" });
                }
                using (Row("mx"))
                {
                    PropLabel("l", "Margin", P.MarginLeft, P.MarginRight, P.MarginTop, P.MarginBottom);
                    UnitField("ml", "L", P.MarginLeft, false, true);
                    UnitField("mr", "R", P.MarginRight, false, true);
                }
                using (Row("my"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    UnitField("mt", "T", P.MarginTop, false, true);
                    UnitField("mb", "B", P.MarginBottom, false, true);
                }
            }
        });
    }

    /// <summary>The Figma constraint widget: a box whose edge bars light up for the pinned sides.</summary>
    private void ConstraintPreview(DesignNode node, Float2 parentSize)
    {
        var h = Value<HConstraint>(node, P.ConstraintH);
        var v = Value<VConstraint>(node, P.ConstraintV);
        using (Row("preview"))
        {
            _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
            var box = _ui.Box("box").Size(UnitValue.Stretch(), 64).Rounded(6).BackgroundColor(Th(EditorTheme.Glass)).IsNotInteractable();
            var bh = box.Handle;
            _ui.Draw(ref bh, (canvas, r) =>
            {
                var off = Color32.FromArgb(70, 255, 255, 255);
                var on = (Color32)Accent;
                var c = r.Min + r.Size * 0.5f;
                canvas.RectBorder(c.X - 22, c.Y - 14, 44, 28, 1, Color32.FromArgb(110, 255, 255, 255));
                canvas.RectFilled(r.Min.X + 8, c.Y - 1, c.X - 22 - r.Min.X - 12, 2, h is HConstraint.Left or HConstraint.LeftRight ? on : off);
                canvas.RectFilled(c.X + 26, c.Y - 1, r.Max.X - 8 - c.X - 26, 2, h is HConstraint.Right or HConstraint.LeftRight ? on : off);
                canvas.RectFilled(c.X - 1, r.Min.Y + 6, 2, c.Y - 14 - r.Min.Y - 10, v is VConstraint.Top or VConstraint.TopBottom ? on : off);
                canvas.RectFilled(c.X - 1, c.Y + 18, 2, r.Max.Y - 6 - c.Y - 18, v is VConstraint.Bottom or VConstraint.TopBottom ? on : off);
                if (h == HConstraint.Center) canvas.RectFilled(c.X - 8, c.Y - 1, 16, 2, on);
                if (v == VConstraint.Center) canvas.RectFilled(c.X - 1, c.Y - 7, 2, 14, on);
            });
        }
    }

    private void MoveTo(DesignNode node, float? x, float? y)
    {
        Record("move" + node.Id);
        foreach (var n in TopSelection())
        {
            if (!IsAbsolute(n) || !TryLocalRect(n, out var r, out var size)) continue;
            float nx = x ?? r.Min.X, ny = y ?? r.Min.Y;
            WriteRect(n, new Rect(nx, ny, nx + r.Size.X, ny + r.Size.Y), size, false, x != null, y != null);
        }
    }

    private void AlignToParent(int axis, int where)
    {
        Record();
        var nodes = TopSelection();
        Rect? bounds = null;
        if (nodes.Count > 1 && nodes.All(n => n.Parent == nodes[0].Parent))
        {
            var rects = nodes.Select(n => TryLocalRect(n, out var lr, out _) ? (Rect?)lr : null).Where(x => x != null).Select(x => x.Value).ToList();
            if (rects.Count > 1) bounds = UnionRect(rects);
        }
        foreach (var n in nodes)
        {
            if (!IsAbsolute(n) || !TryLocalRect(n, out var r, out var size)) continue;
            float start = bounds == null ? 0 : axis == 0 ? bounds.Value.Min.X : bounds.Value.Min.Y;
            float span = bounds == null ? (axis == 0 ? size.X : size.Y) : (axis == 0 ? bounds.Value.Size.X : bounds.Value.Size.Y);
            float extent = axis == 0 ? r.Size.X : r.Size.Y;
            float pos = start + (where < 0 ? 0 : where == 0 ? (span - extent) * 0.5f : span - extent);
            var moved = axis == 0 ? new Rect(pos, r.Min.Y, pos + r.Size.X, r.Max.Y) : new Rect(r.Min.X, pos, r.Max.X, pos + r.Size.Y);
            WriteRect(n, moved, size, false, axis == 0, axis == 1);
        }
    }

    /// <summary>Switches how a node is pinned while keeping it exactly where it is.</summary>
    private void ChangeConstraint(DesignNode node, HConstraint? h, VConstraint? v)
    {
        Record();
        foreach (var n in TopSelection())
        {
            bool known = TryLocalRect(n, out var r, out var size);
            if (h != null) SetProp(n, P.ConstraintH, h.Value);
            if (v != null) SetProp(n, P.ConstraintV, v.Value);
            if (known) WriteRect(n, r, size, true, h != null, v != null);
        }
    }

    private void SizeSection(DesignNode node)
    {
        bool absolute = IsAbsolute(node);
        bool stretchW = absolute && Value<HConstraint>(node, P.ConstraintH) == HConstraint.LeftRight;
        bool stretchH = absolute && Value<VConstraint>(node, P.ConstraintV) == VConstraint.TopBottom;
        Section("size", "Size", () =>
        {
            using (Row("w"))
            {
                PropLabel("l", "Width", P.Width);
                if (stretchW) Hint("s", "Stretches between its left and right pins");
                else UnitField("v", "W", P.Width);
            }
            using (Row("h"))
            {
                PropLabel("l", "Height", P.Height);
                if (stretchH) Hint("s", "Stretches between its top and bottom pins");
                else UnitField("v", "H", P.Height);
            }
            using (Row("min"))
            {
                PropLabel("l", "Min", P.MinWidth, P.MinHeight);
                PxField("w", "W", P.MinWidth, false);
                PxField("h", "H", P.MinHeight, false);
            }
            using (Row("max"))
            {
                PropLabel("l", "Max", P.MaxWidth, P.MaxHeight);
                PxField("w", "W", P.MaxWidth, true);
                PxField("h", "H", P.MaxHeight, true);
            }
            using (Row("aspect"))
            {
                PropLabel("l", "Aspect", P.AspectRatio);
                float a = Value<float>(node, P.AspectRatio);
                NumValue("v", "W/H", a < 0 ? 0 : a, x => SetPropAll(P.AspectRatio, x <= 0 ? -1f : x), "0.###");
                IconBox("lock", a > 0 ? Icons.Lock : Icons.Unlock, a > 0 ? Accent : T.Ink.C300, () =>
                {
                    if (a > 0) SetPropAll(P.AspectRatio, -1f);
                    else if (ActiveView != null && ActiveView.Pass.Layouts.TryGetValue(node.Id, out var l) && l.Rect.Size.Y > 0)
                        SetPropAll(P.AspectRatio, MathF.Round(l.Rect.Size.X / l.Rect.Size.Y * 1000) / 1000);
                }, a > 0 ? "Unlock aspect ratio" : "Lock to the current aspect ratio", size: 28);
            }
        });
    }

    private void LayoutSection(DesignNode node)
    {
        bool auto = Value<bool>(node, P.AutoLayout);
        Section("layout", auto ? "Auto layout" : "Layout", () =>
        {
            if (!auto)
            {
                Hint("hint", "Children are placed freely with pins. Turn on auto layout to stack them in a row, column, grid or stack, like flexbox.");
                Origami.Button(_ui, "add", "Add auto layout", () => SetPropAll(P.AutoLayout, true)).LeadingIcon(Icons.Plus).FullWidth().Height(30).Show();
            }
            else
            {
                var dirs = new[] { LayoutType.Row, LayoutType.Column, LayoutType.Grid, LayoutType.Overlay };
                int di = Array.IndexOf(dirs, Value<LayoutType>(node, P.Direction));
                using (Row("dir"))
                {
                    PropLabel("l", "Direction", P.Direction);
                    IconSegments("v", di, i => SetPropAll(P.Direction, dirs[i]),
                        (Icons.Row, "Row"), (Icons.Column, "Column"), (Icons.Grid, "Grid"), (Icons.Overlay, "Stack, children overlap"));
                }
                if (dirs[Math.Max(0, di)] == LayoutType.Grid)
                    using (Row("cols")) { PropLabel("l", "Columns", P.Columns); NumValue("v", null, Value<int>(node, P.Columns), x => SetPropAll(P.Columns, Math.Max(1, (int)x)), "0"); }

                using (Row("align"))
                {
                    PropLabel("l", "Alignment", P.AlignItems, P.Justify);
                    AlignmentPad(node);
                    using (_ui.Column("right").Width(UnitValue.Stretch()).Height(UnitValue.Auto).Gap(6).Enter())
                    {
                        var just = Enum.GetValues<LayoutJustification>();
                        Origami.Dropdown(_ui, "dist", Math.Max(0, Array.IndexOf(just, Value<LayoutJustification>(node, P.Justify))),
                            i => SetPropAll(P.Justify, just[i]), new[] { "Packed start", "Packed centre", "Packed end", "Space between", "Space around", "Space evenly", "Fill lines" })
                            .Width(UnitValue.Stretch()).Height(28).Show();
                        Origami.Checkbox(_ui, "stretch", Value<LayoutAlignment>(node, P.AlignItems) == LayoutAlignment.Stretch,
                            v => SetPropAll(P.AlignItems, v ? LayoutAlignment.Stretch : LayoutAlignment.Start)).Label("Stretch").Show();
                    }
                }
                using (Row("gap"))
                {
                    PropLabel("l", "Gap", P.Gap, P.LineGap);
                    Num("g", "Gap", P.Gap, 0);
                    if (Value<bool>(node, P.Wrap) || dirs[Math.Max(0, di)] == LayoutType.Grid) Num("lg", "Line", P.LineGap, 0);
                }
                using (Row("flags"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Toggle("wrap", "Wrap", P.Wrap);
                    Toggle("rev", "Reverse", P.Reverse);
                }
            }

            PaddingRows(node);
            using (Row("scroll"))
            {
                PropLabel("l", "Overflow", P.Scroll);
                Origami.ButtonGroup(_ui, "v", (int)Value<ScrollMode>(node, P.Scroll), i => SetPropAll(P.Scroll, (ScrollMode)i))
                    .Item("Clip").Item("Scroll Y").Item("Scroll X").Item("Both").Height(28).FullWidth().Show();
            }
            if (Value<ScrollMode>(node, P.Scroll) == ScrollMode.None)
            {
                using (Row("clip"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Toggle("v", "Clip content", P.Clip);
                }
            }
            else
            {
                using (Row("bar"))
                {
                    PropLabel("l", "Scrollbar", P.ScrollbarWidth, P.ScrollbarColor);
                    Num("w", null, P.ScrollbarWidth, 0, 40, "0.#", 60);
                    ColorProp("c", P.ScrollbarColor);
                }
                using (Row("preview"))
                {
                    PropLabel("l", "Preview");
                    Origami.Slider(_ui, "v", node.ScrollPreview, v => node.ScrollPreview = v, 0f, 1f).Step(0.01f).Show();
                }
                Hint("scrollHint", "Content scrolls inside this frame, it needs a fixed or fill size to scroll. The preview slider only moves it while designing. Players scroll with the wheel or by dragging the bar.");
            }
            if (auto)
                Origami.Button(_ui, "remove", "Remove auto layout", () => SetPropAll(P.AutoLayout, false)).Ghost().Small().Show();
        });
    }

    private void PaddingRows(DesignNode node)
    {
        if (_independentPadding)
        {
            using (Row("p1")) { PropLabel("l", "Padding", P.PaddingLeft, P.PaddingRight); UnitField("l2", "L", P.PaddingLeft, false, false); UnitField("r", "R", P.PaddingRight, false, false); }
            using (Row("p2")) { _ui.Box("pad").Width(LabelWidth).IsNotInteractable(); UnitField("t", "T", P.PaddingTop, false, false); UnitField("b", "B", P.PaddingBottom, false, false); }
        }
        else
        {
            using (Row("p"))
            {
                PropLabel("l", "Padding", P.PaddingLeft, P.PaddingRight, P.PaddingTop, P.PaddingBottom);
                NumValue("h", "H", Value<UnitValue>(node, P.PaddingLeft).Px, v => { SetPropAll(P.PaddingLeft, UnitValue.Pixels(MathF.Max(0, v)), "padH"); SetPropAll(P.PaddingRight, UnitValue.Pixels(MathF.Max(0, v)), "padH"); }, "0.#");
                NumValue("v", "V", Value<UnitValue>(node, P.PaddingTop).Px, v => { SetPropAll(P.PaddingTop, UnitValue.Pixels(MathF.Max(0, v)), "padV"); SetPropAll(P.PaddingBottom, UnitValue.Pixels(MathF.Max(0, v)), "padV"); }, "0.#");
            }
        }
        using (Row("pmode"))
        {
            _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
            Origami.Checkbox(_ui, "v", _independentPadding, v => _independentPadding = v).Label("Separate sides").Show();
        }
    }

    /// <summary>A 3 by 3 grid where the cell picked sets both the main axis distribution and the cross axis alignment.</summary>
    private void AlignmentPad(DesignNode node)
    {
        var dir = Value<LayoutType>(node, P.Direction);
        bool row = dir == LayoutType.Row;
        var align = Value<LayoutAlignment>(node, P.AlignItems);
        var just = Value<LayoutJustification>(node, P.Justify);
        int mainIndex = just switch { LayoutJustification.Center => 1, LayoutJustification.End => 2, _ => 0 };
        int crossIndex = align switch { LayoutAlignment.Center => 1, LayoutAlignment.End => 2, _ => 0 };
        bool stretch = align == LayoutAlignment.Stretch;
        bool distributed = just is LayoutJustification.SpaceBetween or LayoutJustification.SpaceAround or LayoutJustification.SpaceEvenly or LayoutJustification.Fill;

        using (_ui.Box("alignPad").Size(76, 76).Rounded(8).Padding(6).LayoutType(LayoutType.Grid).Columns(3)
            .BackgroundColor(Th(EditorTheme.Glass)).Enter())
        {
            for (int y = 0; y < 3; y++)
                for (int x = 0; x < 3; x++)
                {
                    int main = row ? x : y, cross = row ? y : x;
                    bool active = (distributed || main == mainIndex) && (stretch || cross == crossIndex);
                    int cm = main, cc = cross;
                    using (_ui.Box("cell", y * 3 + x).Height(21).Rounded(4).Cursor(PaperCursor.Pointer)
                        .Hovered.BackgroundColor(Color32.FromArgb(30, 255, 255, 255)).End()
                        .OnClick(_ =>
                        {
                            Record("align");
                            foreach (var n in Selected)
                            {
                                if (!distributed) SetProp(n, P.Justify, cm switch { 1 => LayoutJustification.Center, 2 => LayoutJustification.End, _ => LayoutJustification.Start });
                                if (!stretch) SetProp(n, P.AlignItems, cc switch { 1 => LayoutAlignment.Center, 2 => LayoutAlignment.End, _ => LayoutAlignment.Start });
                            }
                        }).Enter())
                    {
                        if (active)
                            _ui.Box("bar").Size(row ? 6 : 12, row ? 12 : 6).Rounded(2).Margin(UnitValue.Stretch()).BackgroundColor(Accent).IsNotInteractable();
                        else
                            _ui.Box("dot").Size(3).Rounded(1.5f).Margin(UnitValue.Stretch()).BackgroundColor(Color32.FromArgb(110, 255, 255, 255)).IsNotInteractable();
                    }
                }
        }
    }

    private static readonly string[] s_textAlignH = { "Left", "Centre", "Right" };
    private static readonly string[] s_textAlignV = { "Top", "Middle", "Bottom" };

    private void TextSection(DesignNode node)
    {
        bool input = node.Kind == NodeKind.Input;
        Section("text", input ? "Text input" : "Text", () =>
        {
            if (input)
            {
                using (Row("ph"))
                {
                    PropLabel("l", "Placeholder", P.Placeholder);
                    Origami.TextField(_ui, "v", Value<string>(node, P.Placeholder), v => SetPropAll(P.Placeholder, v, "ph" + node.Id)).Height(28).Width(UnitValue.Stretch()).Show();
                }
                using (Row("val"))
                {
                    PropLabel("l", "Initial text", P.Text);
                    Origami.TextField(_ui, "v", Value<string>(node, P.Text), v => SetPropAll(P.Text, v, "txt" + node.Id)).Height(28).Width(UnitValue.Stretch()).Show();
                }
                using (Row("flags"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Toggle("ml", "Multiline", P.Multiline);
                    Toggle("pw", "Password", P.Password);
                }
            }
            else
            {
                var field = Origami.TextArea(_ui, "content", Value<string>(node, P.Text), v => SetPropAll(P.Text, v, "txt" + node.Id), 3).Width(UnitValue.Stretch());
                if (_focusText) { field.AutoFocus().SelectAllOnFocus(); _focusText = false; }
                field.Show();
            }

            using (Row("font"))
            {
                PropLabel("l", "Font", P.Font);
                var fonts = _assets.Fonts.Keys.ToList();
                int fi = fonts.FindIndex(f => string.Equals(f, Value<string>(node, P.Font), StringComparison.OrdinalIgnoreCase));
                Origami.Dropdown(_ui, "v", Math.Max(0, fi), i => SetPropAll(P.Font, fonts[i]), fonts).Searchable().Width(UnitValue.Stretch()).Height(28).Show();
            }
            using (Row("size"))
            {
                PropLabel("l", "Size", P.FontSize, P.TextColor);
                Num("s", null, P.FontSize, 1, 1000, "0.#", 70);
                ColorProp("c", P.TextColor);
            }
            var a = (int)Value<TextAlignment>(node, P.TextAlign);
            using (Row("ah"))
            {
                PropLabel("l", "Align", P.TextAlign);
                Origami.ButtonGroup(_ui, "h", a % 3, i => SetPropAll(P.TextAlign, (TextAlignment)(a / 3 * 3 + i))).Item("Left").Item("Centre").Item("Right").Height(28).FullWidth().Show();
            }
            using (Row("av"))
            {
                _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                int v = a / 3 == 0 ? 0 : a / 3 == 1 ? 1 : 2;
                Origami.ButtonGroup(_ui, "v", v, i => SetPropAll(P.TextAlign, (TextAlignment)(i * 3 + a % 3))).Item("Top").Item("Middle").Item("Bottom").Height(28).FullWidth().Show();
            }
            if (!input)
            {
                using (Row("wrap"))
                {
                    PropLabel("l", "Wrap", P.TextWrap, P.Truncate);
                    Choice<TextWrapMode>("v", P.TextWrap, new[] { "Single line", "Wrap" });
                    Toggle("t", "Ellipsis", P.Truncate);
                }
            }
            using (Row("quality"))
            {
                PropLabel("l", "Quality", P.TextQuality);
                Choice<FontQuality>("v", P.TextQuality, new[] { "Low", "Normal", "High", "Ultra" });
            }
            using (Row("spacing"))
            {
                PropLabel("l", "Spacing", P.LetterSpacing, P.LineHeight);
                Num("ls", "Letter", P.LetterSpacing, -20, 100, "0.##");
                Num("lh", "Line", P.LineHeight, 0.5f, 4, "0.##");
            }
            using (Row("shadow"))
            {
                PropLabel("l", "Shadow", P.TextShadowColor);
                ColorProp("c", P.TextShadowColor);
            }
            if (Value<Color>(node, P.TextShadowColor).A > 0)
            {
                using (Row("shadowOffset"))
                {
                    PropLabel("l", "", P.TextShadowX, P.TextShadowY);
                    Num("x", "X", P.TextShadowX, -50, 50, "0.#");
                    Num("y", "Y", P.TextShadowY, -50, 50, "0.#");
                }
            }
            using (Row("outline"))
            {
                PropLabel("l", "Outline", P.TextOutlineColor);
                ColorProp("c", P.TextOutlineColor);
            }
            if (Value<Color>(node, P.TextOutlineColor).A > 0)
            {
                using (Row("outlineWidth"))
                {
                    PropLabel("l", "", P.TextOutlineWidth);
                    Num("w", "Width", P.TextOutlineWidth, 0, 20, "0.#");
                }
            }
            if (!input)
            {
                using (Row("rich"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Toggle("v", "Rich text tags", P.RichText);
                }
                if (Value<bool>(node, P.RichText))
                    Hint("richHint", "Use <b>, <i>, <color=#ff0>, <size=40>, <wave> and <rainbow> in the text.");
            }
        });
    }

    private void ImageSection()
    {
        Section("image", "Image", () =>
        {
            ImagePicker("img", P.Image, "Image");
            using (Row("tint")) { PropLabel("l", "Tint", P.ImageTint); ColorProp("v", P.ImageTint); }
            using (Row("mode")) { PropLabel("l", "Scaling", P.ImageScale); Segments<ImageScaleMode>("v", P.ImageScale, new[] { "Stretch", "Fit", "Fill" }); }
        });
    }

    private void ImagePicker(string id, P p, string label)
    {
        using (Row(id))
        {
            PropLabel("l", label, p);
            var names = new List<string> { "None" };
            names.AddRange(_assets.Images.Keys);
            int index = Math.Max(0, names.IndexOf(Value<string>(Primary, p)));
            Origami.Dropdown(_ui, "v", index, i => SetPropAll(p, i == 0 ? "" : names[i]), names).Width(UnitValue.Stretch()).Height(28).Show();
        }
    }

    private static readonly string[] s_gradientNames = { "Solid", "Linear", "Radial", "Box" };

    private void FillSection()
    {
        var node = Primary;
        Section("fill", "Fill", () =>
        {
            var g = Value<Gradient>(node, P.Gradient);
            using (Row("type"))
            {
                PropLabel("l", "Type", P.Gradient);
                Origami.ButtonGroup(_ui, "v", (int)g.Type, i => SetGradientType((GradientType)i, g)).Item("Solid").Item("Linear").Item("Radial").Item("Box").Height(28).FullWidth().Show();
            }
            if (g.Type == GradientType.None)
            {
                using (Row("color")) { PropLabel("l", "Colour", P.BackgroundColor); ColorProp("v", P.BackgroundColor); }
            }
            else
            {
                using (Row("c1"))
                {
                    PropLabel("l", "Colours", P.Gradient);
                    Origami.ColorField(_ui, "a", g.Color1, v => MutateAll<Gradient>(P.Gradient, x => x with { Color1 = v }, "grad")).Alpha(true).Width(UnitValue.Stretch()).Height(28).Show();
                    Origami.ColorField(_ui, "b", g.Color2, v => MutateAll<Gradient>(P.Gradient, x => x with { Color2 = v }, "grad")).Alpha(true).Width(UnitValue.Stretch()).Height(28).Show();
                }
                if (g.Type == GradientType.Linear)
                {
                    float angle = MathF.Atan2(g.Y2 - g.Y1, g.X2 - g.X1) * 180 / MathF.PI;
                    using (Row("angle"))
                    {
                        PropLabel("l", "Angle");
                        Origami.Slider(_ui, "v", angle, v =>
                        {
                            float rad = v * MathF.PI / 180;
                            float dx = MathF.Cos(rad) * 0.5f, dy = MathF.Sin(rad) * 0.5f;
                            MutateAll<Gradient>(P.Gradient, x => x with { X1 = 0.5f - dx, Y1 = 0.5f - dy, X2 = 0.5f + dx, Y2 = 0.5f + dy }, "grad");
                        }, -180f, 180f).Step(1).ShowValue(true).Show();
                    }
                }
                else
                {
                    using (Row("centre"))
                    {
                        PropLabel("l", "Centre");
                        NumValue("x", "X", g.X1, v => MutateAll<Gradient>(P.Gradient, x => x with { X1 = v }, "grad"), "0.##");
                        NumValue("y", "Y", g.Y1, v => MutateAll<Gradient>(P.Gradient, x => x with { Y1 = v }, "grad"), "0.##");
                    }
                    if (g.Type == GradientType.Radial)
                        using (Row("radius"))
                        {
                            PropLabel("l", "Radius");
                            NumValue("i", "In", g.InnerRadius, v => MutateAll<Gradient>(P.Gradient, x => x with { InnerRadius = v }, "grad"), "0.##");
                            NumValue("o", "Out", g.OuterRadius, v => MutateAll<Gradient>(P.Gradient, x => x with { OuterRadius = v }, "grad"), "0.##");
                        }
                    else
                        using (Row("box"))
                        {
                            PropLabel("l", "Box");
                            NumValue("r", "R", g.Radius, v => MutateAll<Gradient>(P.Gradient, x => x with { Radius = v }, "grad"), "0.##");
                            NumValue("f", "Soft", g.Feather, v => MutateAll<Gradient>(P.Gradient, x => x with { Feather = v }, "grad"), "0.##");
                        }
                }
            }
            ImagePicker("img", P.BackgroundImage, "Image");
        });
    }

    private void SetGradientType(GradientType type, Gradient current)
    {
        Color a = current.Type == GradientType.None ? Value<Color>(Primary, P.BackgroundColor) : (Color)current.Color1;
        if (a.A <= 0) a = Build.Hex("7C3AED");
        Color b = current.Type == GradientType.None ? Build.Hex("2563EB") : (Color)current.Color2;
        var g = type switch
        {
            GradientType.Linear => Gradient.Linear(0, 0, 1, 1, a, b),
            GradientType.Radial => Gradient.Radial(0.5f, 0.5f, 0f, 0.6f, a, b),
            GradientType.Box => Gradient.Box(0.5f, 0.5f, 0.8f, 0.8f, 0.1f, 0.3f, a, b),
            _ => Gradient.None,
        };
        SetPropAll(P.Gradient, g);
    }

    private void StrokeSection()
    {
        var node = Primary;
        Section("stroke", "Stroke and corners", () =>
        {
            using (Row("stroke"))
            {
                PropLabel("l", "Stroke", P.BorderColor, P.BorderWidth);
                Num("w", null, P.BorderWidth, 0, 200, "0.#", 64);
                ColorProp("c", P.BorderColor);
            }
            var r = Value<Float4>(node, P.Radius);
            using (Row("radius"))
            {
                PropLabel("l", "Radius", P.Radius);
                if (_independentCorners)
                {
                    using (_ui.Column("corners").Width(UnitValue.Stretch()).Height(UnitValue.Auto).Gap(4).Enter())
                    {
                        using (Row("a"))
                        {
                            NumValue("tl", "TL", r.X, v => MutateAll<Float4>(P.Radius, x => new Float4(MathF.Max(0, v), x.Y, x.Z, x.W), "radius"), "0.#");
                            NumValue("tr", "TR", r.Y, v => MutateAll<Float4>(P.Radius, x => new Float4(x.X, MathF.Max(0, v), x.Z, x.W), "radius"), "0.#");
                        }
                        using (Row("b"))
                        {
                            NumValue("bl", "BL", r.W, v => MutateAll<Float4>(P.Radius, x => new Float4(x.X, x.Y, x.Z, MathF.Max(0, v)), "radius"), "0.#");
                            NumValue("br", "BR", r.Z, v => MutateAll<Float4>(P.Radius, x => new Float4(x.X, x.Y, MathF.Max(0, v), x.W), "radius"), "0.#");
                        }
                    }
                }
                else
                {
                    NumValue("all", null, r.X, v => { v = MathF.Max(0, v); SetPropAll(P.Radius, new Float4(v, v, v, v), "radius"); }, "0.#");
                }
                IconBox("ind", Icons.Frame, _independentCorners ? Accent : T.Ink.C300, () => _independentCorners = !_independentCorners, "Independent corners", size: 28);
            }
        });
    }

    private void EffectsSection()
    {
        var node = Primary;
        Section("effects", "Effects", () =>
        {
            var s = Value<BoxShadow>(node, P.Shadow);
            bool on = s.IsVisible;
            using (Row("shadow"))
            {
                PropLabel("l", "Shadow", P.Shadow);
                Origami.Checkbox(_ui, "on", on, v => SetPropAll(P.Shadow, v ? new BoxShadow(0, 8, 24, 0, new Color(0, 0, 0, 0.45f)) : BoxShadow.None)).Label(on ? "Drop shadow" : "None").Show();
            }
            if (on)
            {
                using (Row("o"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    NumValue("x", "X", s.OffsetX, v => MutateAll<BoxShadow>(P.Shadow, x => x with { OffsetX = v }, "shadow"), "0.#");
                    NumValue("y", "Y", s.OffsetY, v => MutateAll<BoxShadow>(P.Shadow, x => x with { OffsetY = v }, "shadow"), "0.#");
                }
                using (Row("b"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    NumValue("blur", "Blur", s.Blur, v => MutateAll<BoxShadow>(P.Shadow, x => x with { Blur = MathF.Max(0, v) }, "shadow"), "0.#");
                    NumValue("spread", "Spread", s.Spread, v => MutateAll<BoxShadow>(P.Shadow, x => x with { Spread = v }, "shadow"), "0.#");
                }
                using (Row("c"))
                {
                    _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                    Origami.ColorField(_ui, "v", s.Color, v => MutateAll<BoxShadow>(P.Shadow, x => x with { Color = v }, "shadow")).Alpha(true).Width(UnitValue.Stretch()).Height(28).Show();
                }
            }
            using (Row("opacity"))
            {
                PropLabel("l", "Opacity", P.Opacity);
                Origami.Slider(_ui, "v", Value<float>(node, P.Opacity), v => SetPropAll(P.Opacity, v), 0f, 1f).Step(0.01f).ShowValue(true).Show();
            }
            using (Row("blur"))
            {
                PropLabel("l", "Glass blur", P.BackdropBlur);
                Origami.Slider(_ui, "v", Value<float>(node, P.BackdropBlur), v => SetPropAll(P.BackdropBlur, v), 0f, 40f).Step(0.5f).ShowValue(true).Show();
            }
        });
    }

    private void TransformSection()
    {
        Section("transform", "Transform", () =>
        {
            using (Row("t")) { PropLabel("l", "Translate", P.TranslateX, P.TranslateY); Num("x", "X", P.TranslateX); Num("y", "Y", P.TranslateY); }
            using (Row("s")) { PropLabel("l", "Scale", P.ScaleX, P.ScaleY); Num("x", "X", P.ScaleX, -10, 10, "0.###"); Num("y", "Y", P.ScaleY, -10, 10, "0.###"); }
            using (Row("r")) { PropLabel("l", "Rotate", P.Rotate); Num("v", "Deg", P.Rotate, -3600, 3600, "0.#"); }
            using (Row("k")) { PropLabel("l", "Skew", P.SkewX, P.SkewY); Num("x", "X", P.SkewX, -89, 89, "0.#"); Num("y", "Y", P.SkewY, -89, 89, "0.#"); }
            using (Row("o")) { PropLabel("l", "Origin", P.OriginX, P.OriginY); Num("x", "X", P.OriginX, -2, 3, "0.##"); Num("y", "Y", P.OriginY, -2, 3, "0.##"); }
            Hint("hint", "Transforms are visual only, layout ignores them. They animate smoothly between states.");
        });
    }

    private static readonly PaperCursor[] s_cursors = { PaperCursor.Inherit, PaperCursor.Default, PaperCursor.Pointer, PaperCursor.Text, PaperCursor.Grab, PaperCursor.Crosshair, PaperCursor.NotAllowed, PaperCursor.Help };

    private void BehaviourSection(DesignNode node)
    {
        Section("behaviour", "Behaviour", () =>
        {
            using (Row("vis"))
            {
                PropLabel("l", "In game", P.Visible);
                Toggle("v", "Visible", P.Visible);
            }
            using (Row("ptr"))
            {
                PropLabel("l", "Pointer", P.Interactable, P.HookToParent);
                Toggle("v", "Blocks pointer", P.Interactable);
            }
            using (Row("hook"))
            {
                _ui.Box("pad").Width(LabelWidth).IsNotInteractable();
                Toggle("v", "Share parent hover", P.HookToParent);
            }
            using (Row("cursor"))
            {
                PropLabel("l", "Cursor", P.Cursor);
                int ci = Math.Max(0, Array.IndexOf(s_cursors, Value<PaperCursor>(node, P.Cursor)));
                Origami.Dropdown(_ui, "v", ci, i => SetPropAll(P.Cursor, s_cursors[i]), s_cursors.Select(c => c == PaperCursor.Inherit ? "Inherit" : c.ToString()).ToArray())
                    .Width(UnitValue.Stretch()).Height(28).Show();
            }
            using (Row("focus"))
            {
                PropLabel("l", "Navigation", P.Focusable, P.DefaultFocus);
                Toggle("f", "Focusable", P.Focusable);
                Toggle("d", "Starts focused", P.DefaultFocus);
            }
            if (node.Parent?.Parent == null)
                using (Row("safe"))
                {
                    PropLabel("l", "Safe area", P.IgnoreSafeArea);
                    Toggle("v", "Ignore, reach the real edges", P.IgnoreSafeArea);
                }
            using (Row("layer"))
            {
                PropLabel("l", "Layer", P.Layer);
                NumValue("v", null, Value<int>(node, P.Layer), v => SetPropAll(P.Layer, (int)v), "0");
            }
            if (!Value<bool>(node, P.Visible))
                Hint("hiddenHint", "Hidden in game. Hidden layers stay faintly visible here only while selected.");
        });
    }

    private void StatesSection(DesignNode node)
    {
        Section("states", "States and transitions", () =>
        {
            Hint("hint", "Pick Hover, Pressed or Focus in the Editing bar and change any property to style that state. The canvas previews it on the selected layer.");
            bool hasStates = node.Overrides.Any(o => o.State != UiState.Normal && o.Values.Count > 0);
            if (hasStates && !Value<bool>(node, P.Interactable) && !Value<bool>(node, P.HookToParent))
                Label("pointerWarn", "This layer does not block the pointer, so it is never hovered or pressed itself in game. Turn on Share parent hover, or Blocks pointer.", 12.5f, OverrideTint)
                    .Wrap(TextWrapMode.Wrap).Width(UnitValue.Stretch());
            using (Row("jump"))
            {
                foreach (var state in new[] { UiState.Hovered, UiState.Pressed, UiState.Focused })
                {
                    var layer = node.FindLayer(null, state);
                    string text = state switch { UiState.Hovered => "Hover", UiState.Pressed => "Pressed", _ => "Focus" };
                    if (layer != null && layer.Values.Count > 0) text += $" ({layer.Values.Count})";
                    var s = state;
                    var b = Origami.Button(_ui, "s" + (int)state, text, () => _editState = _editState == s ? UiState.Normal : s).Small().Height(28).FullWidth();
                    if (_editState == state) b.Primary(); else b.Ghost();
                    b.Show();
                }
            }
            using (Row("dur"))
            {
                PropLabel("l", "Duration", P.TransitionDuration);
                Origami.Slider(_ui, "v", Value<float>(node, P.TransitionDuration), v => SetPropAll(P.TransitionDuration, v), 0f, 1f).Step(0.01f).ShowValue(true).Show();
            }
            using (Row("ease"))
            {
                PropLabel("l", "Easing", P.TransitionEase);
                Choice<TransitionEase>("v", P.TransitionEase, Enum.GetNames<TransitionEase>());
            }

            using (Row("appear"))
            {
                PropLabel("l", "Appear", P.Appear);
                Choice<AppearAnimation>("v", P.Appear, new[] { "None", "Fade", "Slide up", "Slide down", "Slide left", "Slide right", "Pop" });
                IconBox("replay", Icons.Play, T.Ink.C300, () => _appearStart = _ui.Time, "Replay appear animations on the canvas", size: 28);
            }
            if (Value<AppearAnimation>(node, P.Appear) != AppearAnimation.None)
            {
                using (Row("appearNums"))
                {
                    PropLabel("l", "", P.AppearDelay, P.AppearDuration);
                    Num("d", "Delay", P.AppearDelay, 0f, 10f, "0.##");
                    Num("t", "Time", P.AppearDuration, 0.01f, 10f, "0.##");
                }
            }
            using (Row("disappear"))
            {
                PropLabel("l", "Disappear", P.Disappear, P.DisappearDuration);
                Choice<AppearAnimation>("v", P.Disappear, new[] { "None", "Fade", "Slide up", "Slide down", "Slide left", "Slide right", "Pop" });
                if (Value<AppearAnimation>(node, P.Disappear) != AppearAnimation.None)
                    Num("t", "Time", P.DisappearDuration, 0.01f, 10f, "0.##");
            }
            using (Row("idle"))
            {
                PropLabel("l", "Idle loop", P.Idle);
                Choice<IdleAnimation>("v", P.Idle, new[] { "None", "Pulse", "Spin", "Bob", "Sway", "Blink" });
            }
            if (Value<IdleAnimation>(node, P.Idle) != IdleAnimation.None)
            {
                using (Row("idleNums"))
                {
                    PropLabel("l", "", P.IdleSpeed, P.IdleAmount);
                    Num("s", "Hz", P.IdleSpeed, 0f, 20f, "0.##");
                    Num("a", "Amt", P.IdleAmount, 0f, 20f, "0.##");
                }
            }

            var layers = node.Overrides.Where(o => o.Values.Count > 0).ToList();
            if (layers.Count > 0)
            {
                Label("ovTitle", "Overrides on this layer", 12.5f, T.Ink.C300, UiSemi).MarginTop(6);
                int i = 0;
                foreach (var layer in layers)
                {
                    var l = layer;
                    string name = string.Join(" | ", new[] { l.Breakpoint == null ? null : Doc.BreakpointName(l.Breakpoint), l.State != UiState.Normal ? l.State.ToString() : null }.Where(x => x != null));
                    using (Row("ov", i++))
                    {
                        var tint = l.State != UiState.Normal ? StateTint : OverrideTint;
                        _ui.Box("dot").Size(8).Rounded(4).BackgroundColor(tint).IsNotInteractable();
                        Label("n", name, 13, T.Ink.C500, UiMedium).Cursor(PaperCursor.Pointer)
                            .Tooltip(string.Join(", ", l.Values.Keys.Select(k => Props.Info(k).Label)))
                            .OnClick(_ => { _editBreakpoint = l.Breakpoint; _editState = l.State; });
                        Label("c", $"{l.Values.Count} prop{(l.Values.Count == 1 ? "" : "s")}", 12, T.Ink.C200);
                        _ui.Box("sp").Width(UnitValue.Stretch()).IsNotInteractable();
                        IconBox("x", Icons.Trash, T.Ink.C300, () => ClearLayer(node, l), "Remove these overrides");
                    }
                }
            }
        });
    }

    #endregion

    #region Prototype

    private static readonly string[] s_triggerNames = { "On click", "Pointer enter", "Pointer leave", "Focus", "Unfocus" };
    private static readonly string[] s_inputTriggerNames = [.. s_triggerNames, "Text change", "Submit (Enter)"];
    private static readonly string[] s_actionNames = { "Navigate to", "Back", "Toggle visibility", "Show", "Hide", "Set variable", "Toggle variable", "Change variable by", "Set from pointer", "Send event" };

    private void PrototypeTab()
    {
        var node = Primary;
        if (node == null)
        {
            Section("proto", "Prototype", () =>
            {
                Hint("h1", "Select a layer to give it interactions. Clicking Play in the top bar opens a live preview where buttons hover, press, take focus and run their interactions.");
            });
            return;
        }

        Section("interactions", "Interactions", () =>
        {
            if (node.Interactions.Count == 0)
                Hint("none", "No interactions yet. Add one to make this layer navigate, go back or show and hide other layers in the preview.");

            for (int i = 0; i < node.Interactions.Count; i++)
            {
                var it = node.Interactions[i];
                int slot = i;
                using (_ui.Column("it", i).Height(UnitValue.Auto).Gap(6).Padding(10).Rounded(10).BackgroundColor(Th(EditorTheme.Glass)).Enter())
                {
                    using (Row("trigger"))
                    {
                        Origami.Dropdown(_ui, "t", (int)it.Trigger, v => { Record(); it.Trigger = (InteractionTrigger)v; node.InteractionsOverridden = node.IsInstance; }, node.Kind == NodeKind.Input ? s_inputTriggerNames : s_triggerNames).Width(UnitValue.Stretch()).Height(28).Show();
                        IconBox("del", Icons.Trash, T.Ink.C300, () => { Record(); node.Interactions.Remove(it); node.InteractionsOverridden = node.IsInstance; }, "Remove interaction");
                    }
                    using (Row("action"))
                        Origami.Dropdown(_ui, "a", (int)it.Action, v => { Record(); it.Action = (InteractionAction)v; it.Target = ""; node.InteractionsOverridden = node.IsInstance; }, s_actionNames).Width(UnitValue.Stretch()).Height(28).Show();

                    if (it.Action == InteractionAction.NavigateTo)
                    {
                        var screens = ProjectScreens();
                        int index = screens.FindIndex(s => s.Id == it.Target);
                        using (Row("target"))
                            Origami.Dropdown(_ui, "s", index, v => { Record(); it.Target = screens[v].Id; node.InteractionsOverridden = node.IsInstance; }, screens.Select(s => s.Name).ToArray())
                                .Placeholder(screens.Count == 0 ? "No Screen assets in the project" : "Pick a screen").Width(UnitValue.Stretch()).Height(28).Show();
                    }
                    else if (it.Action is InteractionAction.SetVariable or InteractionAction.ToggleVariable or InteractionAction.StepVariable or InteractionAction.SetFromPointer)
                    {
                        var names = VisibleVariables(node);
                        using (Row("var"))
                            Origami.Dropdown(_ui, "v", names.IndexOf(it.Variable), v => { Record(); it.Variable = names[v]; node.InteractionsOverridden = node.IsInstance; }, names)
                                .Placeholder(names.Count == 0 ? "Add a variable first" : "Pick a variable").Width(UnitValue.Stretch()).Height(28).Show();
                        if (it.Action == InteractionAction.SetVariable)
                            using (Row("val"))
                            {
                                Label("l", "To", 12.5f, T.Ink.C300).Width(40);
                                Origami.TextField(_ui, "v", it.Value, v => { Record("ival" + node.Id + slot); it.Value = v; node.InteractionsOverridden = node.IsInstance; }).Height(28).Width(UnitValue.Stretch()).Show();
                            }
                        else if (it.Action == InteractionAction.StepVariable)
                            using (Row("val"))
                            {
                                Label("l", "By", 12.5f, T.Ink.C300).Width(40);
                                NumValue("v", null, VariableStore.Number(it.Value), v => { Record("ival" + node.Id + slot); it.Value = v.ToString(System.Globalization.CultureInfo.InvariantCulture); node.InteractionsOverridden = node.IsInstance; }, "0.##");
                            }
                        else if (it.Action == InteractionAction.SetFromPointer)
                        {
                            using (Row("axis"))
                                Origami.ButtonGroup(_ui, "a", it.Value == "y" ? 1 : 0, v => { Record(); it.Value = v == 1 ? "y" : "x"; node.InteractionsOverridden = node.IsInstance; })
                                    .Item("Across").Item("Down").Height(28).FullWidth().Show();
                            Hint("ph", "Pressing or dragging on this layer sets the variable from where the pointer is, between its min and max. Made for sliders.");
                        }
                    }
                    else if (it.Action == InteractionAction.Event)
                    {
                        using (Row("evt"))
                            Origami.TextField(_ui, "e", it.Target, v => { Record("ievt" + node.Id + slot); it.Target = v; node.InteractionsOverridden = node.IsInstance; })
                                .Placeholder("Event name, like StartGame").Mono().Height(28).Width(UnitValue.Stretch()).Show();
                    }
                    else if (it.Action != InteractionAction.Back)
                    {
                        var candidates = Screen.Root.Walk().Skip(1).ToList();
                        int index = candidates.FindIndex(n => n.Id == it.Target);
                        using (Row("target"))
                            Origami.Dropdown(_ui, "n", index, v => { Record(); it.Target = candidates[v].Id; node.InteractionsOverridden = node.IsInstance; }, candidates.Select(n => new string(' ', (n.Depth - 1) * 2) + n.Name).ToArray())
                                .Searchable().Placeholder("Pick a layer").Width(UnitValue.Stretch()).Height(28).Show();
                    }
                }
            }

            Origami.Button(_ui, "add", "Add interaction", () =>
            {
                Record();
                node.InteractionsOverridden = node.IsInstance;
                node.Interactions.Add(new Interaction { Trigger = InteractionTrigger.Click, Action = InteractionAction.NavigateTo, Target = "" });
                if (!node.Base.Values.ContainsKey(P.Cursor)) node.Base.Values[P.Cursor] = PaperCursor.Pointer;
            }).LeadingIcon(Icons.Plus).FullWidth().Height(30).Show();

            Origami.Button(_ui, "play", "Preview from this screen", StartPreview).LeadingIcon(Icons.Play).Primary().FullWidth().Height(30).Show();
        });
    }

    #endregion
}
