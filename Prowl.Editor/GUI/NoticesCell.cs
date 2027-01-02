// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.Drawing;

using Prowl.Editor.Core;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Scribe;

using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI;

/// <summary>
/// The status bar's cell for <see cref="EditorNotices"/>. It shows the most serious one, and how many more there are.
/// Clicking it goes to the problem, or opens a list when there are several.
/// </summary>
internal static class NoticesCell
{
    private const float CellPadding = 6f;

    // Reused every frame.
    private static readonly List<(string Key, EditorNotice Notice)> s_shown = [];
    private static bool s_listOpen;
    private static float s_left; // where the cell was last drawn

    /// <summary>Draws the cell across the space available, or nothing when there are no notices.</summary>
    /// <param name="paper">The UI to draw into.</param>
    /// <param name="font">The font for the text and glyphs.</param>
    /// <param name="height">The status bar's height.</param>
    /// <returns>Whether there were any notices to draw.</returns>
    public static bool Draw(Paper paper, FontFile font, float height)
    {
        EditorNotices.CopyTo(s_shown);
        if (s_shown.Count < 2) s_listOpen = false;
        if (s_shown.Count == 0) return false;

        EditorNotice first = s_shown[0].Notice;
        Color color = ColorOf(first);
        using (paper.Row("sb_notice").Width(UnitValue.StretchOne).Height(height - 6f).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne)
            .Padding(CellPadding, CellPadding, 0, 0).Gap(6).Rounded(4)
            .BackgroundColor(EditorTheme.WithAlpha(color, 26))
            .Hovered.BackgroundColor(EditorTheme.WithAlpha(color, 52)).End()
            .Tooltip(first.Tooltip).Cursor(PaperCursor.Pointer).OnClick(_ => Click())
            .OnPostLayout(static (_, rect) => s_left = (float)rect.Min.X).Enter())
        {
            DrawNotice(paper, font, "sb_notice", first, height - 6f);
            if (s_shown.Count > 1)
                paper.Box("sb_notice_more").Width(UnitValue.Auto).Height(height - 6f).IsNotInteractable()
                    .Text($"+{s_shown.Count - 1}", font).TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

            if (s_listOpen) DrawList(paper, font);
        }
        return true;
    }

    /// <summary>Draws the list of every notice.</summary>
    // Apart from Draw, which would otherwise allocate for the lambda on every frame.
    private static void DrawList(Paper paper, FontFile font)
        => StatusBarList.Draw(paper, "sb_notice_list", CellPadding, s_left, s_shown.Count, i => DrawListRow(paper, font, i), () => s_listOpen = false);

    /// <summary>Goes to the only notice's problem, or opens or closes the list of several.</summary>
    private static void Click()
    {
        if (s_shown.Count == 1) s_shown[0].Notice.OnClick();
        else s_listOpen = !s_listOpen;
    }

    /// <summary>Draws one notice of the list, which goes to its problem when clicked.</summary>
    private static void DrawListRow(Paper paper, FontFile font, int index)
    {
        (string key, EditorNotice notice) = s_shown[index];
        // By key, so a press isn't taken for another notice if the list changes before the release.
        string id = $"sb_notice_{key}";
        using (paper.Row(id).Height(StatusBarList.RowHeight).Padding(6, 6, 0, 0).Gap(6).Rounded(4)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Tooltip(notice.Tooltip).Cursor(PaperCursor.Pointer)
            .OnClick(_ =>
            {
                s_listOpen = false;
                notice.OnClick();
            }).Enter())
            DrawNotice(paper, font, id, notice, StatusBarList.RowHeight);
    }

    /// <summary>Draws a notice's icon and text, cut short if there isn't room for it all.</summary>
    private static void DrawNotice(Paper paper, FontFile font, string id, EditorNotice notice, float height)
    {
        paper.Box(id + "_i").Width(14).Height(height).IsNotInteractable()
            .Text(notice.Severity == NoticeSeverity.Error ? EditorIcons.CircleXmark : EditorIcons.TriangleExclamation, font)
            .TextColor(ColorOf(notice)).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
        paper.Box(id + "_t").Width(UnitValue.StretchOne).Height(height).IsNotInteractable()
            .Text(notice.Text, font).TextColor(EditorTheme.Ink500).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();
    }

    /// <summary>The colour that says how serious a notice is.</summary>
    private static Color ColorOf(EditorNotice notice)
        => notice.Severity == NoticeSeverity.Error ? EditorTheme.Red400 : EditorTheme.Amber400;
}
