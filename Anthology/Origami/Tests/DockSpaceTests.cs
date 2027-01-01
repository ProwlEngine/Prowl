using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

[Collection("Tooltips")] // Hovering the close button claims the shared tooltip
public class DockSpaceTests
{
    [Fact]
    public void The_window_close_button_closes_every_tab()
    {
        var a = new TestPanel();
        var b = new TestPanel();
        var docked = new TestPanel();
        using var scene = new DockScene(docked, a, b);

        scene.ClickWindowClose();

        Assert.Empty(scene.Dock.FloatingWindows);
        Assert.Equal((1, 1, 0), (a.Closed, b.Closed, docked.Closed));
    }

    [Fact]
    public void A_panel_that_declines_keeps_the_whole_window_until_it_agrees()
    {
        var a = new TestPanel();
        var b = new TestPanel { Declines = true };
        var c = new TestPanel();
        using var scene = new DockScene(new TestPanel(), a, b, c);

        scene.ClickWindowClose();
        Assert.Equal(3, Assert.Single(scene.Dock.FloatingWindows).Node.Tabs!.Count);

        b.FinishClosing!();
        scene.Frame();
        Assert.Empty(scene.Dock.FloatingWindows);
        Assert.Equal((1, 1, 1), (a.Closed, b.Closed, c.Closed));
    }

    private sealed class TestPanel : DockPanel
    {
        public bool Declines;
        public int Closed;
        public Action? FinishClosing;

        public override string Title => "Test";
        public override void OnGUI(Paper paper, float width, float height) { }
        public override void OnClosed() => Closed++;

        public override bool OnCloseRequested(Action close)
        {
            FinishClosing = close;
            return !Declines;
        }
    }

    private sealed class DockScene : IDisposable
    {
        private readonly IDisposable _themeScope;
        private readonly Paper _paper = new(new NullRenderer(), 800, 600, new FontAtlasSettings());

        public readonly DockSpace Dock;

        public DockScene(DockPanel docked, params DockPanel[] floating)
        {
            _themeScope = Origami.PushTheme(OrigamiTheme.CreateDefaults());
            Dock = new DockSpace(DockNode.Leaf(docked));
            Dock.FloatingWindows.Add(new FloatingWindow(DockNode.Leaf(floating), new Float2(100, 100), new Float2(500, 300)));
            _paper.SetPointerAbsent();
            Frame();
        }

        public void ClickWindowClose()
        {
            FloatingWindow window = Dock.FloatingWindows[0];
            var at = new Float2(window.Position.X + window.Size.X - 18, window.Position.Y + Origami.Current.Metrics.TabBarHeight / 2);
            Pointer(at, false);
            Pointer(at, true);
            Pointer(at, false);
            Frame();
        }

        private void Pointer(Float2 at, bool down)
        {
            _paper.SetPointerState(PaperMouseBtn.Unknown, at.X, at.Y, false, true);
            _paper.SetPointerState(PaperMouseBtn.Left, at.X, at.Y, down, false);
            Frame();
        }

        public void Frame()
        {
            _paper.BeginFrame(0.016f);
            Dock.Draw(_paper, 0, 0, 800, 600);
            TooltipSystem.Draw(_paper);
            _paper.EndFrame();
        }

        public void Dispose() => _themeScope.Dispose();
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
