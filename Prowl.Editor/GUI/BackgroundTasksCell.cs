// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;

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
    private const float CellPadding = 6f, CellMargin = 8f;

    // Fits an hour or more, so nothing beside the time moves as it goes up.
    private const float ElapsedWidth = 52f;

    // Reused every frame.
    private static readonly List<IBackgroundTask> s_shown = [];
    private static bool s_listOpen;
    private static float s_left; // where the cell was last drawn

    // The cell's elapsed time, kept so that it is only formatted when the second changes.
    private static int s_elapsedSeconds = -1;
    private static string s_elapsedText = "";

    // Another task can move under the pointer while its button is held, so Cancel only works on the one pressed.
    private static IBackgroundTask? s_pressedCancel;

    /// <summary>Draws the cell, or an empty space of the same width when there are no tasks.</summary>
    /// <param name="paper">The UI to draw into.</param>
    /// <param name="font">The font for the text and glyphs.</param>
    /// <param name="width">The cell's width.</param>
    /// <param name="height">The status bar's height.</param>
    public static void Draw(Paper paper, FontFile font, float width, float height)
    {
        BackgroundTasks.CopyTo(s_shown);
        if (s_shown.Count == 0)
        {
            s_listOpen = false;
            paper.Box("sb_task_none").Width(width).Height(height).Margin(0, CellMargin, 0, 0).IsNotInteractable();
            return;
        }

        IBackgroundTask first = s_shown[0];
        string line = string.IsNullOrEmpty(first.Status) ? first.Title : first.Status;
        float fontSize = EditorTheme.FontSizeSmall;

        using (paper.Row("sb_task").Width(width).Height(height).Margin(0, CellMargin, UnitValue.StretchOne, UnitValue.StretchOne)
            .Padding(CellPadding, CellPadding, 0, 0).Gap(6).Rounded(4)
            .Hovered.BackgroundColor(EditorTheme.Hover).End()
            .Cursor(PaperCursor.Pointer).OnClick(_ => s_listOpen = !s_listOpen)
            .OnPostLayout(static (_, rect) => s_left = (float)rect.Min.X).Enter())
        {
            DrawIcon(paper, font, "sb_task_i", first, height);
            paper.Box("sb_task_t").Width(UnitValue.StretchOne).Height(height).Tooltip(line)
                .Text(line, font).TextColor(EditorTheme.Ink400).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            if (first.IsRunning) DrawElapsed(paper, "sb_task_e", CellElapsedText(first), height);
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
        => StatusBarList.Draw(paper, "sb_task_list", CellPadding, s_left, s_shown.Count, i => DrawListRow(paper, font, $"sb_task_{i}", s_shown[i]), () => s_listOpen = false);

    /// <summary>Draws one task of the list: its title, what it is doing, its elapsed time, its progress and its Cancel button.</summary>
    private static void DrawListRow(Paper paper, FontFile font, string id, IBackgroundTask task)
    {
        float fontSize = EditorTheme.FontSizeSmall;
        using (paper.Row(id).Height(StatusBarList.RowHeight).Padding(6, 6, 0, 0).Gap(6).Enter())
        {
            DrawIcon(paper, font, id + "_i", task, StatusBarList.RowHeight);
            string title = task.Title, status = task.Status;
            // A long title leaves some room for the status, if there is one.
            paper.Box(id + "_t").Width(UnitValue.Auto.Shrinkable()).MaxWidth(UnitValue.Percentage(status.Length > 0 ? 40f : 100f)).Height(StatusBarList.RowHeight).Tooltip(title)
                .Text(title, font).TextColor(EditorTheme.Ink500).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            paper.Box(id + "_s").Width(UnitValue.StretchOne).Height(StatusBarList.RowHeight).Clip().Tooltip(status)
                .Text(status, font).TextColor(EditorTheme.Ink300).FontSize(fontSize).Alignment(TextAlignment.MiddleLeft).TextTruncate();
            if (task.IsRunning) DrawElapsed(paper, id + "_e", FormatElapsed((int)BackgroundTasks.GetElapsed(task).TotalSeconds), StatusBarList.RowHeight);
            DrawProgress(paper, id + "_p", task, 80f);
            DrawCancel(paper, font, id + "_x", task, StatusBarList.RowHeight);
        }
    }

    /// <summary>Draws the glyph that says what kind of task it is.</summary>
    private static void DrawIcon(Paper paper, FontFile font, string id, IBackgroundTask task, float height)
        => paper.Box(id).Width(14).Height(height).IsNotInteractable()
            .Text(task.Icon, font).TextColor(EditorTheme.AccentText).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

    /// <summary>Draws how long a task has been running, in a fixed width.</summary>
    private static void DrawElapsed(Paper paper, string id, string text, float height)
        => paper.Box(id).Width(ElapsedWidth).Height(height).IsNotInteractable()
            .Text(text, EditorTheme.FontMono ?? EditorTheme.DefaultFont!).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleRight);

    /// <summary>The elapsed time of the task in the cell, as text.</summary>
    private static string CellElapsedText(IBackgroundTask task)
    {
        int seconds = (int)BackgroundTasks.GetElapsed(task).TotalSeconds;
        if (seconds != s_elapsedSeconds)
        {
            s_elapsedSeconds = seconds;
            s_elapsedText = FormatElapsed(seconds);
        }
        return s_elapsedText;
    }

    /// <summary>Formats a time as minutes and seconds, with hours in front once there are any.</summary>
    private static string FormatElapsed(int seconds)
        => TimeSpan.FromSeconds(seconds).ToString(seconds < 3600 ? @"m\:ss" : @"h\:mm\:ss", CultureInfo.InvariantCulture);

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
