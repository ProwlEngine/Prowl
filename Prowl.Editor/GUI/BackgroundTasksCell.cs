// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Scribe;

using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI;

/// <summary>
/// The status bar's cell for <see cref="BackgroundTasks"/>. It shows one task and how many more there are, and
/// clicking it opens a list of them all.
/// </summary>
internal static class BackgroundTasksCell
{
    private const float CellPadding = 6f, MaxTextWidth = 320f;

    // Reused every frame.
    private static readonly List<IBackgroundTask> s_shown = [];
    private static bool s_listOpen;

    // Another task can move under the pointer while its button is held, so Cancel only works on the one pressed.
    private static IBackgroundTask? s_pressedCancel;

    /// <summary>Draws the cell, or nothing when there are no tasks.</summary>
    /// <param name="paper">The UI to draw into.</param>
    /// <param name="font">The font for the text and glyphs.</param>
    /// <param name="height">The status bar's height.</param>
    public static void Draw(Paper paper, FontFile font, float height)
    {
        BackgroundTasks.CopyTo(s_shown);
        if (s_shown.Count == 0)
        {
            s_listOpen = false;
            return;
        }

        IBackgroundTask first = s_shown[0];
        string line = string.IsNullOrEmpty(first.Status) ? first.Title : first.Status;
        float fontSize = EditorTheme.FontSizeSmall;

        using (paper.Row("sb_task").Width(UnitValue.Auto).Height(height).Margin(0, 8, UnitValue.StretchOne, UnitValue.StretchOne)
            .Padding(CellPadding, CellPadding, 0, 0).Gap(6).Rounded(4)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer).OnClick(_ => s_listOpen = !s_listOpen).Enter())
        {
            DrawIcon(paper, font, "sb_task_i", first, height);
            paper.Box("sb_task_t").Width(UnitValue.Auto).MaxWidth(MaxTextWidth).Height(height).Tooltip(line)
                .Text(line, font).TextColor(EditorTheme.Ink400).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            DrawProgress(paper, "sb_task_p", first, 60f);
            DrawCancel(paper, font, "sb_task_x", first, height);

            if (s_shown.Count > 1)
                paper.Box("sb_task_more").Width(UnitValue.Auto).Height(height).Padding(4, 4, 0, 0).Tooltip(Loc.Get("editor.tasks_show_all"))
                    .Text($"+{s_shown.Count - 1}", font).TextColor(EditorTheme.Ink400).FontSize(fontSize).Alignment(TextAlignment.MiddleCenter);

            if (s_listOpen) DrawList(paper, font);
        }
    }

    /// <summary>Draws the list of every task.</summary>
    // Apart from Draw, which would otherwise allocate for the lambda on every frame.
    private static void DrawList(Paper paper, FontFile font)
        => StatusBarList.Draw(paper, "sb_task_list", CellPadding, s_shown.Count, i => DrawListRow(paper, font, $"sb_task_{i}", s_shown[i]), () => s_listOpen = false);

    /// <summary>Draws one task of the list: its title, what it is doing, its progress and its Cancel button.</summary>
    private static void DrawListRow(Paper paper, FontFile font, string id, IBackgroundTask task)
    {
        float fontSize = EditorTheme.FontSizeSmall;
        using (paper.Row(id).Height(StatusBarList.RowHeight).Padding(6, 6, 0, 0).Gap(6).Enter())
        {
            DrawIcon(paper, font, id + "_i", task, StatusBarList.RowHeight);
            paper.Box(id + "_t").Width(UnitValue.Auto).Height(StatusBarList.RowHeight).IsNotInteractable()
                .Text(task.Title, font).TextColor(EditorTheme.Ink500).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft);
            string status = task.Status;
            paper.Box(id + "_s").Width(UnitValue.StretchOne).Height(StatusBarList.RowHeight).Tooltip(status)
                .Text(status, font).TextColor(EditorTheme.Ink300).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            DrawProgress(paper, id + "_p", task, 80f);
            DrawCancel(paper, font, id + "_x", task, StatusBarList.RowHeight);
        }
    }

    /// <summary>Draws the glyph that says what kind of task it is.</summary>
    private static void DrawIcon(Paper paper, FontFile font, string id, IBackgroundTask task, float height)
        => paper.Box(id).Width(14).Height(height).IsNotInteractable()
            .Text(task.Icon, font).TextColor(EditorTheme.AccentText).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

    /// <summary>Draws a running task's progress. The bar's width never changes, so the text beside it stays still.</summary>
    private static void DrawProgress(Paper paper, string id, IBackgroundTask task, float width)
    {
        if (!task.IsRunning) return;

        float progress = task.Progress;
        using (paper.Box(id).Width(width).Height(UnitValue.Auto).Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).IsNotInteractable().Enter())
            Origami.ProgressBar(paper, id + "b", Math.Clamp(progress, 0f, 1f)).Width(width).Thin().Indeterminate(progress < 0f).Show();
    }

    /// <summary>Draws a task's Cancel button, if the user can cancel it.</summary>
    private static void DrawCancel(Paper paper, FontFile font, string id, IBackgroundTask task, float height)
    {
        if (task.Cancellation is not { } cancellation) return;

        bool canCancel = cancellation.CanCancel;
        paper.Box(id).Width(UnitValue.Auto).Height(height).Padding(4, 4, 0, 0).Rounded(4)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Tooltip(cancellation.CancelTooltip).Cursor(PaperCursor.Pointer)
            .StopEventPropagation().OnPress(_ => s_pressedCancel = task)
            .OnClick(_ =>
            {
                if (ReferenceEquals(s_pressedCancel, task) && cancellation.CanCancel) cancellation.Cancel();
                s_pressedCancel = null;
            })
            .Text(Loc.Get("common.cancel"), font).TextColor(canCancel ? EditorTheme.Ink400 : EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall)
            .Alignment(TextAlignment.MiddleCenter);
    }
}
