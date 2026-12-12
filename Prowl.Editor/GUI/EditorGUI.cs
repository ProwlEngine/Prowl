// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;

using Color = System.Drawing.Color;
using TextAlign = Prowl.Runtime.TextMeshAnchor;
using VColor = Prowl.Vector.Color;

namespace Prowl.Editor.GUI;

/// <summary>
/// Shared immediate-mode building blocks for the editor's own panels and inspectors
/// </summary>
public static class EditorGUI
{
    // =====================================================================
    //  Rows
    // =====================================================================

    /// <summary>While set, rows whose label does not contain it are skipped, and section headers and dividers are hidden. Used by the Preferences search.</summary>
    public static string? RowFilter { get; set; }

    /// <summary>How many rows have passed <see cref="RowFilter"/> since it was last reset.</summary>
    public static int RowFilterMatches { get; set; }

    /// <summary>
    /// A label on the left taking the theme's LabelWidthPercent of the row's width (40% by default) and
    /// the caller's control taking the rest. When <paramref name="separator"/> is false (the inspector default) rows
    /// are spaced with a bottom gap; when true a 1px divider is drawn beneath the row. An empty
    /// <paramref name="label"/> gives the control the full width.
    /// </summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">A unique element id for the row.</param>
    /// <param name="label">The label text; empty for no label.</param>
    /// <param name="drawControl">Draws the row's control.</param>
    /// <param name="separator">Whether to draw a divider beneath the row instead of a bottom gap.</param>
    /// <param name="compact">Whether to use the compact (theme editor) style with no horizontal padding.</param>
    /// <param name="minHeight">The minimum row height, or 0 to use the theme's row height.</param>
    /// <param name="tooltip">An optional description shown when hovering the label, in a tooltip
    /// titled with the label's full text. When <c>null</c>, the label's full text is shown as a
    /// tooltip only if it is too wide and has been truncated.</param>
    public static void Row(Paper paper, string id, string label, Action drawControl,
        bool separator = false, bool compact = false, float minHeight = 0f, string? tooltip = null)
    {
        if (RowFilter != null)
        {
            if (!label.Contains(RowFilter, StringComparison.OrdinalIgnoreCase)) return;
            RowFilterMatches++;
        }

        OrigamiMetrics m = Origami.Current.Metrics;

        if (!separator)
        {
            // Inspector rhythm: the between-row gap is a Spacing-driven bottom margin (not vertical
            // padding) so hand-drawn rows line up with the reflection-drawn PropertyGrid. Compact rows
            // rely on their host column's Gap instead, so they take no bottom margin.
            DrawRowLine(paper, id, label, drawControl, m, compact, minHeight,
                vpad: 0, bottomMargin: compact ? 0f : m.SpacingLarge, tooltip);
            return;
        }

        // A Spacing-driven gap after the divider, so between-setting spacing tracks the theme's Spacing.
        using (paper.Column(id).Height(UnitValue.Auto).MarginBottom(m.Spacing).Enter())
        {
            DrawRowLine(paper, $"{id}_r", label, drawControl, m, compact, minHeight,
                vpad: m.PaddingSmall, bottomMargin: 0, tooltip);
            paper.Box($"{id}_d").Height(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
        }
    }

    private static void DrawRowLine(Paper paper, string id, string label, Action drawControl,
        OrigamiMetrics m, bool compact, float minHeight, float vpad, float bottomMargin, string? tooltip)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        float rh = minHeight > 0f ? minHeight : m.RowHeight;
        // Compact rows (theme editor) use a brighter, smaller label and no horizontal padding since the
        // hosting column already pads; standard rows use the muted label + a PaddingLarge gutter.
        float hpad = compact ? 0f : m.PaddingLarge;
        Color labelColor = compact ? EditorTheme.Ink500 : Origami.Current.Ink.C300;
        float labelSize = compact ? EditorTheme.FontSizeSmall : m.FontSize;
        using (paper.Row(id).Height(UnitValue.Auto).MinHeight(rh)
            .Padding(hpad, vpad).Gap(m.Padding)
            .MarginBottom(bottomMargin).Enter())
        {
            if (!string.IsNullOrEmpty(label) && font != null)
            {
                // The label and control split the space left after the gap by the theme's
                // LabelWidthPercent (40/60 by default).
                paper.Box($"{id}_l").Width(m.LabelColumnWidth).Height(rh)
                    .Margin(0, UnitValue.StretchOne)
                    .Text(label, font).TextColor(labelColor).FontSize(labelSize)
                    .Alignment(TextAlignment.MiddleLeft).TextTruncate()
                    .TooltipIfTruncated(label, tooltip);
            }

            // The control sizes to its widget and centers via stretch margins. (A forced MinHeight here
            // used to top-align the widget while the label stayed centered, so they didn't line up.)
            using (paper.Box($"{id}_c").Width(m.ControlColumnWidth).Height(UnitValue.Auto).Margin(0, UnitValue.StretchOne).Enter())
                drawControl();
        }
    }

    /// <summary>A labelled row that grows with its control, so a multi-select's wrapped chips reflow
    /// the column instead of overlapping the next field.</summary>
    public static void MultiSelectRow(Paper paper, string id, string label, Action drawControl)
    {
        OrigamiTheme theme = Origami.Current;
        OrigamiMetrics m = theme.Metrics;
        Scribe.FontFile? font = EditorTheme.DefaultFont;

        using (paper.Row(id).Height(UnitValue.Auto).MinHeight(m.RowHeight).Padding(m.PaddingLarge, 0).Gap(m.Padding).Enter())
        {
            if (font != null && !string.IsNullOrEmpty(label))
            {
                // Label/control split by the theme's LabelWidthPercent, matching Row().
                paper.Box($"{id}_lbl")
                    .Width(m.LabelColumnWidth).Height(m.RowHeight).Margin(0, UnitValue.Stretch())
                    .Text(label, font).TextColor(theme.Ink.C300)
                    .FontSize(m.FontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate()
                    .TooltipIfTruncated(label);
            }

            using (paper.Box($"{id}_c").Width(m.ControlColumnWidth).Height(UnitValue.Auto).Enter())
                drawControl();
        }
    }

    /// <summary>A settings-window row (label + control with a bottom divider by default).</summary>
    public static void SettingsRow(Paper paper, string id, string label, Action drawControl,
        bool separator = true, bool compact = false, string? tooltip = null)
        => Row(paper, id, label, drawControl, separator, compact, tooltip: tooltip);

    /// <summary>A label + pill-toggle settings row (respects the label gutter).</summary>
    public static void SettingsToggle(Paper paper, string id, string label, bool value,
        Action<bool> setter, bool separator = true, bool compact = false, string? tooltip = null)
        => SettingsRow(paper, id, label, () =>
        {
            using (paper.Row($"{id}_tw").Height(Origami.Current.Metrics.RowHeight)
                .Margin(0, UnitValue.StretchOne).Enter())
                Origami.Switch(paper, $"{id}_sw", value, setter).NoLabel().Show();
        }, separator, compact: compact, tooltip: tooltip);

    /// <summary>A label + slider settings row. The value is rounded to 2 decimals before
    /// <paramref name="setter"/> is called; <paramref name="format"/> controls the readout.</summary>
    public static void SettingsSlider(Paper paper, string id, string label, float value, float min, float max,
        Action<float> setter, string format = "F2", bool separator = true, bool compact = false)
        => SettingsRow(paper, id, label, () =>
            Origami.Slider(paper, $"{id}_v", value, v => setter(MathF.Round(v, 2)), min, max)
                .Format(format).Show(), separator, compact: compact);

    /// <summary>A label + colour-field settings row editing a "#RRGGBB" hex string.</summary>
    public static void SettingsColorField(Paper paper, string id, string label, Func<string> get,
        Action<string> setter, bool separator = true, bool compact = false)
        => SettingsRow(paper, id, label, () =>
            Origami.ColorField(paper, $"{id}_v", HexToVColor(get()), v => setter(VColorToHex(v)))
                .Width(130f).Show(), separator, compact: compact);

    // =====================================================================
    //  Project Settings row helpers — Row + widget + auto EditorRegistries.SaveSettings()
    // =====================================================================

    /// <summary> A label + text field settings row. Calls EditorRegistries.SaveSettings() on change. </summary>
    public static void SettingsTextField(Paper paper, string id, string label, string value, Action<string> setter)
        => Row(paper, id, label, () =>
            Origami.TextField(paper, $"{id}_v", value, v => { setter(v); EditorRegistries.SaveSettings(); }).CommitOnEnter().Show());

    /// <summary> A label + int slider settings row. Calls EditorRegistries.SaveSettings() on change. </summary>
    public static void SettingsIntSlider(Paper paper, string id, string label, int value, int min, int max, Action<int> setter)
        => Row(paper, id, label, () =>
            Origami.IntSlider(paper, $"{id}_v", value, v => { setter(v); EditorRegistries.SaveSettings(); }, min, max).Show());

    /// <summary> A label + enum dropdown settings row. Calls EditorRegistries.SaveSettings() on change. </summary>
    public static void SettingsEnumDropdown<T>(Paper paper, string id, string label, T value, Action<T> setter, string? tooltip = null) where T : struct, Enum
        => Row(paper, id, label, () =>
            EnumDropdown(paper, $"{id}_v", value, v => { setter(v); EditorRegistries.SaveSettings(); }).Show(), tooltip: tooltip);

    /// <summary> A checkbox with a right-aligned label settings row. Calls EditorRegistries.SaveSettings() on change. </summary>
    public static void SettingsCheckbox(Paper paper, string id, string label, bool value, Action<bool> setter)
        => Origami.Checkbox(paper, id, value, v => { setter(v); EditorRegistries.SaveSettings(); })
            .LabelRight(label).Show();

    /// <summary> A label + slider settings row with a readout. Calls EditorRegistries.SaveSettings() on change. </summary>
    public static void SettingsSliderField(Paper paper, string id, string label, float value, float min, float max,
        Action<float> setter, string format = "F2")
        => Row(paper, id, label, () =>
            Origami.Slider(paper, $"{id}_v", value, v => { setter(v); EditorRegistries.SaveSettings(); }, min, max)
                .Format(format).Show());

    // =====================================================================
    //  Inspector row helpers
    // =====================================================================

    /// <summary>A label + float-slider inspector row.</summary>
    public static void SliderRow(Paper paper, string id, string label, float value, float min, float max,
        Action<float> setter, string format = "F2", bool bipolar = false)
        => Row(paper, id, label, () =>
        {
            SliderBuilder<float> s = Origami.Slider(paper, $"{id}_v", value, setter, min, max).Format(format);
            if (bipolar) s.Bipolar();
            s.Show();
        });

    /// <summary>A label + int-slider inspector row.</summary>
    public static void IntSliderRow(Paper paper, string id, string label, int value, int min, int max,
        Action<int> setter)
        => Row(paper, id, label, () =>
            Origami.IntSlider(paper, $"{id}_v", value, setter, min, max).Show());

    /// <summary> A foldout section with an enable toggle, shared by particle modules and image-effect sections. </summary>
    public static void ModuleSection(Paper paper, string id, string icon, string label,
        bool enabled, Action<bool> setEnabled, Action draw)
        => Origami.Foldout(paper, id, $"{icon}  {label}")
            .Toggle(enabled, setEnabled)
            .Body(draw);

    /// <summary>A two-axis text-alignment selector row (horizontal + vertical ButtonGroups).</summary>
    public static void TextAlignmentRow(Paper paper, string id, string label, TextAlign value, Action<TextAlign> setter)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        using (paper.Row(id).Height(EditorTheme.RowHeight).Gap(6).Enter())
        {
            // Label/button-group split by the theme's LabelWidthPercent, matching Row().
            if (font != null)
                paper.Box($"{id}_lbl")
                    .Width(Origami.Current.Metrics.LabelColumnWidth).Height(EditorTheme.RowHeight)
                    .PaddingLeft(4)
                    .Text(label, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSize)
                    .TextTruncate().TooltipIfTruncated(label);

            using (paper.Row($"{id}_c").Width(Origami.Current.Metrics.ControlColumnWidth).Height(EditorTheme.RowHeight).Gap(6).Enter())
            {
                Origami.ButtonGroup(paper, $"{id}_h", TextAlignHIndex(value),
                        idx => setter(TextAlignVFlag(TextAlignVIndex(value)) | TextAlignHFlag(idx)))
                    .Height(EditorTheme.RowHeight).FullWidth()
                    .Item("", EditorIcons.AlignLeft, "Left")
                    .Item("", EditorIcons.AlignCenter, "Center")
                    .Item("", EditorIcons.AlignRight, "Right")
                    .Show();

                Origami.ButtonGroup(paper, $"{id}_v", TextAlignVIndex(value),
                        idx => setter(TextAlignVFlag(idx) | TextAlignHFlag(TextAlignHIndex(value))))
                    .Height(EditorTheme.RowHeight).FullWidth()
                    .Item("Top", tooltip: "Top")
                    .Item("Mid", tooltip: "Middle")
                    .Item("Bot", tooltip: "Bottom")
                    .Show();
            }
        }
    }

    private static int TextAlignHIndex(TextAlign a)
        => (a & TextAlign.Right) != 0 ? 2 : (a & TextAlign.Middle) != 0 ? 1 : 0;

    private static int TextAlignVIndex(TextAlign a)
        => (a & TextAlign.Bottom) != 0 ? 2 : (a & TextAlign.Center) != 0 ? 1 : 0;

    private static TextAlign TextAlignHFlag(int i)
        => i == 2 ? TextAlign.Right : i == 1 ? TextAlign.Middle : TextAlign.Left;

    private static TextAlign TextAlignVFlag(int i)
        => i == 2 ? TextAlign.Bottom : i == 1 ? TextAlign.Center : TextAlign.Top;

    // =====================================================================
    //  Settings-window chrome
    // =====================================================================

    /// <summary>Left category rail. Each entry is (id, label, icon glyph). Returns the sidebar width
    /// so the caller can size its content area. <paramref name="footer"/> is called at the bottom of the
    /// item list, inside the same centered group, for adding a note card or other trailing widget.</summary>
    public static float Sidebar(Paper paper, string id, (string id, string label, string icon)[] cats,
        string active, Action<string> onSelect, float width = 148f, float rowHeight = 30f, Action? footer = null)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return width;

        using (paper.Column(id).Width(width).BackgroundColor(Color.FromArgb(36, 0, 0, 0)).Enter())
        using (paper.Column($"{id}_grp").Height(UnitValue.Auto).MarginBottom(UnitValue.StretchOne)
            .Padding(8, 10).Gap(2).BackgroundColor(Color.FromArgb(36, 0, 0, 0)).Enter())
        {
            foreach ((string? cid, string? label, string? icon) in cats)
            {
                bool on = cid == active;
                using (paper.Row($"{id}_{cid}").Height(rowHeight).Rounded(EditorTheme.Roundness).Padding(10, 0)
                    .BackgroundColor(on ? EditorTheme.Selected : Color.Transparent)
                    .Hovered.BackgroundColor(on ? EditorTheme.Selected : EditorTheme.Hover).End()
                    .OnClick(cid, (c, _) => onSelect(c))
                    .Enter())
                {
                    paper.Box($"{id}_{cid}_i").Width(16).Height(rowHeight).IsNotInteractable()
                        .Text(icon, font).TextColor(on ? EditorTheme.Ink500 : EditorTheme.Ink300)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
                    paper.Box($"{id}_{cid}_l").Height(rowHeight).MarginLeft(9).IsNotInteractable()
                        .Text(label, font).TextColor(on ? EditorTheme.Ink500 : EditorTheme.Ink300)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                }
            }
            footer?.Invoke();
        }
        return width;
    }

    /// <summary>Uppercase accent section header, left-aligned to the row labels. The <paramref name="compact"/>
    /// variant (theme editor) is shorter and sits flush-left since its host column already pads.</summary>
    public static void SectionHeader(Paper paper, string id, string text, bool first = false, bool compact = false)
    {
        if (RowFilter != null) return;
        Scribe.FontFile? font = EditorTheme.FontSemiBold ?? EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;
        float h = compact ? 18f : 22f;
        float leftPad = compact ? 0f : m.PaddingLarge;
        float topGap = compact ? (first ? 0f : EditorTheme.Spacing * 2f) : (first ? 2f : 14f);
        float botGap = compact ? EditorTheme.Spacing : 4f;
        paper.Box(id).Height(h).Margin(leftPad, 0, topGap, botGap).IsNotInteractable()
            .Text(text.ToUpperInvariant(), font).TextColor(EditorTheme.AccentText)
            .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
    }

    /// <summary>Full-width 1px separator. <paramref name="verticalMargin"/> adds equal top and bottom gap.</summary>
    public static void Divider(Paper paper, string id, float verticalMargin = 0f)
    {
        if (RowFilter != null) return;
        ElementBuilder b = paper.Box(id).Height(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
        if (verticalMargin > 0f) b.Margin(0, verticalMargin);
    }

    /// <summary>
    /// A grouped section panel that visually nests its content: a soft rounded inset card with a clean
    /// title strip (icon optional) + divider and a padded body. Use to group related rows/controls.
    /// </summary>
    public static void Group(Paper paper, string id, string? title, Action body, string? icon = null)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Column(id).Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge)
            .Rounded(m.ContainerRounding).Clip()
            .BackgroundColor(Color.FromArgb(38, 0, 0, 0)).BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Enter())
        {
            Scribe.FontFile? font = EditorTheme.FontSemiBold ?? EditorTheme.DefaultFont;
            if (!string.IsNullOrEmpty(title) && font != null)
            {
                using (paper.Row($"{id}_gh").Height(32).Padding(m.PaddingLarge, 0)
                    .Gap(m.SpacingMedium).IsNotInteractable().Enter())
                {
                    if (!string.IsNullOrEmpty(icon))
                        paper.Box($"{id}_gi").Width(16).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                            .Text(icon, EditorTheme.DefaultFont).TextColor(EditorTheme.AccentText)
                            .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
                    paper.Box($"{id}_gt").Margin(0, UnitValue.StretchOne).IsNotInteractable()
                        .Text(title, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall)
                        .Alignment(TextAlignment.MiddleLeft);
                }
                paper.Box($"{id}_gd").Height(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
            }

            using (paper.Column($"{id}_gb").Height(UnitValue.Auto)
                .Padding(m.SpacingSmall, m.SpacingMedium).Enter())
                body();
        }
    }

    /// <summary>A glass pill button (label + click). <paramref name="leftGap"/> adds explicit spacing
    /// from a previous chip.</summary>
    public static void Chip(Paper paper, string id, string label, Action onClick, float leftGap = 0f)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        paper.Box(id).Width(UnitValue.Auto).Height(28).Margin(leftGap, 0, UnitValue.StretchOne, UnitValue.StretchOne).Rounded(EditorTheme.Roundness).Padding(11, 0)
            .BackgroundColor(EditorTheme.Neutral400).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Hovered.BorderColor(EditorTheme.BorderStrong).End()
            .Text(label, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter)
            .OnClick(0, (_, _) => onClick());
    }

    /// <summary>A small pill that toggles, lit with the accent while on.</summary>
    public static void Chip(Paper paper, string id, string label, bool on, Action toggle, float height = 20f)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        OrigamiMetrics m = Origami.Current.Metrics;
        paper.Box(id).Width(UnitValue.Auto).Height(height).MarginRight(6).Padding(8, 0)
            .Rounded(m.SmallRounding)
            .BackgroundColor(on ? EditorTheme.WithAlpha(EditorTheme.Accent, 60) : EditorTheme.WithAlpha(EditorTheme.Ink300, 22))
            .Hovered.BackgroundColor(on ? EditorTheme.WithAlpha(EditorTheme.Accent, 90) : EditorTheme.WithAlpha(EditorTheme.Ink300, 40)).End()
            .Text(label, font).TextColor(on ? EditorTheme.AccentBright : EditorTheme.Ink400)
            .FontSize(EditorTheme.FontSizeSmall * 0.95f).Alignment(TextAlignment.MiddleCenter)
            .Cursor(PaperCursor.Pointer)
            .OnClick(0, (_, _) => toggle());
    }

    /// <summary>A small panel button, filled with the accent while <paramref name="active"/>.</summary>
    public static ElementBuilder PillButton(Paper paper, string id, string label, bool active, Action onClick)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        return paper.Box(id).Width(UnitValue.Auto).Height(26).Padding(12, 0).Rounded(m.SmallRounding)
            .BackgroundColor(active ? EditorTheme.Accent : EditorTheme.Neutral300)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Hovered.BackgroundColor(active ? EditorTheme.AccentBright : EditorTheme.Neutral400).End()
            .Text(label, EditorTheme.DefaultFont!).TextColor(active ? Color.White : EditorTheme.Ink400)
            .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter)
            .OnClick(0, (_, _) => onClick());
    }

    /// <summary>A quiet explanatory line, for the places an inspector has something to say.</summary>
    public static void Note(Paper paper, string id, string text)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Row(id).Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(32)
            .Margin(m.PaddingLarge, m.Spacing)
            .Padding(10, 8).Rounded(m.ContainerRounding).Gap(7)
            .BackgroundColor(EditorTheme.WithAlpha(EditorTheme.Blue400, 20))
            .BorderColor(EditorTheme.WithAlpha(EditorTheme.Blue400, 51)).BorderWidth(1).IsNotInteractable().Enter())
        {
            paper.Box($"{id}_i").Width(14).Height(UnitValue.StretchOne).IsNotInteractable()
                .Icon(paper, EditorIcons.CircleInfo_I, EditorTheme.Blue400, size: 12f);
            paper.Box($"{id}_t").Width(UnitValue.StretchOne).Height(UnitValue.Auto).MinHeight(16).IsNotInteractable()
                .Text(text, EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Wrap(Scribe.TextWrapMode.Wrap)
                .Alignment(TextAlignment.MiddleLeft);
        }
    }

    /// <summary>A colored call-to-action button. Pass <paramref name="grow"/> = true to stretch width.</summary>
    public static void CtaButton(Paper paper, string id, string label, Color bg, Action onClick, bool grow = false, float height = 28f)
    {
        Scribe.FontFile? font = EditorTheme.FontSemiBold ?? EditorTheme.DefaultFont;
        paper.Box(id).Width(grow ? UnitValue.StretchOne : UnitValue.Auto).Height(height).Margin(0, UnitValue.StretchOne).Rounded(EditorTheme.Roundness).Padding(16, 0)
            .BackgroundColor(bg)
            .Hovered.BackgroundColor(Color.FromArgb(230, bg.R, bg.G, bg.B)).End()
            .Text(label, font).TextColor(Color.White).FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter)
            .OnClick(0, (_, _) => onClick());
    }

    /// <summary>A small 24x24 icon button used in panel tab-bar headers.</summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">A unique element id for the button.</param>
    /// <param name="icon">The icon glyph the button shows.</param>
    /// <param name="label">What the button does, shown when it is hovered.</param>
    /// <param name="onClick">Runs when the button is pressed.</param>
    public static void HeaderIconButton(Paper paper, string id, string icon, string label, Action onClick)
    {
        Origami.IconButton(paper, id, icon, onClick)
            .Height(24)
            .Margin(0, UnitValue.StretchOne)
            .Ghost()
            .Tooltip(label)
            .Show();
    }

    /// <summary>A 26x26 icon button used in panel toolbars. Highlights with the accent while active.</summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">A unique element id for the button.</param>
    /// <param name="glyph">The icon glyph the button shows.</param>
    /// <param name="label">What the button does, shown when it is hovered.</param>
    /// <param name="onClick">Runs when the button is pressed.</param>
    /// <param name="active">Whether the option the button toggles is on.</param>
    /// <param name="enabled">Whether the button can be pressed.</param>
    public static void ToolbarIconBtn(Paper paper, string id, string glyph, string label, Action onClick, bool active = false, bool enabled = true)
    {
        ButtonBuilder b = Origami.IconButton(paper, id, glyph, onClick)
            .Height(26)
            .Margin(0, UnitValue.StretchOne)
            .Tooltip(label)
            .Disabled(!enabled);
        if (active) b.Primary().Soft(); else b.Ghost();
        b.Show();
    }

    /// <summary>One floating box of the scene view tool strip. Each group stands apart from the others, so wrap every set of related buttons in its own.</summary>
    public static IDisposable ToolStripGroup(Paper paper, string id)
        => paper.Column(id)
            .Width(32).Height(UnitValue.Auto)
            .Rounded(Origami.Current.Metrics.ContainerRounding)
            .BackgroundColor(EditorTheme.Glass)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Enter();

    /// <summary>A tool strip group that widens into a panel for the options of the tool in use, all one box. A null expansion leaves it closed.</summary>
    public static void ToolStripGroup(Paper paper, string id, Action buttons, Action? expansion)
    {
        if (expansion == null)
        {
            using (ToolStripGroup(paper, id)) buttons();
            return;
        }

        using (paper.Row($"{id}_row").Width(UnitValue.Auto).Height(UnitValue.Auto)
                   .Rounded(Origami.Current.Metrics.ContainerRounding)
                   .BackgroundColor(EditorTheme.Glass)
                   .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
                   .Enter())
        {
            using (paper.Column(id).Width(32).Height(UnitValue.Auto).Enter()) buttons();
            paper.Box($"{id}_split").Width(1).Height(UnitValue.StretchOne).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();
            using (paper.Column($"{id}_expansion").Width(UnitValue.Auto).Height(UnitValue.Auto).Enter()) expansion();
        }
    }

    /// <summary>
    /// A button in the scene view's floating tool strip, filled with the accent while active. Its focus ring shows
    /// only for keyboard navigation, inside the button, since the buttons fill the strip edge to edge.
    /// </summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">A unique element id for the button.</param>
    /// <param name="icon">The icon the button shows.</param>
    /// <param name="tooltip">What the button does, shown when it is hovered.</param>
    /// <param name="active">Whether the button's tool is the one in use.</param>
    /// <param name="onClick">Runs when the button is pressed.</param>
    public static void ToolStripButton(Paper paper, string id, IOrigamiIcon icon, string tooltip, bool active, Action onClick)
    {
        ButtonBuilder b = Origami.IconButton(paper, id, icon, onClick)
            .Width(UnitValue.StretchOne)
            .Height(30)
            .Tooltip(tooltip);
        if (active) b.Primary(); else b.Ghost();
        b.Show();
    }

    /// <summary>A centered "nothing here" placeholder for empty lists and panels.</summary>
    public static void EmptyState(Paper paper, string id, string message, Scribe.FontFile font)
    {
        paper.Box(id).Height(60)
            .Text(message, font).TextColor(EditorTheme.Ink300)
            .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter)
            .IsNotInteractable();
    }

    /// <summary>A read-only info chip for displaying asset statistics inline.</summary>
    /// <param name="paper">The Paper instance to draw into.</param>
    /// <param name="id">A unique element id for the chip.</param>
    /// <param name="text">The text shown in the chip.</param>
    /// <param name="font">The font to draw the text with.</param>
    /// <param name="tooltip">What the chip means, shown when it is hovered; <c>null</c> for none.</param>
    public static void StatChip(Paper paper, string id, string text, Scribe.FontFile font, string? tooltip = null)
    {
        ElementBuilder chip = paper.Box(id).Width(UnitValue.Auto).Height(22).Margin(0, UnitValue.StretchOne).Rounded(EditorTheme.Roundness).Padding(9, 0)
            .BackgroundColor(EditorTheme.Glass).BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .Text(text, font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter);

        // A tooltip needs the hover, so only a chip without one is left out of interaction.
        if (tooltip != null) chip.Tooltip(tooltip);
        else chip.IsNotInteractable();
    }

    /// <summary>A purple-tinted banner shown when a drag payload can be dropped in the current area.</summary>
    public static void DropBanner(Paper paper, string id, string text)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        paper.Box(id).Height(24)
            .BackgroundColor(Color.FromArgb(40, EditorTheme.Purple400))
            .Rounded(Origami.Current.Metrics.SmallRounding)
            .Text(text, font)
            .TextColor(EditorTheme.Purple400)
            .FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter);
    }

    // =====================================================================
    //  Drag-drop utilities
    // =====================================================================

    /// <summary>Returns true when a currently active drag payload is compatible with the given field type.</summary>
    public static bool IsCompatibleDragTarget(Type fieldType)
    {
        if (!DragDrop.IsDragging) return false;
        if (DragDrop.Payload is AssetDragPayload adp && adp.AssetType != null && fieldType.IsAssignableFrom(adp.AssetType))
            return true;
        if (DragDrop.Payload is GameObjectDragPayload &&
            (typeof(GameObject).IsAssignableFrom(fieldType) || typeof(Component).IsAssignableFrom(fieldType)))
            return true;
        if (DragDrop.Payload is ComponentDragPayload cdp && fieldType.IsAssignableFrom(cdp.Component.GetType()))
            return true;
        return false;
    }

    // =====================================================================
    //  Colour editing (theme ramps)
    // =====================================================================

    /// <summary>A colour row: a colour box (opens the picker) + a quick-pick palette of swatches, editing
    /// a <see cref="ColorRamp"/>'s primary. Small palettes sit inline; larger ones drop to a second line.
    /// Each selected swatch draws a 2px accent ring just outside the fill so it reads even when the swatch
    /// colour equals the accent.</summary>
    public static void SwatchRow(Paper paper, EditorSettings s, string id, string label, ColorRamp ramp, string[] palette)
    {
        float sp = EditorTheme.Spacing, pad = EditorTheme.Padding;
        bool inline = palette.Length <= 6;

        void ColorBox() =>
            Origami.ColorField(paper, $"{id}_cf", HexToVColor(ramp.Primary), v =>
            { ramp.Primary = VColorToHex(v); ramp.OverrideAll = false; s.ApplyTheme(); s.Save(); }).Width(130f).Show();

        void Swatch(string hex)
        {
            Color col = ColorRamp.ParseHex(hex);
            bool on = string.Equals(ramp.Primary, hex, StringComparison.OrdinalIgnoreCase);
            float round = Origami.Current.Metrics.SmallRounding;
            float ringRound = round > 0f ? round + 2f : 0f;
            paper.Box($"{id}_p_{hex}").Width(28).Height(28).Margin(0, sp * 2, UnitValue.StretchOne, UnitValue.StretchOne)
                .OnClick(hex, (h, _) => { ramp.Primary = h; ramp.OverrideAll = false; s.ApplyTheme(); s.Save(); })
                .OnPostLayout((handle, rect) => paper.Draw(ref handle, (canvas, r) =>
                {
                    float cx = (float)(r.Min.X + r.Size.X / 2), cy = (float)(r.Min.Y + r.Size.Y / 2);
                    const float Sw = 20f;
                    canvas.RoundedRectFilled(cx - Sw / 2, cy - Sw / 2, Sw, Sw, round,
                        Prowl.Vector.Color32.FromArgb(255, col.R, col.G, col.B));
                    canvas.RoundedRect(cx - Sw / 2, cy - Sw / 2, Sw, Sw, round);
                    canvas.SetStrokeColor(Prowl.Vector.Color32.FromArgb(30, 255, 255, 255));
                    canvas.SetStrokeWidth(1f);
                    canvas.Stroke();
                    if (on)
                    {
                        Color acc = EditorTheme.Accent;
                        const float Ring = 27f;
                        canvas.RoundedRect(cx - Ring / 2, cy - Ring / 2, Ring, Ring, ringRound);
                        canvas.SetStrokeColor(Prowl.Vector.Color32.FromArgb(255, acc.R, acc.G, acc.B));
                        canvas.SetStrokeWidth(2f);
                        canvas.Stroke();
                    }
                }));
        }

        void Palette() { foreach (string hex in palette) Swatch(hex); }

        Row(paper, id, label, () =>
        {
            if (inline)
                using (paper.Row($"{id}_r").Height(UnitValue.Auto).MinHeight(30).Enter())
                {
                    using (paper.Box($"{id}_cb").Width(130).Height(28).Margin(0, pad * 2, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        ColorBox();
                    using (paper.Row($"{id}_pal").Height(28).Margin(0, UnitValue.StretchOne).Enter())
                        Palette();
                }
            else
                using (paper.Column($"{id}_r").Height(UnitValue.Auto).Enter())
                {
                    using (paper.Box($"{id}_cb").Width(130).Height(28).MarginBottom(sp * 2).Enter())
                        ColorBox();
                    using (paper.Row($"{id}_pal").Height(28).Enter())
                        Palette();
                }
        }, compact: true, minHeight: inline ? 36f : 68f);
    }

    /// <summary>Hex string ("#RRGGBB") to a <see cref="VColor"/> (alpha 1).</summary>
    public static VColor HexToVColor(string hex)
    {
        Color c = ColorRamp.ParseHex(hex);
        return new VColor(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
    }

    /// <summary>A <see cref="VColor"/> back to a "#RRGGBB" hex string (alpha dropped).</summary>
    public static string VColorToHex(VColor c)
    {
        int r = Math.Clamp((int)(c.R * 255), 0, 255);
        int g = Math.Clamp((int)(c.G * 255), 0, 255);
        int b = Math.Clamp((int)(c.B * 255), 0, 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    // =====================================================================
    //  Numeric dropdowns — a fixed set of numbers, plus the current one
    // =====================================================================

    /// <summary>
    /// Begins a dropdown that picks from a set of numbers. When <paramref name="value"/> isn't one of
    /// <paramref name="choices"/> (a custom value from a settings file, say) it is added to the list in numeric
    /// order, so it shows as is rather than as an empty box.
    /// </summary>
    /// <typeparam name="T">The numeric type.</typeparam>
    /// <param name="paper">The paper to draw into.</param>
    /// <param name="id">The element id.</param>
    /// <param name="value">The current value.</param>
    /// <param name="setter">Called with the newly picked value.</param>
    /// <param name="choices">The standard values, in ascending order. Shown as is when it holds <paramref name="value"/>, so nothing is allocated for it.</param>
    /// <param name="label">Gives the text shown for a value.</param>
    /// <returns>The dropdown builder; call <c>Show()</c> to render it.</returns>
    public static DropdownBuilder<T> NumericDropdown<T>(Paper paper, string id, T value, Action<T> setter, T[] choices,
        Func<T, string> label) where T : struct, System.Numerics.INumber<T>
        => Origami.Dropdown(paper, id, value, setter, WithValue(choices, value)).Display(label);

    /// <summary>Returns <paramref name="choices"/>, or a copy with <paramref name="value"/> slotted in numerically if it's missing.</summary>
    private static T[] WithValue<T>(T[] choices, T value) where T : struct, System.Numerics.INumber<T>
    {
        if (Array.IndexOf(choices, value) >= 0) return choices;

        int at = 0;
        while (at < choices.Length && choices[at] < value) at++;
        var merged = new T[choices.Length + 1];
        Array.Copy(choices, merged, at);
        merged[at] = value;
        Array.Copy(choices, at, merged, at + 1, choices.Length - at);
        return merged;
    }

    // =====================================================================
    //  Enum dropdowns — declaration-ordered items labelled by [InspectorName]
    // =====================================================================

    /// <summary>
    /// Begins an enum dropdown whose items are in declaration order and whose labels come from each member's
    /// <see cref="InspectorNameAttribute"/>, else its nicified member name.
    /// </summary>
    /// <typeparam name="T">The enum type.</typeparam>
    /// <param name="paper">The paper to draw into.</param>
    /// <param name="id">The element id.</param>
    /// <param name="value">The current value.</param>
    /// <param name="setter">Called with the newly picked value.</param>
    /// <returns>The dropdown builder; call <c>Show()</c> to render it.</returns>
    public static DropdownBuilder<T> EnumDropdown<T>(Paper paper, string id, T value, Action<T> setter) where T : struct, Enum
        => Origami.Dropdown(paper, id, value, setter, EnumDropdownLabelBuilder<T>.Values).Display(EnumDropdownLabelBuilder<T>.Label);

    /// <summary>A label plus an enum dropdown row, using the item order and labels of <see cref="EnumDropdown{T}"/>.</summary>
    /// <typeparam name="T">The enum type.</typeparam>
    /// <param name="paper">The paper to draw into.</param>
    /// <param name="id">The element id; the dropdown uses <c>{id}_v</c>.</param>
    /// <param name="label">The row label.</param>
    /// <param name="value">The current value.</param>
    /// <param name="setter">Called with the newly picked value.</param>
    /// <param name="compact">Whether to draw a compact row: no padding or bottom gap, and a smaller, dimmer label.</param>
    /// <param name="tooltip">Optional tooltip text shown when hovering the row's label.</param>
    public static void EnumRow<T>(Paper paper, string id, string label, T value, Action<T> setter, bool compact = false, string? tooltip = null) where T : struct, Enum
        => Row(paper, id, label, () => EnumDropdown(paper, $"{id}_v", value, setter).Show(), compact: compact, tooltip: tooltip);

    /// <summary>The labels an enum dropdown shows, in item order: declaration order, with aliases of an earlier value left out.</summary>
    internal static IReadOnlyList<string> GetEnumDropdownLabels<T>() where T : struct, Enum
    {
        IReadOnlyList<T> values = EnumDropdownLabelBuilder<T>.Values;
        var labels = new string[values.Count];
        for (int i = 0; i < labels.Length; i++)
            labels[i] = EnumDropdownLabelBuilder<T>.Label(values[i]);
        return labels;
    }

    // Items and labels for one enum type, built once. Items are in declaration order rather than numeric order,
    // so reordering the dropdown never touches serialized values.
    private static class EnumDropdownLabelBuilder<T> where T : struct, Enum
    {
        // The fallback is the name shown when there is no localization key or it has no translation, worked out once
        // because it never changes; the key itself is looked up on each draw so locale changes show up.
        private sealed record Entry(T Value, string? Key, string Fallback);

        private static readonly Entry[] s_entries = BuildEntries();
        private static readonly Dictionary<T, Entry> s_byValue = BuildLookup(s_entries);

        public static IReadOnlyList<T> Values { get; } = BuildValues(s_entries);

        /// <summary>The label to show for a value, or its ToString if it isn't a declared member.</summary>
        public static string Label(T value)
        {
            if (!s_byValue.TryGetValue(value, out Entry? entry)) return value.ToString();
            if (entry.Key != null && Loc.TryGet(entry.Key, out string? translation)) return translation;
            return entry.Fallback;
        }

        /// <summary>Reads every declared member in source order; the metadata token follows declaration order, unlike Enum.GetValues.</summary>
        private static Entry[] BuildEntries()
        {
            FieldInfo[] fields = typeof(T).GetFields(BindingFlags.Public | BindingFlags.Static);
            Array.Sort(fields, (a, b) => a.MetadataToken.CompareTo(b.MetadataToken));

            var entries = new Entry[fields.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                InspectorNameAttribute? attr = fields[i].GetCustomAttribute<InspectorNameAttribute>();
                entries[i] = new Entry((T)fields[i].GetValue(null)!, attr?.LocalizationKey,
                    attr?.DisplayName ?? PropertyGridUtils.NicifyName(fields[i].Name));
            }
            return entries;
        }

        /// <summary>Maps each value to its first declared member, so aliases share the label of the member they repeat.</summary>
        private static Dictionary<T, Entry> BuildLookup(Entry[] entries)
        {
            var lookup = new Dictionary<T, Entry>();
            foreach (Entry entry in entries)
                lookup.TryAdd(entry.Value, entry);
            return lookup;
        }

        /// <summary>Lists each distinct value once, in declaration order.</summary>
        private static List<T> BuildValues(Entry[] entries)
        {
            var seen = new HashSet<T>();
            var values = new List<T>(entries.Length);
            foreach (Entry entry in entries)
                if (seen.Add(entry.Value)) values.Add(entry.Value);
            return values;
        }
    }

    // =====================================================================
    //  Prompts and fonts
    // =====================================================================

    /// <summary>Asks for a name in a dialog, and passes it on trimmed unless it is blank or cancelled.</summary>
    public static void PromptName(string title, string initial, Action<string> onSave)
    {
        string name = initial;
        DialogModal dialog = Origami.Dialog(title, paper =>
            Origami.TextField(paper, "pref_name_prompt", name, v => name = v).AutoFocus().Show(), 340);
        dialog.Button(Loc.Get("dialog.save"), () =>
            {
                if (string.IsNullOrWhiteSpace(name)) return;
                Modal.Remove(dialog);
                onSave(name.Trim());
            }, OrigamiVariant.Primary)
            .Button(Loc.Get("common.cancel"), () => Modal.Remove(dialog));
    }

    private static string[]? s_installedFamilies;
    private static readonly string[] s_fontFilters = ["*.ttf;*.otf"];

    // Every installed family once, read on first use.
    private static string[] InstalledFamilies() => s_installedFamilies ??=
    [
        .. (EditorApplication.Instance?.SystemFonts.Select(f => f.FamilyName) ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase),
    ];

    // A searchable family dropdown led by the given choices (and the chosen file, if one is set), plus a button to pick a font file.
    public static void FontRow(Paper paper, string id, string label, (string Value, string Label)[] leading, string current, Action<string> apply, bool compact = true)
    {
        (string Value, string Label)[] options =
        [
            .. leading,
            .. EditorApplication.IsFontFile(current) ? [(current, System.IO.Path.GetFileName(current))] : Array.Empty<(string, string)>(),
            .. InstalledFamilies().Where(f => !leading.Any(l => l.Value.Equals(f, StringComparison.OrdinalIgnoreCase))).Select(f => (f, f)),
        ];
        int index = Math.Max(0, Array.FindIndex(options, o => o.Value.Equals(current, StringComparison.OrdinalIgnoreCase)));
        string[] shown = [.. options.Select(o => o.Label)];

        Row(paper, id, label, () =>
        {
            using (paper.Row($"{id}_row").Height(UnitValue.Auto).Gap(4).Enter())
            {
                Origami.Dropdown(paper, $"{id}_v", index, i => apply(options[i].Value), shown).Searchable().Show();
                Origami.IconButton(paper, $"{id}_file", EditorIcons.FolderOpen_I, () =>
                    EditorApplication.OpenFileDialog(FileDialogMode.Open, path => { if (path != null) apply(path); },
                        filters: s_fontFilters, filterLabels: [Loc.Get("pref.font_filter")]))
                    .Small().Width(Origami.Current.Metrics.RowHeight).Height(Origami.Current.Metrics.RowHeight)
                    .Tooltip(Loc.Get("pref.font_file")).Show();
            }
        }, compact: compact);
    }
}
