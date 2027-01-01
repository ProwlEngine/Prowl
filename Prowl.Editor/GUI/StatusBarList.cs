// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;

namespace Prowl.Editor.GUI;

/// <summary>The list that a status bar cell opens above itself. It scrolls when there are many rows.</summary>
internal static class StatusBarList
{
    public const float RowHeight = 28f;

    private const float Width = 460f, Padding = 5f;
    private const int MaxVisibleRows = 10;

    /// <summary>Draws the list, lined up with the left edge of the cell. Call from inside the cell.</summary>
    /// <param name="paper">The UI to draw into.</param>
    /// <param name="id">The list's element ID.</param>
    /// <param name="cellPadding">The cell's left padding.</param>
    /// <param name="rows">How many rows there are.</param>
    /// <param name="drawRow">Draws the row with an index, <see cref="RowHeight"/> high.</param>
    /// <param name="onDismiss">Called when the user clicks outside the list or presses Escape.</param>
    public static void Draw(Paper paper, string id, float cellPadding, int rows, Action<int> drawRow, Action onDismiss)
    {
        if (paper.IsKeyPressed(PaperKey.Escape))
        {
            onDismiss();
            return;
        }

        MenuTreePopup.Backdrop(paper, id, onDismiss);

        float listHeight = Math.Min(rows, MaxVisibleRows) * RowHeight, height = listHeight + Padding * 2;
        using (paper.Column(id)
            .PositionType(PositionType.SelfDirected)
            .Position(-cellPadding, -(height + 4f))
            .Size(Width, height)
            .BackgroundColor(EditorTheme.Popover)
            .BorderColor(EditorTheme.BorderStrong).BorderWidth(1)
            .DropShadow(0, 14, 40, -6, EditorTheme.Shadow)
            .Rounded(Origami.Current.Metrics.ContainerRounding)
            .Padding(Padding)
            .HookToParent()
            .Layer(Layer.Topmost)
            .ClampToScreen()
            .StopEventPropagation()
            .Enter())
        {
            Origami.ScrollView(paper, id + "_scroll", Width - Padding * 2, listHeight).Padding(0).Body(() =>
            {
                for (int i = 0; i < rows; i++) drawRow(i);
            });
        }
    }
}
