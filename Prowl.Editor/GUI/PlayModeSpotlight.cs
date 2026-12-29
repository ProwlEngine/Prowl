// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.Core;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;

using Color = System.Drawing.Color;

namespace Prowl.Editor.GUI;

/// <summary>
/// While the game runs, slightly dims the editor around the Game view and gives it an accent ring,
/// so play mode is obvious without washing the whole editor in colour. Nothing here takes input.
/// </summary>
public static class PlayModeSpotlight
{
    // Kept from the last frame the Game view showed, so the spotlight can fade out where it was.
    private static Vector.Rect s_rect;

    private static float s_alpha;
    private static bool s_wasFloating;
    private static FloatingWindow? s_floatingHost;

    private static float Appear => 1f - MathF.Pow(1f - s_alpha, 3f);

    /// <summary> Clears all spotlight state. </summary>
    internal static void Reset()
    {
        s_rect = default;
        s_alpha = 0f;
        s_wasFloating = false;
        s_floatingHost = null;
    }

    /// <summary>
    /// Dims the docked area, and rings the Game view unless it is in a floating window, which
    /// <see cref="DrawAfterFloatingWindow"/> rings.
    /// </summary>
    internal static void DrawAfterDocked(Paper paper, float dt, DockSpace dockSpace, float headerHeight, float statusBarHeight)
    {
        s_floatingHost = null;

        float tabH = Origami.Current.Metrics.TabBarHeight;
        Vector.Rect dockedRect = default;
        bool dockedVisible = ShowsGameView(dockSpace.Root)
            && dockSpace.TryGetPanelRect(typeof(GameViewPanel), out dockedRect)
            && dockedRect.Size.Y > tabH;
        FloatingWindow? floatingHost = dockedVisible ? null : FindFloatingGameView(dockSpace, tabH);
        bool floatingVisible = floatingHost != null;
        bool visible = dockedVisible || floatingVisible;

        if (dockedVisible)
        {
            s_rect = dockedRect;
            s_wasFloating = false;
        }
        else if (floatingVisible)
        {
            s_wasFloating = true;
        }

        PlayModePreferences prefs = Preferences.Get<PlayModePreferences>();
        bool on = Runtime.Application.IsPlaying && visible && prefs.SpotlightGameView;
        float step = EditorTheme.AnimationScale > 0f ? dt * 6f / EditorTheme.AnimationScale : 1f;
        s_alpha = Math.Clamp(s_alpha + (on ? step : -step), 0f, 1f);
        if (s_alpha <= 0f) return;

        float w = (float)paper.ScreenRect.Size.X, h = (float)paper.ScreenRect.Size.Y;
        float bandTop = headerHeight;
        float bandBottom = Math.Max(bandTop, h - statusBarHeight);

        // Header and status bar stay undimmed so Stop / Pause and status readouts stay legible.
        Color back = Color.FromArgb((int)(Math.Clamp(prefs.SpotlightDim, 0f, 1f) * 255 * Appear), 4, 3, 9);
        Vector.Rect hole = s_wasFloating ? default : s_rect;
        float hx = (float)hole.Min.X, hy = (float)hole.Min.Y, hw = (float)hole.Size.X, hh = (float)hole.Size.Y;
        float holeTop = Math.Clamp(hy, bandTop, bandBottom);
        float holeBottom = Math.Clamp(hy + hh, bandTop, bandBottom);
        Dim(paper, "pms_t", 0, bandTop, w, holeTop - bandTop, back);
        Dim(paper, "pms_b", 0, holeBottom, w, bandBottom - holeBottom, back);
        Dim(paper, "pms_l", 0, holeTop, hx, holeBottom - holeTop, back);
        Dim(paper, "pms_r", hx + hw, holeTop, w - (hx + hw), holeBottom - holeTop, back);

        if (s_wasFloating && floatingHost != null)
        {
            s_floatingHost = floatingHost;
            return;
        }

        DrawRing(paper);
    }

    /// <summary> Rings <paramref name="window"/> when it hosts the active floating Game view. </summary>
    internal static void DrawAfterFloatingWindow(Paper paper, DockSpace dockSpace, FloatingWindow window)
    {
        if (window != s_floatingHost) return;
        s_floatingHost = null;

        if (s_alpha <= 0f || !dockSpace.TryGetPanelRect(window, typeof(GameViewPanel), out Vector.Rect rect))
            return;

        s_rect = rect;
        DrawRing(paper);
    }

    private static FloatingWindow? FindFloatingGameView(DockSpace dockSpace, float tabH)
    {
        for (int i = dockSpace.FloatingWindows.Count - 1; i >= 0; i--)
        {
            FloatingWindow fw = dockSpace.FloatingWindows[i];
            if (fw.Size.X > 0f && fw.Size.Y > tabH && ShowsGameView(fw.Node))
                return fw;
        }
        return null;
    }

    private static bool ShowsGameView(DockNode? node)
    {
        if (node == null) return false;
        if (node.IsLeaf)
            return node.Tabs != null && node.ActiveTabIndex >= 0 && node.ActiveTabIndex < node.Tabs.Count
                && node.Tabs[node.ActiveTabIndex] is GameViewPanel;
        return ShowsGameView(node.ChildA) || ShowsGameView(node.ChildB);
    }

    private static void DrawRing(Paper paper)
    {
        float x = (float)s_rect.Min.X, y = (float)s_rect.Min.Y, w = (float)s_rect.Size.X, h = (float)s_rect.Size.Y;
        if (w <= 0 || h <= 0) return;
        // Accent ring (amber while paused) on the window's own edge.
        Color ringC = Core.EditorApplication.IsPlayPaused ? EditorTheme.Amber400 : EditorTheme.Accent;
        paper.Box("pms_ring").PositionType(PositionType.SelfDirected).Position(x, y).Size(w, h)
            .Rounded(Origami.Current.Metrics.ContainerRounding).IsNotInteractable()
            .BorderColor(Color.FromArgb((int)(230 * Appear), ringC)).BorderWidth(2);
    }

    private static void Dim(Paper paper, string id, float x, float y, float w, float h, Color c)
    {
        if (w <= 0 || h <= 0) return;
        paper.Box(id).PositionType(PositionType.SelfDirected).Position(x, y).Size(w, h)
            .BackgroundColor(c).IsNotInteractable();
    }
}
