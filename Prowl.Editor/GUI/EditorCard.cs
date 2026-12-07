// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;

using Color = System.Drawing.Color;

namespace Prowl.Editor.GUI;

/// <summary>
/// A card for one entry of a list, as the volume profile shows its overrides: a header with an optional enable toggle,
/// a foldout title, any extra header controls and a remove button, and a body that shows while it is open.
/// </summary>
public static class EditorCard
{
    private static readonly HashSet<string> s_collapsed = [];

    /// <param name="active">Shows an enable toggle with this value, or none when null.</param>
    /// <param name="headerExtras">Controls drawn in the header before the remove button.</param>
    /// <param name="onRemove">Shows a remove button that calls this, or none when null.</param>
    public static void Draw(Paper paper, string id, string title, Action body, bool? active = null, Action<bool>? setActive = null,
        Action? headerExtras = null, Action? onRemove = null)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        bool expanded = !s_collapsed.Contains(id);
        Scribe.FontFile semi = EditorTheme.FontSemiBold ?? font;
        OrigamiMetrics m = Origami.Current.Metrics;

        using (paper.Column($"{id}_card").Height(UnitValue.Auto).Margin(m.Padding, m.Padding, 0, m.Spacing)
            .Rounded(EditorTheme.Roundness).BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Enter())
        {
            using (paper.Row($"{id}_head").Height(30).Padding(8, 6, 0, 0).Gap(6).Enter())
            {
                if (active is { } on)
                    using (paper.Box($"{id}_en_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        Origami.Checkbox(paper, $"{id}_en", on, v => setActive?.Invoke(v)).NoLabel().Show();

                using (paper.Row($"{id}_click").Width(UnitValue.Stretch()).Height(30).Gap(6).Rounded(EditorTheme.Roundness)
                    .Hovered.BackgroundColor(Color.FromArgb(13, EditorTheme.Purple400)).End()
                    .OnClick(id, (key, _) => { if (!s_collapsed.Remove(key)) s_collapsed.Add(key); }).Enter())
                {
                    paper.Box($"{id}_chev").Width(11).Height(30).IsNotInteractable()
                        .Text(expanded ? EditorIcons.ChevronDown : EditorIcons.ChevronRight, font)
                        .TextColor(EditorTheme.Ink300).FontSize(10f).Alignment(TextAlignment.MiddleCenter);
                    paper.Box($"{id}_title").Width(UnitValue.Stretch()).Height(30).IsNotInteractable()
                        .Text(title, semi).TextColor(active == false ? EditorTheme.Ink300 : EditorTheme.Ink500)
                        .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleLeft);
                }

                headerExtras?.Invoke();
                if (onRemove != null)
                    EditorGUI.HeaderIconButton(paper, $"{id}_remove", EditorIcons.Trash, Loc.Get("inspector.remove"), onRemove);
            }

            if (!expanded) return;
            using (paper.Column($"{id}_body").Height(UnitValue.Auto).Padding(0, 0, 2, m.Spacing).Enter())
                body();
        }
    }
}
