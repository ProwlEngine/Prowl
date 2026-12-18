// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Scribe;
using Prowl.Runtime.GUI.Designs;
using Prowl.Vector;

using Color = Prowl.Vector.Color;
using Gradient = Prowl.PaperUI.Gradient;
using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.PaperDesigner;

internal static class Build
{
    public static Color Hex(string hex, float alpha = 1f)
    {
        hex = hex.TrimStart('#');
        int r = Convert.ToInt32(hex[..2], 16), g = Convert.ToInt32(hex[2..4], 16), b = Convert.ToInt32(hex[4..6], 16);
        return new Color(r / 255f, g / 255f, b / 255f, alpha);
    }

    public static DesignNode Frame(string name) => new(NodeKind.Frame, name);

    public static DesignNode Text(string name, string text, float size, Color color, string font = "Geist") =>
        new DesignNode(NodeKind.Text, name)
            .Set(P.Text, text).Set(P.FontSize, size).Set(P.TextColor, color).Set(P.Font, font)
            .Set(P.Width, UnitValue.Auto).Set(P.Height, UnitValue.Auto);

    public static DesignNode With(this DesignNode node, params DesignNode[] children)
    {
        foreach (var c in children) node.Add(c);
        return node;
    }

    public static DesignNode Size(this DesignNode n, UnitValue w, UnitValue h) => n.Set(P.Width, w).Set(P.Height, h);
    public static DesignNode Hug(this DesignNode n) => n.Size(UnitValue.Auto, UnitValue.Auto);

    public static DesignNode Pin(this DesignNode n, HConstraint h, float hv, VConstraint v, float vv)
    {
        n.Set(P.ConstraintH, h).Set(P.ConstraintV, v);
        n.Set(h switch { HConstraint.Right => P.PosRight, HConstraint.Center => P.CenterX, _ => P.PosLeft }, hv);
        n.Set(v switch { VConstraint.Bottom => P.PosBottom, VConstraint.Center => P.CenterY, _ => P.PosTop }, vv);
        return n;
    }

    public static DesignNode Auto(this DesignNode n, LayoutType dir, float gap = 0, LayoutAlignment align = LayoutAlignment.Start, LayoutJustification justify = LayoutJustification.Start) =>
        n.Set(P.AutoLayout, true).Set(P.Direction, dir).Set(P.Gap, gap).Set(P.AlignItems, align).Set(P.Justify, justify);

    public static DesignNode Pad(this DesignNode n, float h, float v) =>
        n.Set(P.PaddingLeft, UnitValue.Pixels(h)).Set(P.PaddingRight, UnitValue.Pixels(h))
         .Set(P.PaddingTop, UnitValue.Pixels(v)).Set(P.PaddingBottom, UnitValue.Pixels(v));

    public static DesignNode Fill(this DesignNode n, Color c) => n.Set(P.BackgroundColor, c);
    public static DesignNode Radius(this DesignNode n, float r) => n.Set(P.Radius, new Float4(r, r, r, r));
    public static DesignNode Stroke(this DesignNode n, Color c, float w = 1) => n.Set(P.BorderColor, c).Set(P.BorderWidth, w);
    public static DesignNode Shadow(this DesignNode n, float y, float blur, Color c) => n.Set(P.Shadow, new BoxShadow(0, y, blur, 0, c));
    public static DesignNode Linear(this DesignNode n, float x1, float y1, float x2, float y2, Color a, Color b) => n.Set(P.Gradient, Gradient.Linear(x1, y1, x2, y2, a, b));

    public static DesignNode On(this DesignNode n, UiState state, P p, object v)
    {
        n.GetOrCreateLayer(null, state).Values[p] = v;
        if (n.IsInstance) n.Overridden.Add(new OverrideKey(null, state, p));
        return n;
    }

    public static DesignNode Var(this DesignNode n, string name, VarType type, object value, float min = 0, float max = 100)
    {
        n.Variables.Add(new Variable { Name = name, Type = type, Default = value, Min = min, Max = max });
        return n;
    }

    public static DesignNode Bind(this DesignNode n, P prop, string variable, BindMode mode, object a = null, object b = null, string compare = "", float from = 0, float to = 100)
    {
        n.Bindings.Add(new Binding { Prop = prop, Variable = variable, Mode = mode, A = a, B = b, Compare = compare, InMin = from, InMax = to });
        return n;
    }

    public static DesignNode Do(this DesignNode n, InteractionAction action, string variable, string value = "", InteractionTrigger trigger = InteractionTrigger.Click)
    {
        n.Interactions.Add(new Interaction { Trigger = trigger, Action = action, Variable = variable, Value = value });
        return n.Set(P.Cursor, PaperCursor.Pointer);
    }

    public static DesignNode Transition(this DesignNode n, float seconds, TransitionEase ease = TransitionEase.EaseOut) =>
        n.Set(P.TransitionDuration, seconds).Set(P.TransitionEase, ease);

    public static DesignNode At(this DesignNode n, string breakpoint, P p, object v)
    {
        n.GetOrCreateLayer(breakpoint, UiState.Normal).Values[p] = v;
        if (n.IsInstance) n.Overridden.Add(new OverrideKey(breakpoint, UiState.Normal, p));
        return n;
    }
}

/// <summary>Ready made layers the Insert tab places.</summary>
internal static class Presets
{
    private static readonly Color s_white = Color.White;
    private static readonly Color s_violet = Build.Hex("7C3AED");
    private static readonly Color s_blue = Build.Hex("2563EB");
    private static readonly Color s_muted = Build.Hex("C7D2FE", 0.7f);

    #region Presets

    public static DesignNode Button(string label, bool primary = false)
    {
        var b = Build.Frame(label)
            .Auto(LayoutType.Row, 12, LayoutAlignment.Center, LayoutJustification.Center)
            .Pad(28, 0).Size(UnitValue.Stretch(), 64).Radius(14)
            .Fill(new Color(1, 1, 1, 0.07f)).Stroke(new Color(1, 1, 1, 0.12f))
            .On(UiState.Hovered, P.BackgroundColor, new Color(1, 1, 1, 0.15f))
            .On(UiState.Hovered, P.TranslateX, 10f)
            .On(UiState.Pressed, P.ScaleX, 0.97f).On(UiState.Pressed, P.ScaleY, 0.97f)
            .On(UiState.Focused, P.BorderColor, Build.Hex("A78BFA")).On(UiState.Focused, P.BorderWidth, 2f).On(UiState.Focused, P.TranslateX, 10f)
            .Set(P.Cursor, PaperCursor.Pointer)
            .Transition(0.16f, TransitionEase.EaseOut);
        if (primary)
        {
            b.Linear(0, 0, 1, 0, s_violet, s_blue).Stroke(new Color(1, 1, 1, 0.25f))
             .Shadow(10, 30, new Color(0.49f, 0.23f, 0.93f, 0.45f))
             .On(UiState.Hovered, P.Shadow, new BoxShadow(0, 14, 44, 2, new Color(0.49f, 0.23f, 0.93f, 0.7f)));
        }
        b.With(Build.Text("Label", label, 24, s_white, "Geist SemiBold"));
        return b;
    }

    public static DesignNode InputField(string name, string placeholder) =>
        new DesignNode(NodeKind.Input, name)
            .Set(P.Placeholder, placeholder).Set(P.FontSize, 20f).Set(P.TextColor, s_white)
            .Size(UnitValue.Stretch(), 52).Pad(16, 14).Radius(10)
            .Fill(new Color(1, 1, 1, 0.06f)).Stroke(new Color(1, 1, 1, 0.14f))
            .On(UiState.Hovered, P.BorderColor, new Color(1, 1, 1, 0.3f))
            .On(UiState.Focused, P.BorderColor, s_violet).On(UiState.Focused, P.BorderWidth, 2f)
            .Set(P.Cursor, PaperCursor.Text)
            .Transition(0.12f);

    public static DesignNode Card(string name) =>
        Build.Frame(name).Auto(LayoutType.Column, 14).Pad(28, 24).Size(420, UnitValue.Auto).Radius(20)
            .Fill(Build.Hex("111827", 0.9f)).Stroke(new Color(1, 1, 1, 0.1f))
            .Shadow(20, 50, new Color(0, 0, 0, 0.5f))
            .With(
                Build.Text("Title", "Card title", 28, s_white, "Geist SemiBold"),
                Build.Text("Body", "Cards group related content. Resize me, the text wraps.", 18, s_muted)
                    .Set(P.Width, UnitValue.Stretch()).Set(P.TextWrap, TextWrapMode.Wrap));

    /// <summary>A bar whose fill follows <paramref name="variable"/> from 0 to 100. Without one it gets its own, so the preset works anywhere.</summary>
    public static DesignNode ProgressBar(string name, float percent, Color a, Color b, string variable = null)
    {
        var bar = Build.Frame(name).Size(360, 18).Radius(9).Fill(new Color(0, 0, 0, 0.45f)).Stroke(new Color(1, 1, 1, 0.12f))
            .Set(P.AutoLayout, true).Set(P.Direction, LayoutType.Row).Set(P.Clip, true);
        if (variable == null)
        {
            variable = "value";
            bar.Var(variable, VarType.Number, percent);
        }
        return bar.With(Build.Frame("Fill").Size(UnitValue.Percentage(percent), UnitValue.Stretch()).Radius(9).Linear(0, 0, 1, 0, a, b)
            .Set(P.TransitionDuration, 0.25f)
            .Bind(P.Width, variable, BindMode.Range, UnitValue.Percentage(0), UnitValue.Percentage(100)));
    }

    /// <summary>A working switch: clicking flips its own "on" variable, and the track colour and knob side follow it.</summary>
    public static DesignNode Toggle(bool on)
    {
        var off = new Color(1, 1, 1, 0.15f);
        var track = Build.Frame("Toggle").Size(56, 32).Radius(16).Fill(on ? s_violet : off)
            .Var("on", VarType.Bool, on)
            .Do(InteractionAction.ToggleVariable, "on")
            .Bind(P.BackgroundColor, "on", BindMode.Toggle, s_violet, off)
            .On(UiState.Hovered, P.Opacity, 0.9f).Transition(0.12f);
        var knob = Build.Frame("Knob").Size(24, 24).Radius(12).Fill(s_white).Shadow(2, 6, new Color(0, 0, 0, 0.3f))
            .Set(P.Interactable, false)
            .Pin(on ? HConstraint.Right : HConstraint.Left, 4, VConstraint.Center, 0).Set(P.PosLeft, 4f).Set(P.PosRight, 4f)
            .Bind(P.ConstraintH, "on", BindMode.Toggle, HConstraint.Right, HConstraint.Left);
        return track.With(knob);
    }

    /// <summary>A checkbox: a box that flips its own "checked" variable and shows a tick when set.</summary>
    public static DesignNode Checkbox(bool on) =>
        Build.Frame("Checkbox").Size(28, 28).Radius(7).Stroke(new Color(1, 1, 1, 0.3f), 2).Fill(on ? s_violet : new Color(0f, 0f, 0f, 0f))
            .Var("checked", VarType.Bool, on)
            .Do(InteractionAction.ToggleVariable, "checked")
            .Bind(P.BackgroundColor, "checked", BindMode.Toggle, s_violet, new Color(0f, 0f, 0f, 0f))
            .Bind(P.BorderColor, "checked", BindMode.Toggle, s_violet, new Color(1, 1, 1, 0.3f))
            .With(Build.Text("Tick", "OK", 12, s_white, "Geist Bold").Pin(HConstraint.Center, 0, VConstraint.Center, 0)
                .Bind(P.Visible, "checked", BindMode.Value));

    /// <summary>A working slider: pressing or dragging sets its "value" from the pointer, and the fill and thumb follow.</summary>
    public static DesignNode Slider(float percent) =>
        Build.Frame("Slider").Size(260, 24)
            .Var("value", VarType.Number, percent)
            .Do(InteractionAction.SetFromPointer, "value", "x")
            .With(
                Build.Frame("Track").Size(UnitValue.Stretch(), 6).Radius(3).Fill(new Color(1, 1, 1, 0.15f)).Set(P.Interactable, false)
                    .Pin(HConstraint.LeftRight, 0, VConstraint.Center, 0).Set(P.PosRight, 0f),
                Build.Frame("Value").Size(UnitValue.Percentage(percent), 6).Radius(3).Linear(0, 0, 1, 0, s_violet, s_blue).Set(P.Interactable, false)
                    .Pin(HConstraint.Left, 0, VConstraint.Center, 0)
                    .Bind(P.Width, "value", BindMode.Range, UnitValue.Percentage(0), UnitValue.Percentage(100)),
                Build.Frame("Thumb").Size(22, 22).Radius(11).Fill(s_white).Shadow(2, 8, new Color(0, 0, 0, 0.35f)).Set(P.Interactable, false)
                    .Pin(HConstraint.Left, 260 * percent / 100f - 11, VConstraint.Center, 0)
                    .Bind(P.PosLeft, "value", BindMode.Range, -11f, 249f),
                Build.Text("Readout", "{value:0}", 14, s_muted, "JetBrainsMono").Pin(HConstraint.Right, -44, VConstraint.Center, 0));

    /// <summary>Tabs that remember which one is picked in their own "tab" variable.</summary>
    public static DesignNode Tabs(params string[] labels)
    {
        var tabs = Build.Frame("Tabs").Auto(LayoutType.Row, 8).Hug().Set(P.Wrap, true).Var("tab", VarType.Number, 0f, 0, Math.Max(1, labels.Length - 1));
        for (int i = 0; i < labels.Length; i++)
        {
            string index = i.ToString(CultureInfo.InvariantCulture);
            tabs.Add(Build.Text(labels[i], labels[i], 18, s_muted, "Geist Medium").Pad(18, 10).Radius(20)
                .Set(P.Interactable, true).Fill(new Color(1, 1, 1, 0f))
                .Do(InteractionAction.SetVariable, "tab", index)
                .Bind(P.BackgroundColor, "tab", BindMode.Equals, new Color(1, 1, 1, 0.12f), new Color(1, 1, 1, 0f), index)
                .Bind(P.TextColor, "tab", BindMode.Equals, s_white, s_muted, index));
        }
        return tabs;
    }

    public static DesignNode Slot(int index, bool selected) =>
        Build.Frame($"Slot {index}").Size(76, 76).Radius(14)
            .Fill(new Color(0, 0, 0, 0.45f)).Stroke(selected ? Build.Hex("A78BFA") : new Color(1, 1, 1, 0.14f), selected ? 2 : 1)
            .Auto(LayoutType.Column, 0, LayoutAlignment.Start).Pad(8, 6)
            .On(UiState.Hovered, P.BackgroundColor, new Color(1, 1, 1, 0.12f)).Transition(0.1f)
            .At("Phone", P.Width, UnitValue.Pixels(96)).At("Phone", P.Height, UnitValue.Pixels(96))
            .With(Build.Text("Key", index.ToString(CultureInfo.InvariantCulture), 14, new Color(1, 1, 1, 0.6f), "JetBrainsMono"));

    #endregion
}
