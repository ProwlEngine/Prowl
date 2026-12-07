// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;

namespace Prowl.OrigamiUI;

/// <summary>Fluent builder for the entries of a <see cref="NodePicker"/>, rebuilt every frame it is open.</summary>
public sealed class NodePickerBuilder
{
    internal readonly struct Entry
    {
        public Entry(string category, string label, string? tooltip, Action onPick)
        {
            Category = category; Label = label; Tooltip = tooltip; OnPick = onPick;
        }

        public string Category { get; }
        public string Label { get; }
        public string? Tooltip { get; }
        public Action OnPick { get; }
    }

    internal readonly List<Entry> _entries = [];
    internal string _hint = "Search nodes...";
    private string _section = "";

    /// <summary>The faint text in the empty search field.</summary>
    public NodePickerBuilder Placeholder(string text) { _hint = text; return this; }

    /// <summary>Starts a category: the items added after it are listed under this header.</summary>
    public NodePickerBuilder Section(string category) { _section = category; return this; }

    /// <summary>Adds one entry under the current section.</summary>
    public NodePickerBuilder Item(string label, Action onPick, string? tooltip = null)
    {
        _entries.Add(new Entry(_section, label, tooltip, onPick));
        return this;
    }

    /// <summary>Adds an entry per item, each under its own category, in the order given.</summary>
    public NodePickerBuilder Items<T>(IEnumerable<T> items, Func<T, string> category, Func<T, string> label,
        Func<T, string?> tooltip, Action<T> onPick)
    {
        foreach (T item in items)
        {
            T picked = item;
            _entries.Add(new Entry(category(item), label(item), tooltip(item), () => onPick(picked)));
        }
        return this;
    }
}

/// <summary>
/// A searchable, categorised popup for creating nodes. Like <see cref="ContextMenu"/> only one is open at
/// a time, it sits in a modal that closes on Escape or a click outside, and it keeps its own search text.
/// </summary>
public static class NodePicker
{
    private const float Width = 280f;
    private const float MaxHeight = 360f;
    private const float ListHeight = 300f;

    private static bool s_isOpen;
    private static float s_x, s_y;
    private static string s_search = "";
    private static int s_highlight = -1;
    private static Action<NodePickerBuilder>? s_build;
    private static IModal? s_modalHandle;

    public static bool IsOpen => s_isOpen;

    /// <summary>Opens the picker at a screen position, closing any open one.</summary>
    public static void Show(float x, float y, Action<NodePickerBuilder> build)
    {
        Close();
        s_isOpen = true;
        s_x = x;
        s_y = y;
        s_search = "";
        s_highlight = -1;
        s_build = build;

        s_modalHandle = new CustomDrawModal((paper, layer, _) => Draw(paper, layer))
        {
            CloseOnBackdrop = true,
            CloseOnEscape = true,
            // A click outside or Escape removes the modal without going through Close.
            OnDismissed = _ => { s_isOpen = false; s_modalHandle = null; s_build = null; },
        };
        Modal.Push(s_modalHandle);
    }

    public static void Close()
    {
        if (s_modalHandle != null)
        {
            Modal.Remove(s_modalHandle);
            s_modalHandle = null;
        }
        s_isOpen = false;
        s_build = null;
    }

    private static void Draw(Paper paper, int layer)
    {
        if (!s_isOpen || s_build == null) return;

        OrigamiTheme theme = Origami.Current;
        Scribe.FontFile? font = theme.Font;
        if (font == null) return;
        OrigamiMetrics m = theme.Metrics;

        var builder = new NodePickerBuilder();
        s_build(builder);
        List<NodePickerBuilder.Entry> matches = Filter(builder._entries);

        // Up and Down move a highlight through the matches and Enter picks it, or the first match.
        if (s_highlight >= matches.Count) s_highlight = matches.Count - 1;
        int step = KeyNav.Step(paper);
        bool reveal = step != 0 && matches.Count > 0;
        if (reveal) s_highlight = KeyNav.Next(s_highlight, matches.Count, step);
        if (matches.Count > 0 && (paper.IsKeyPressed(PaperKey.Enter) || paper.IsKeyPressed(PaperKey.KeypadEnter)))
        {
            NodePickerBuilder.Entry picked = matches[Math.Max(0, s_highlight)];
            Close();
            picked.OnPick();
            return;
        }

        using (paper.Column("npick").PositionType(PositionType.SelfDirected).Position(s_x, s_y)
            .Width(Width).Height(UnitValue.Auto).MaxHeight(MaxHeight).Layer(layer)
            .ClampToScreen()
            .BackgroundColor(theme.Popover).Rounded(m.ContainerRounding)
            .BorderColor(theme.BorderStrong).BorderWidth(1)
            .Padding(m.Padding, m.Padding, m.Padding, m.Padding).Gap(m.Spacing)
            .DropShadow(0, 14, 40, 0, theme.Shadow)
            .StopEventPropagation().Enter())
        {
            Origami.SearchField(paper, "npick_search", s_search, v => { s_search = v; s_highlight = -1; }, builder._hint).AutoFocus().Show();

            if (matches.Count == 0)
            {
                paper.Box("npick_none").Width(UnitValue.Stretch()).Height(m.RowHeight).IsNotInteractable()
                    .Text("Nothing matches.", font).TextColor(theme.Ink.C200)
                    .FontSize(m.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
                return;
            }

            Origami.ScrollView(paper, "npick_list", Width - m.Padding * 2f, ListHeight).Body(() =>
            {
                string? category = null;
                float y = 0f;
                for (int i = 0; i < matches.Count; i++)
                {
                    NodePickerBuilder.Entry entry = matches[i];
                    if (entry.Category != category)
                    {
                        category = entry.Category;
                        if (category.Length > 0)
                        {
                            paper.Box("npick_cat", i).Width(UnitValue.Stretch()).Height(20).IsNotInteractable()
                                .Margin(m.Padding, 0, m.Spacing, 0)
                                .Text(category, font).TextColor(theme.Ink.C200)
                                .FontSize(m.FontSizeSmall * 0.9f).Alignment(TextAlignment.MiddleLeft);
                            y += 20f + m.Spacing;
                        }
                    }

                    if (reveal && i == s_highlight) Origami.ScrollIntoView("npick_list", y, y + m.RowHeight);
                    y += m.RowHeight;

                    ElementBuilder row = paper.Box("npick_item", i).Width(UnitValue.Stretch()).Height(m.RowHeight)
                        .Padding(m.Padding, m.Padding, 0, 0).Rounded(m.SmallRounding)
                        .BackgroundColor(i == s_highlight ? theme.Hover : System.Drawing.Color.Transparent)
                        .Hovered.BackgroundColor(theme.Hover).End()
                        .Text(entry.Label, font).TextColor(theme.Ink.C500)
                        .FontSize(m.FontSizeSmall).Alignment(TextAlignment.MiddleLeft)
                        .OnClick(entry, (picked, _) => { Close(); picked.OnPick(); });
                    if (!string.IsNullOrEmpty(entry.Tooltip)) row.Tooltip(entry.Tooltip!);
                }
            });
        }
    }

    private static List<NodePickerBuilder.Entry> Filter(List<NodePickerBuilder.Entry> entries)
    {
        if (s_search.Length == 0) return entries;

        var matches = new List<NodePickerBuilder.Entry>();
        foreach (NodePickerBuilder.Entry entry in entries)
            if (entry.Label.Contains(s_search, StringComparison.OrdinalIgnoreCase)
                || entry.Category.Contains(s_search, StringComparison.OrdinalIgnoreCase))
                matches.Add(entry);
        return matches;
    }
}
