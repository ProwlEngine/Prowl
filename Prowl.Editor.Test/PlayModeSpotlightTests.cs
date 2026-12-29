// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Runtime;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public class PlayModeSpotlightTests : IDisposable
{
    private const float ScreenW = 1280f;
    private const float ScreenH = 800f;
    private const float HeaderH = 46f;
    private const float StatusBarH = 26f;
    private const float DockPad = 6f;

    private readonly bool _prevPlaying;
    private readonly float _prevAnimScale;
    private readonly bool _prevSpotlight;
    private readonly float _prevDim;
    private readonly IDisposable _themeScope;

    public PlayModeSpotlightTests()
    {
        _prevPlaying = Application.IsPlaying;
        _prevAnimScale = EditorTheme.AnimationScale;
        PlayModePreferences prefs = Preferences.Get<PlayModePreferences>();
        _prevSpotlight = prefs.SpotlightGameView;
        _prevDim = prefs.SpotlightDim;
        _themeScope = Origami.PushTheme(OrigamiTheme.CreateDefaults());

        Application.IsPlaying = true;
        EditorTheme.AnimationScale = 0f;
        prefs.SpotlightGameView = true;
        prefs.SpotlightDim = 0.3f;
        PlayModeSpotlight.Reset();
    }

    public void Dispose()
    {
        PlayModeSpotlight.Reset();
        PlayModePreferences prefs = Preferences.Get<PlayModePreferences>();
        prefs.SpotlightGameView = _prevSpotlight;
        prefs.SpotlightDim = _prevDim;
        EditorTheme.AnimationScale = _prevAnimScale;
        Application.IsPlaying = _prevPlaying;
        _themeScope.Dispose();
    }

    [Fact]
    public void Docked_game_view_spotlight_renders_below_floating_windows_and_leaves_chrome_undimmed()
    {
        var game = new StubGameViewPanel();
        var other = new StubPanel("Hierarchy");
        var tool = new StubPanel("Sandbox");

        var dock = new DockSpace(DockNode.Split(SplitDirection.Horizontal, 0.3f, DockNode.Leaf(other), DockNode.Leaf(game)));
        dock.FloatingWindows.Add(new FloatingWindow(DockNode.Leaf(tool), new Float2(200, 200), new Float2(420, 280)));

        List<PaperElement> layout = DrawFrame(dock, 0.016f, ScreenH);

        int idxDimT = IndexOf(layout, "pms_t");
        int idxDimB = IndexOf(layout, "pms_b");
        int idxDimL = IndexOf(layout, "pms_l");
        int idxDimR = IndexOf(layout, "pms_r");
        int idxRing = IndexOf(layout, "pms_ring");
        int idxFloating = IndexOf(layout, "fw_0");
        int idxPopup = IndexOf(layout, "test_popup");

        Assert.True(idxDimB >= 0 && idxDimL >= 0 && idxDimR >= 0 && idxRing > idxDimR && idxFloating > idxRing,
            $"Expected spotlight before floating window: dimB={idxDimB}, dimL={idxDimL}, dimR={idxDimR}, ring={idxRing}, fw0={idxFloating}");
        Assert.True(idxPopup >= 0);

        Assert.Equal(Layer.Base, layout[idxRing].Handle.Data.Layer);
        Assert.Equal(Layer.Overlay, layout[idxPopup].Handle.Data.Layer);

        Assert.True(dock.TryGetPanelRect(typeof(GameViewPanel), out Rect gameRect));
        Assert.Equal(gameRect.Min.X, layout[idxRing].Bounds.Min.X, 1);
        Assert.Equal(gameRect.Min.Y, layout[idxRing].Bounds.Min.Y, 1);
        Assert.Equal(gameRect.Size.X, layout[idxRing].Bounds.Size.X, 1);
        Assert.Equal(gameRect.Size.Y, layout[idxRing].Bounds.Size.Y, 1);

        // Header and status bar remain outside every dim rectangle.
        foreach (int idx in new[] { idxDimT, idxDimB, idxDimL, idxDimR })
        {
            if (idx < 0) continue;
            Rect b = layout[idx].Bounds;
            Assert.True(b.Min.Y >= HeaderH - 0.5f, $"Dim box {layout[idx].Key} overlaps header: Min.Y={b.Min.Y}");
            Assert.True(b.Max.Y <= ScreenH - StatusBarH + 0.5f, $"Dim box {layout[idx].Key} overlaps status bar: Max.Y={b.Max.Y}");
        }
    }

    [Fact]
    public void Floating_game_view_ring_renders_after_its_window_and_below_front_floating_windows()
    {
        var docked = new StubPanel("Scene");
        var game = new StubGameViewPanel();
        var tool = new StubPanel("Sandbox");

        var dock = new DockSpace(DockNode.Leaf(docked));
        var gameWindow = new FloatingWindow(DockNode.Leaf(game), new Float2(150, 120), new Float2(500, 340));
        var frontWindow = new FloatingWindow(DockNode.Leaf(tool), new Float2(240, 180), new Float2(320, 220));
        dock.FloatingWindows.Add(gameWindow);
        dock.FloatingWindows.Add(frontWindow);

        List<PaperElement> layout = DrawFrame(dock, 0.016f, ScreenH);

        int idxDim = IndexOf(layout, "pms_b");
        int idxGameFw = IndexOf(layout, "fw_0");
        int idxRing = IndexOf(layout, "pms_ring");
        int idxFrontFw = IndexOf(layout, "fw_1");

        Assert.True(idxDim >= 0 && idxGameFw > idxDim && idxRing > idxGameFw && idxFrontFw > idxRing,
            $"Unexpected order: dim={idxDim}, gameFw={idxGameFw}, ring={idxRing}, frontFw={idxFrontFw}");

        // Full docked area dimmed (between header and status bar), ring matches floating Game view rect.
        Rect dimBounds = layout[idxDim].Bounds;
        Assert.Equal(HeaderH, dimBounds.Min.Y, 1);
        Assert.Equal(ScreenH - StatusBarH, dimBounds.Max.Y, 1);

        Rect ringBounds = layout[idxRing].Bounds;
        Assert.Equal(150f, ringBounds.Min.X, 1);
        Assert.Equal(120f, ringBounds.Min.Y, 1);
        Assert.Equal(500f, ringBounds.Size.X, 1);
        Assert.Equal(340f, ringBounds.Size.Y, 1);

        // Bringing Game view in front moves its ring after the new front window (fw_1).
        dock.FloatingWindows.Remove(gameWindow);
        dock.FloatingWindows.Add(gameWindow);

        layout = DrawFrame(dock, 0.016f, ScreenH);
        idxFrontFw = IndexOf(layout, "fw_0");
        idxGameFw = IndexOf(layout, "fw_1");
        idxRing = IndexOf(layout, "pms_ring");
        Assert.True(idxFrontFw >= 0 && idxGameFw > idxFrontFw && idxRing > idxGameFw,
            $"Expected ring after brought-to-front Game view: tool={idxFrontFw}, game={idxGameFw}, ring={idxRing}");
    }

    [Fact]
    public void Inactive_docked_game_view_does_not_block_active_floating_game_view()
    {
        var scene = new StubPanel("Scene");
        var dockedGame = new StubGameViewPanel();
        var floatingGame = new StubGameViewPanel();

        DockNode dockedLeaf = DockNode.Leaf(scene, dockedGame);
        dockedLeaf.ActiveTabIndex = 0; // Scene active; docked Game view hidden behind tab.
        var dock = new DockSpace(dockedLeaf);
        dock.FloatingWindows.Add(new FloatingWindow(DockNode.Leaf(floatingGame), new Float2(220, 140), new Float2(440, 300)));

        List<PaperElement> layout = DrawFrame(dock, 0.016f, ScreenH);

        int idxGameFw = IndexOf(layout, "fw_0");
        int idxRing = IndexOf(layout, "pms_ring");
        Assert.True(idxGameFw >= 0 && idxRing > idxGameFw);
        Assert.Equal(220f, layout[idxRing].Bounds.Min.X, 1);
        Assert.Equal(140f, layout[idxRing].Bounds.Min.Y, 1);
    }

    [Fact]
    public void Split_floating_window_with_inactive_and_active_game_views_rings_the_active_leaf()
    {
        DockNode inactiveLeaf = DockNode.Leaf(new StubPanel("Console"), new StubGameViewPanel());
        inactiveLeaf.ActiveTabIndex = 0;
        DockNode activeLeaf = DockNode.Leaf(new StubGameViewPanel());
        var splitWindow = new FloatingWindow(
            DockNode.Split(SplitDirection.Horizontal, 0.5f, inactiveLeaf, activeLeaf),
            new Float2(100, 100), new Float2(600, 300));

        var dock = new DockSpace(DockNode.Leaf(new StubPanel("Scene")));
        dock.FloatingWindows.Add(splitWindow);

        List<PaperElement> layout = DrawFrame(dock, 0.016f, ScreenH);
        int idxRing = IndexOf(layout, "pms_ring");
        Assert.True(idxRing >= 0);
        Assert.True(layout[idxRing].Bounds.Min.X >= 390f,
            $"Expected ring on right (active) split leaf, got Min.X={layout[idxRing].Bounds.Min.X}");
    }

    [Fact]
    public void Collapsed_floating_game_view_does_not_steal_spotlight_from_visible_floating_game_view()
    {
        var dock = new DockSpace(DockNode.Leaf(new StubPanel("Scene")));
        var visibleGame = new FloatingWindow(DockNode.Leaf(new StubGameViewPanel()), new Float2(140, 120), new Float2(480, 320));
        var collapsedGame = new FloatingWindow(DockNode.Leaf(new StubGameViewPanel()), new Float2(300, 160), new Float2(200, 20));
        dock.FloatingWindows.Add(visibleGame);
        dock.FloatingWindows.Add(collapsedGame);

        List<PaperElement> layout = DrawFrame(dock, 0.016f, ScreenH);
        int idxVisible = IndexOf(layout, "fw_0");
        int idxRing = IndexOf(layout, "pms_ring");
        int idxCollapsed = IndexOf(layout, "fw_1");

        Assert.True(idxVisible >= 0 && idxRing > idxVisible && idxCollapsed > idxRing,
            $"Expected visible floating Game view to be ringed: visible={idxVisible}, ring={idxRing}, collapsed={idxCollapsed}");
        Assert.Equal(140f, layout[idxRing].Bounds.Min.X, 1);
    }

    [Fact]
    public void Switching_away_from_floating_game_view_fades_out_without_ringing_sibling_tab()
    {
        var game = new StubGameViewPanel();
        var sibling = new StubPanel("Console");
        DockNode floatingLeaf = DockNode.Leaf(game, sibling);
        var dock = new DockSpace(DockNode.Leaf(new StubPanel("Scene")));
        dock.FloatingWindows.Add(new FloatingWindow(floatingLeaf, new Float2(180, 120), new Float2(400, 260)));

        EditorTheme.AnimationScale = 1f;
        // Bring spotlight alpha up to 1.
        DrawFrame(dock, 0.5f, ScreenH);

        // Switch floating window to sibling tab: spotlight begins fading out, behind the floating window.
        floatingLeaf.ActiveTabIndex = 1;
        List<PaperElement> layout = DrawFrame(dock, 0.05f, ScreenH);

        int idxDim = IndexOf(layout, "pms_b");
        int idxRing = IndexOf(layout, "pms_ring");
        int idxFw = IndexOf(layout, "fw_0");
        Assert.True(idxDim >= 0 && idxRing > idxDim && idxFw > idxRing,
            $"Fading ring must stay behind sibling tab window: dim={idxDim}, ring={idxRing}, fw0={idxFw}");

        // Finish fade-out: spotlight disappears completely.
        layout = DrawFrame(dock, 1f, ScreenH);
        Assert.Equal(-1, IndexOf(layout, "pms_b"));
        Assert.Equal(-1, IndexOf(layout, "pms_ring"));
    }

    [Fact]
    public void Stopping_play_mode_fades_out_floating_game_view_ring_on_its_window()
    {
        var game = new StubGameViewPanel();
        var tool = new StubPanel("Sandbox");
        var dock = new DockSpace(DockNode.Leaf(new StubPanel("Scene")));
        dock.FloatingWindows.Add(new FloatingWindow(DockNode.Leaf(game), new Float2(160, 120), new Float2(420, 280)));
        dock.FloatingWindows.Add(new FloatingWindow(DockNode.Leaf(tool), new Float2(240, 180), new Float2(300, 200)));

        EditorTheme.AnimationScale = 1f;
        DrawFrame(dock, 0.5f, ScreenH);

        Application.IsPlaying = false;
        List<PaperElement> layout = DrawFrame(dock, 0.05f, ScreenH);

        int idxGameFw = IndexOf(layout, "fw_0");
        int idxRing = IndexOf(layout, "pms_ring");
        int idxToolFw = IndexOf(layout, "fw_1");
        Assert.True(idxGameFw >= 0 && idxRing > idxGameFw && idxToolFw > idxRing);

        layout = DrawFrame(dock, 1f, ScreenH);
        Assert.Equal(-1, IndexOf(layout, "pms_ring"));
    }

    [Fact]
    public void Stale_docked_rect_after_window_shrink_still_clamps_dim_between_header_and_status_bar()
    {
        var top = new StubPanel("Scene");
        DockNode bottomLeaf = DockNode.Leaf(new StubGameViewPanel(), new StubPanel("Console"));
        var dock = new DockSpace(DockNode.Split(SplitDirection.Vertical, 0.6f, DockNode.Leaf(top), bottomLeaf));

        EditorTheme.AnimationScale = 1f;
        DrawFrame(dock, 0.5f, 1080f);

        // Hide the Game view so s_rect stays at the tall-window coordinates (hy > ShrunkH) during fade-out.
        bottomLeaf.ActiveTabIndex = 1;
        Application.IsPlaying = false;
        const float ShrunkH = 400f;
        List<PaperElement> layout = DrawFrame(dock, 0.05f, ShrunkH);

        int dimCount = 0;
        foreach (string key in new[] { "pms_t", "pms_b", "pms_l", "pms_r" })
        {
            int idx = IndexOf(layout, key);
            if (idx < 0) continue;
            dimCount++;
            Rect b = layout[idx].Bounds;
            Assert.True(b.Min.Y >= HeaderH - 0.5f, $"{key} spilled into header: Min.Y={b.Min.Y}");
            Assert.True(b.Max.Y <= ShrunkH - StatusBarH + 0.5f, $"{key} spilled into status bar: Max.Y={b.Max.Y}");
        }
        Assert.True(dimCount > 0, "Expected at least one dim rectangle while fading out from stale rect.");
    }

    private static int IndexOf(List<PaperElement> layout, string key) => layout.FindIndex(e => e.Key == key);

    private static List<PaperElement> DrawFrame(DockSpace dock, float dt, float screenH)
    {
        var paper = new Paper(new NullRenderer(), (int)ScreenW, (int)screenH, new FontAtlasSettings());
        paper.SetPointerAbsent();
        var maximizer = new PanelMaximizer(dock);

        paper.BeginFrame(dt);
        maximizer.Draw(paper, DockPad, HeaderH, ScreenW - DockPad * 2, screenH - HeaderH - DockPad - StatusBarH,
            afterDocked: p => PlayModeSpotlight.DrawAfterDocked(p, dt, dock, HeaderH, StatusBarH),
            afterFloatingWindow: (p, fw) => PlayModeSpotlight.DrawAfterFloatingWindow(p, dock, fw));
        paper.Box("test_popup").PositionType(PositionType.SelfDirected).Position(100, 100).Size(200, 150).Layer(Layer.Overlay);
        paper.EndFrame();

        return paper.CaptureLayout();
    }

    private sealed class StubGameViewPanel : GameViewPanel
    {
        public override string Title => "Game";
        public override string Icon => "";
        public override void OnGUI(Paper paper, float width, float height) { }
    }

    private sealed class StubPanel(string title) : DockPanel
    {
        public override string Title => title;
        public override void OnGUI(Paper paper, float width, float height) { }
    }

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls) { }
    }
}
