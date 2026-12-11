// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;

using Prowl.Editor.Core;
using Prowl.Editor.Packages;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Scribe;

using TextAlignment = Prowl.PaperUI.TextAlignment;

namespace Prowl.Editor.GUI.Popups;

/// <summary>Covers the editor while a project opening restores its packages and builds its scripts.</summary>
public sealed class PackageRestoreModal(PackageOperation restore) : IModal
{
    private const float Width = 420f;

    // A restore from the packages the editor carries is over sooner than its window could be read.
    private const int ShowAfterMs = 250;

    private readonly Stopwatch _open = Stopwatch.StartNew();

    public bool CloseOnBackdrop => false;
    public bool CloseOnEscape => false;

    public void Draw(Paper paper, int layer, int stackIndex)
    {
        if (!EditorApplication.IsOpeningProject)
        {
            Modal.Remove(this);
            return;
        }

        FontFile? font = EditorTheme.DefaultFont;
        if (font == null || _open.ElapsedMilliseconds < ShowAfterMs) return;

        OrigamiTheme theme = Origami.Current;
        using (paper.Column("prm_root")
            .PositionType(PositionType.SelfDirected)
            .Position(((float)paper.ScreenRect.Size.X - Width) / 2, (float)paper.ScreenRect.Size.Y * 0.36f)
            .Width(Width).Height(UnitValue.Auto)
            .Padding(13).Gap(10)
            .BackgroundColor(theme.Popover)
            .BorderColor(theme.BorderStrong).BorderWidth(1)
            .Rounded(theme.Metrics.ContainerRounding).Clip()
            .DropShadow(0, 24, 64, 0, EditorTheme.Shadow)
            .Layer(layer)
            .StopEventPropagation().Enter())
        {
            paper.Box("prm_title").Width(UnitValue.Stretch()).Height(18).IsNotInteractable()
                .Text(Loc.Get("pkg.open_title"), EditorTheme.FontSemiBold ?? font).TextColor(EditorTheme.Ink500)
                .FontSize(theme.Metrics.FontSize).Alignment(TextAlignment.MiddleLeft);

            paper.Box("prm_state").Width(UnitValue.Stretch()).Height(16).IsNotInteractable()
                .Text(restore.IsDone ? Loc.Get("pkg.open_compiling") : restore.Status, font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft).TextTruncate();

            bool unknown = restore.IsDone || restore.Progress <= 0;
            Origami.ProgressBar(paper, "prm_bar", unknown ? 0 : restore.Progress).Thickness(8).Indeterminate(unknown).Show();

            using (paper.Row("prm_actions").Width(UnitValue.Stretch()).Height(UnitValue.Auto).JustifyContent(LayoutJustification.End).Enter())
                Origami.Button(paper, "prm_skip", Loc.Get("pkg.open_skip"), restore.Cancel)
                    .Small().Disabled(!restore.CanCancel).Tooltip(Loc.Get("pkg.open_skip_tooltip")).Show();
        }
    }
}
