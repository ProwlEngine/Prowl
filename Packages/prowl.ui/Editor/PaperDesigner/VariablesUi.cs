// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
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

namespace Prowl.Editor.PaperDesigner;

internal sealed partial class Designer
{
    private static Color BindTint => Th(EditorTheme.Blue400);
    private readonly VariableStore _designVariables = new();
    private readonly List<string> _events = new();
    private static readonly string[] s_varTypes = { "Bool", "Number", "Text" };
    private static readonly string[] s_bindModes = { "Use value", "On or off", "Equals", "Range" };

    /// <summary>Every variable visible from a node: its own and its ancestors' first, then the document's.</summary>
    private List<string> VisibleVariables(DesignNode node)
    {
        var names = new List<string>();
        for (var n = node; n != null; n = n.Parent)
            foreach (var v in n.Variables)
                if (!names.Contains(v.Name)) names.Add(v.Name);
        foreach (var v in Doc.Variables)
            if (!names.Contains(v.Name)) names.Add(v.Name);
        return names;
    }

    private static string Summary(object value) => value switch
    {
        null => "not set",
        float f => f.ToString("0.##", CultureInfo.CurrentCulture),
        UnitValue u => u.IsPixels ? $"{u.Px:0.#}" : u.IsPercentage ? $"{u.Pct:0.#}%" : u.IsStretch ? "Fill" : u.IsAuto ? "Hug" : u.ToString(),
        Color c => $"#{(int)(c.R * 255):X2}{(int)(c.G * 255):X2}{(int)(c.B * 255):X2} {c.A * 100:0}%",
        Float4 v => $"{v.X:0.#} {v.Y:0.#} {v.Z:0.#} {v.W:0.#}",
        Gradient g => g.Type.ToString(),
        BoxShadow s => s.IsVisible ? $"{s.OffsetX:0},{s.OffsetY:0} blur {s.Blur:0}" : "none",
        string s => s.Length == 0 ? "empty" : s.Length > 18 ? s[..18] + "..." : s,
        _ => value.ToString(),
    };

    #region Variables

    private void VariablesSection(DesignNode node)
    {
        Section("variables", "Variables", () =>
        {
            if (node.Variables.Count == 0)
                Hint("hint", "Variables on a layer belong to it, so every instance of a component keeps its own value. A toggle's on state or a slider's value lives here.");
            for (int i = 0; i < node.Variables.Count; i++)
                VariableEditor(node.Variables[i], i, node);
        }, () => IconBox("add", Icons.Plus, T.Ink.C300, () =>
        {
            Record();
            node.Variables.Add(new Variable { Name = UniqueName(node.Variables, "value"), Type = VarType.Number });
        }, "Add a variable"));
    }

    private void GlobalVariablesSection()
    {
        Section("globals", "Game variables", () =>
        {
            Hint("hint", "Values the game feeds the UI, like health, score or the player's name. Put {name} in any text to show one. Bind properties to them in the Bindings section.");
            for (int i = 0; i < Doc.Variables.Count; i++)
                VariableEditor(Doc.Variables[i], i, null);
        }, () => IconBox("add", Icons.Plus, T.Ink.C300, () =>
        {
            Record();
            Doc.Variables.Add(new Variable { Name = UniqueName(Doc.Variables, "value"), Type = VarType.Number });
        }, "Add a game variable"));
    }

    private static string UniqueName(List<Variable> list, string stem)
    {
        string name = stem;
        for (int i = 2; list.Any(v => v.Name == name); i++) name = stem + i;
        return name;
    }

    private void VariableEditor(Variable v, int index, DesignNode owner)
    {
        bool instance = owner?.IsInstance == true;
        var list = owner?.Variables ?? Doc.Variables;
        using (_ui.Column("var", index).Height(UnitValue.Auto).Gap(6).Padding(10, 8).Rounded(10).BackgroundColor(Th(EditorTheme.Glass)).Enter())
        {
            using (Row("head"))
            {
                _ui.Box("dot").Size(8).Rounded(4).BackgroundColor(BindTint).IsNotInteractable();
                if (instance)
                    Label("name", v.Name, 13.5f, T.Ink.C600, UiMedium).Width(UnitValue.Stretch());
                else
                    Origami.TextField(_ui, "name", v.Name, name => RenameVariable(v, name, owner)).Mono().Height(28).Width(UnitValue.Stretch()).Show();
                if (!instance)
                {
                    Origami.Dropdown(_ui, "type", (int)v.Type, t =>
                    {
                        Record();
                        v.Type = (VarType)t;
                        v.Default = Variable.DefaultFor(v.Type);
                    }, s_varTypes).Width(84).Height(28).Show();
                    IconBox("del", Icons.Trash, T.Ink.C300, () => { Record(); list.Remove(v); }, "Remove variable");
                }
            }
            using (Row("default"))
            {
                Label("l", instance ? "This instance" : "Starts as", 12.5f, T.Ink.C300).Width(LabelWidth);
                void SetDefault(object value)
                {
                    Record("vardef" + v.GetHashCode());
                    v.Default = VariableStore.Coerce(value, v);
                    if (instance) owner.VariableOverrides.Add(v.Name);
                    if (owner != null && ComponentSync.InsideComponent(owner)) _docDirty = true;
                }
                switch (v.Type)
                {
                    case VarType.Bool:
                        Origami.Switch(_ui, "v", VariableStore.Truthy(v.Default), b => SetDefault(b)).NoLabel().Show();
                        break;
                    case VarType.Text:
                        Origami.TextField(_ui, "v", VariableStore.Format(v.Default), s => SetDefault(s)).Height(28).Width(UnitValue.Stretch()).Show();
                        break;
                    default:
                        NumValue("v", null, VariableStore.Number(v.Default), f => SetDefault(f), "0.##");
                        break;
                }
            }
            if (v.Type == VarType.Number && !instance)
            {
                using (Row("range"))
                {
                    Label("l", "Range", 12.5f, T.Ink.C300).Width(LabelWidth);
                    NumValue("min", "Min", v.Min, f => { Record("varmin" + v.GetHashCode()); v.Min = f; }, "0.##");
                    NumValue("max", "Max", v.Max, f => { Record("varmax" + v.GetHashCode()); v.Max = f; }, "0.##");
                }
            }
        }
    }

    /// <summary>
    /// Renames a variable, its copies in instances of the layer declaring it, and every binding, interaction and text
    /// template that reads this variable. Uses of another variable with the same name are left alone.
    /// </summary>
    private void RenameVariable(Variable v, string name, DesignNode owner)
    {
        name = name.Trim();
        if (name.Length == 0 || name == v.Name) return;
        Record("varname" + v.GetHashCode());
        string old = v.Name;
        var all = Doc.Screens.SelectMany(s => s.Root.Walk()).ToList();

        var declarations = new List<(DesignNode Owner, Variable Variable)> { (owner, v) };
        if (owner != null)
            foreach (var n in all)
                if (ComponentSync.MirrorsNode(n, owner.Id, Doc) && n.Variables.FirstOrDefault(x => x.Name == old) is { } copy)
                    declarations.Add((n, copy));

        var bindings = new List<Binding>();
        var interactions = new List<Interaction>();
        var texts = new List<(StyleLayer Layer, P Prop)>();
        var template = new System.Text.RegularExpressions.Regex(@"\{" + System.Text.RegularExpressions.Regex.Escape(old) + @"(?=[:}])");
        foreach (var (scope, declared) in declarations)
            foreach (var n in scope != null ? scope.Walk() : all)
            {
                if (!ReferenceEquals(VariableStore.Find(Doc, n, old).def, declared)) continue;
                bindings.AddRange(n.Bindings.Where(b => b.Variable == old));
                interactions.AddRange(n.Interactions.Where(i => i.Variable == old));
                foreach (var layer in n.Overrides.Prepend(n.Base))
                    foreach (var p in new[] { P.Text, P.Placeholder })
                        if (layer.Values.TryGetValue(p, out var text) && text is string s && template.IsMatch(s))
                            texts.Add((layer, p));
            }

        foreach (var (declaringNode, declared) in declarations)
        {
            declared.Name = name;
            if (declaringNode != null && declaringNode.VariableOverrides.Remove(old)) declaringNode.VariableOverrides.Add(name);
        }
        foreach (var b in bindings) b.Variable = name;
        foreach (var i in interactions) i.Variable = name;
        foreach (var (layer, p) in texts) layer.Values[p] = template.Replace((string)layer.Values[p], _ => "{" + name);
    }

    #endregion

    #region Bindings

    private static readonly P[] s_bindable = Props.All.Where(p => p.Id is not (P.AutoLayout or P.TransitionEase or P.TransitionDuration or P.Idle or P.IdleSpeed or P.IdleAmount)).Select(p => p.Id).ToArray();

    private void BindingsSection(DesignNode node)
    {
        var names = VisibleVariables(node);
        Section("bindings", "Bindings", () =>
        {
            if (node.Bindings.Count == 0)
                Hint("hint", names.Count == 0
                    ? "Add a variable on this layer, a parent, or as a game variable, then bind properties to it here."
                    : "Drive a property from a variable. Set the layer up how it should look, then press Use current for each end.");
            for (int i = 0; i < node.Bindings.Count; i++)
                BindingEditor(node, node.Bindings[i], i, names);
        }, () => IconBox("add", Icons.Plus, T.Ink.C300, () =>
        {
            if (names.Count == 0) { Status("Add a variable first"); return; }
            Record();
            node.BindingsOverridden = node.IsInstance;
            var prop = node.Kind == NodeKind.Text ? P.Text : P.Visible;
            node.Bindings.Add(new Binding { Prop = prop, Variable = names[0], Mode = BindMode.Value });
        }, "Bind a property"));
    }

    private void BindingEditor(DesignNode node, Binding binding, int index, List<string> names)
    {
        void Change(Action apply)
        {
            Record("bind" + node.Id + index);
            node.BindingsOverridden = node.IsInstance;
            apply();
            if (ComponentSync.InsideComponent(node)) _docDirty = true;
        }

        using (_ui.Column("bind", index).Height(UnitValue.Auto).Gap(6).Padding(10, 8).Rounded(10).BackgroundColor(Th(EditorTheme.Glass)).Enter())
        {
            using (Row("prop"))
            {
                int pi = Math.Max(0, Array.IndexOf(s_bindable, binding.Prop));
                Origami.Dropdown(_ui, "p", pi, i => Change(() => { binding.Prop = s_bindable[i]; binding.A = binding.B = null; }), s_bindable.Select(p => Props.Info(p).Label).ToArray())
                    .Searchable().Width(UnitValue.Stretch()).Height(28).Show();
                IconBox("del", Icons.Trash, T.Ink.C300, () => Change(() => node.Bindings.Remove(binding)), "Remove binding");
            }
            using (Row("var"))
            {
                int vi = names.IndexOf(binding.Variable);
                Origami.Dropdown(_ui, "v", vi, i => Change(() => binding.Variable = names[i]), names).Placeholder("Variable").Width(UnitValue.Stretch()).Height(28).Show();
                Origami.Dropdown(_ui, "m", (int)binding.Mode, i => Change(() => binding.Mode = (BindMode)i), s_bindModes).Width(110).Height(28).Show();
            }

            switch (binding.Mode)
            {
                case BindMode.Value:
                    Hint("h", "The variable's value is used as is. Numbers become pixels for sizes and positions.");
                    break;
                case BindMode.Equals:
                    using (Row("cmp"))
                    {
                        Label("l", "Equals", 12.5f, T.Ink.C300).Width(LabelWidth);
                        Origami.TextField(_ui, "c", binding.Compare, s => Change(() => binding.Compare = s)).Height(28).Width(UnitValue.Stretch()).Show();
                    }
                    CaptureRow(node, binding, true, "When equal", Change);
                    CaptureRow(node, binding, false, "Otherwise", Change);
                    break;
                case BindMode.Toggle:
                    CaptureRow(node, binding, true, "When on", Change);
                    CaptureRow(node, binding, false, "When off", Change);
                    break;
                case BindMode.Range:
                    using (Row("in"))
                    {
                        Label("l", "Variable", 12.5f, T.Ink.C300).Width(LabelWidth);
                        NumValue("min", "From", binding.InMin, f => Change(() => binding.InMin = f), "0.##");
                        NumValue("max", "To", binding.InMax, f => Change(() => binding.InMax = f), "0.##");
                    }
                    CaptureRow(node, binding, true, "At From", Change);
                    CaptureRow(node, binding, false, "At To", Change);
                    break;
            }
        }
    }

    private void CaptureRow(DesignNode node, Binding binding, bool first, string label, Action<Action> change)
    {
        using (Row(first ? "a" : "b"))
        {
            Label("l", label, 12.5f, T.Ink.C300).Width(LabelWidth);
            Label("v", Summary(first ? binding.A : binding.B), 13, T.Ink.C500, UiMono).Width(UnitValue.Stretch()).TextTruncate();
            Origami.Button(_ui, "use", "Use current", () => change(() =>
            {
                var value = DesignRenderer.ResolveFor<object>(node, binding.Prop, _editBreakpoint, _editState);
                if (first) binding.A = value; else binding.B = value;
            })).Small().Ghost().Show();
        }
    }

    private Binding BindingFor(DesignNode node, P[] props) => node.Bindings.FirstOrDefault(b => props.Contains(b.Prop));

    #endregion

    #region Preview panel

    private void PreviewPanel()
    {
        using (_ui.Column("previewPanel").Width(280).Height(UnitValue.Stretch()).Enter())
        {
            Origami.ScrollView(_ui, "previewScroll", 280, BodyHeight).Padding(0, 0, 0, 16).Body(() =>
            {
                Section("pvars", "Game variables", () =>
                {
                    if (Doc.Variables.Count == 0)
                        Hint("none", "No game variables yet. Add them in the screen settings to drive the UI from here, like a game would.");
                    for (int i = 0; i < Doc.Variables.Count; i++)
                    {
                        var v = Doc.Variables[i];
                        using (Row("pv", i))
                        {
                            Label("n", v.Name, 13, T.Ink.C500, UiMono).Width(96).TextTruncate();
                            var value = _runtime.Variables.GetGlobal(Doc, v.Name);
                            switch (v.Type)
                            {
                                case VarType.Bool:
                                    Origami.Switch(_ui, "b", VariableStore.Truthy(value), b => _runtime.Variables.SetGlobal(v.Name, b)).NoLabel().Show();
                                    break;
                                case VarType.Text:
                                    Origami.TextField(_ui, "t", VariableStore.Format(value), s => _runtime.Variables.SetGlobal(v.Name, s)).Height(28).Width(UnitValue.Stretch()).Show();
                                    break;
                                default:
                                    Origami.Slider(_ui, "n", VariableStore.Number(value), f => _runtime.Variables.SetGlobal(v.Name, f), v.Min, v.Max).ShowValue(true).Show();
                                    break;
                            }
                        }
                    }
                });
                Section("pevents", "Events", () =>
                {
                    if (_events.Count == 0)
                        Hint("none", "Send event interactions show up here. In game they are what your code listens for.");
                    for (int i = _events.Count - 1; i >= Math.Max(0, _events.Count - 12); i--)
                        Label("e", _events[i], 13, T.Ink.C500, UiMono, i);
                });
            });
        }
    }

    #endregion
}
