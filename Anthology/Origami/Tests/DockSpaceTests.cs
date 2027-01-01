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

    [Fact]
    public void DrawCallbacksRunBetweenDockedLayoutAndEachFloatingWindow()
    {
        var events = new List<string>();
        var docked = new RecordingPanel("docked", events);
        var back = new RecordingPanel("back", events);
        var front = new RecordingPanel("front", events);
        var fwBack = new FloatingWindow(DockNode.Leaf(back), new Float2(40, 40), new Float2(300, 200));
        var fwFront = new FloatingWindow(DockNode.Leaf(front), new Float2(120, 80), new Float2(300, 200));

        using var scene = new DockScene(DockNode.Leaf(docked), fwBack, fwFront);
        bool dockedFoundInAfterDocked = false;
        bool backFoundInAfterDocked = false;
        Rect backRect = default;
        Rect frontRect = default;

        scene.Frame(
            afterDocked: p =>
            {
                events.Add("afterDocked");
                dockedFoundInAfterDocked = scene.Dock.TryGetPanelRect(typeof(RecordingPanel), out _);
                backFoundInAfterDocked = scene.Dock.TryGetPanelRect(fwBack, typeof(RecordingPanel), out _);
                p.Box("mid_overlay").PositionType(PositionType.SelfDirected).Position(0, 0).Size(800, 600).IsNotInteractable();
            },
            afterFloatingWindow: (p, fw) =>
            {
                string tag = fw == fwBack ? "afterBack" : "afterFront";
                events.Add(tag);
                if (fw == fwBack)
                    Assert.True(scene.Dock.TryGetPanelRect(fw, typeof(RecordingPanel), out backRect));
                else
                    Assert.True(scene.Dock.TryGetPanelRect(fw, typeof(RecordingPanel), out frontRect));
                p.Box(tag).PositionType(PositionType.SelfDirected).Position(fw.Position.X, fw.Position.Y).Size(fw.Size.X, fw.Size.Y).IsNotInteractable();
            });

        Assert.Equal(["docked", "afterDocked", "back", "afterBack", "front", "afterFront"], events);
        Assert.True(dockedFoundInAfterDocked);
        Assert.False(backFoundInAfterDocked);
        Assert.Equal(40f, backRect.Min.X, 1);
        Assert.Equal(120f, frontRect.Min.X, 1);

        List<PaperElement> layout = scene.CaptureLayout();
        int idxMid = layout.FindIndex(e => e.Key == "mid_overlay");
        int idxBack = layout.FindIndex(e => e.Key == "fw_0");
        int idxAfterBack = layout.FindIndex(e => e.Key == "afterBack");
        int idxFront = layout.FindIndex(e => e.Key == "fw_1");
        int idxAfterFront = layout.FindIndex(e => e.Key == "afterFront");

        Assert.True(idxMid >= 0 && idxBack > idxMid && idxAfterBack > idxBack && idxFront > idxAfterBack && idxAfterFront > idxFront,
            $"Unexpected element order: mid={idxMid}, back={idxBack}, afterBack={idxAfterBack}, front={idxFront}, afterFront={idxAfterFront}");
    }

    [Fact]
    public void TryGetPanelRectPrefersActiveTab()
    {
        var inactive = new TestPanel();
        var active = new TestPanel();
        DockNode leafA = DockNode.Leaf(new RecordingPanel("other", []), inactive);
        leafA.ActiveTabIndex = 0;
        DockNode leafB = DockNode.Leaf(active);

        using var scene = new DockScene(DockNode.Split(SplitDirection.Horizontal, 0.5f, leafA, leafB));
        scene.Frame();

        Assert.True(scene.Dock.TryGetPanelRect(typeof(TestPanel), out Rect rect));
        Assert.True(rect.Min.X >= 390f, $"Expected right (active) leaf, got Min.X={rect.Min.X}");
    }

    [Fact]
    public void RemovingFloatingWindowDuringDrawStillDrawsNextOne()
    {
        var events = new List<string>();
        DockSpace? dock = null;
        var first = new FloatingWindow(
            DockNode.Leaf(new MutatingPanel("first", events, () => dock?.FloatingWindows.RemoveAt(0))),
            new Float2(40, 40), new Float2(240, 180));
        var second = new FloatingWindow(DockNode.Leaf(new RecordingPanel("second", events)),
            new Float2(120, 80), new Float2(240, 180));

        using var scene = new DockScene(DockNode.Leaf(new RecordingPanel("docked", events)), first, second);
        dock = scene.Dock;

        scene.Frame(
            afterDocked: null,
            afterFloatingWindow: (_, fw) => events.Add(fw == first ? "afterFirst" : "afterSecond"));

        Assert.Equal(["docked", "first", "second", "afterSecond"], events);
    }

    [Fact]
    public void DraggedWindowIsDrawnUnderThePointer()
    {
        using var scene = new DockScene(new TestPanel(), new TestPanel(), new TestPanel());
        scene.Drag(new Float2(400, 110), new Float2(420, 130), new Float2(350, 260));

        Assert.Equal(new Float2(50, 250), scene.WindowRect.Min);
    }

    [Fact]
    public void DetachedTabIsDrawnUnderThePointer()
    {
        using var scene = new DockScene(new TestPanel(), new TestPanel(), new TestPanel());
        scene.Drag(new Float2(120, 110), new Float2(140, 130), new Float2(220, 260));

        Assert.Equal(2, scene.Dock.FloatingWindows.Count);
        Assert.Equal(new Float2(200, 250), scene.WindowRect.Min);
    }

    [Fact]
    public void ResizedEdgeReturnsToThePointerAfterReachingTheMinimumSize()
    {
        using var scene = new DockScene(new TestPanel(), new TestPanel());
        scene.Drag(new Float2(101, 250), new Float2(300, 250), new Float2(790, 250), new Float2(201, 250));

        Assert.Equal(200, scene.WindowRect.Min.X);
        Assert.Equal(600, scene.WindowRect.Max.X);
    }

    [Fact]
    public void SplitterFollowsThePointerPastNestedSplitsAndLimits()
    {
        DockNode right = DockNode.Split(SplitDirection.Horizontal, 0.5f, DockNode.Leaf(new TestPanel()), DockNode.Leaf(new TestPanel()));
        DockNode left = DockNode.Leaf(new RecordingPanel("left", []));
        using var scene = new DockScene(DockNode.Split(SplitDirection.Horizontal, 0.5f, left, right));
        scene.Frame();
        float middle = Origami.Current.Metrics.SplitterSize / 2;

        scene.Drag(new Float2(400, 300), new Float2(300, 300), new Float2(5, 300), new Float2(200, 300));

        Assert.True(scene.Dock.TryGetPanelRect(typeof(RecordingPanel), out Rect rect));
        Assert.Equal(200 - middle, rect.Max.X, 1f);
    }

    private sealed class MutatingPanel(string name, List<string> events, Action mutate) : DockPanel
    {
        public override string Title => name;
        public override void OnGUI(Paper paper, float width, float height)
        {
            events.Add(name);
            mutate();
        }
    }

    private sealed class RecordingPanel(string name, List<string> events) : DockPanel
    {
        public override string Title => name;
        public override void OnGUI(Paper paper, float width, float height) => events.Add(name);
    }

    [Fact]
    public void Pressing_a_popup_focuses_the_panel_that_opened_it()
    {
        var panel = new PopupPanel();
        DockNode leaf = DockNode.Leaf(panel), other = DockNode.Leaf(new TestPanel());
        using var scene = new DockScene(leaf, new FloatingWindow(other, new Float2(400, 300), new Float2(300, 200)));
        scene.Frame();

        scene.Drag(new Float2(600, 420));
        scene.Frame();
        Assert.Same(other, scene.Dock.FocusedNode);

        scene.Drag((panel.Popup.Min + panel.Popup.Max) * 0.5f);
        scene.Frame();
        Assert.Same(leaf, scene.Dock.FocusedNode);
    }

    private sealed class PopupPanel : DockPanel
    {
        public Rect Popup;

        public override string Title => "Popup";

        public override void OnGUI(Paper paper, float width, float height)
            => paper.Box("popup").PositionType(PositionType.SelfDirected).Position(20, 20).Size(60, 60)
                .Layer(Layer.Topmost).StopEventPropagation().OnPostLayout((_, rect) => Popup = rect);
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

        public DockScene(DockNode root, params FloatingWindow[] floating)
        {
            _themeScope = Origami.PushTheme(OrigamiTheme.CreateDefaults());
            Dock = new DockSpace(root);
            Dock.FloatingWindows.AddRange(floating);
            _paper.SetPointerAbsent();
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

        public Rect WindowRect
        {
            get
            {
                Assert.True(Dock.TryGetPanelRect(Dock.FloatingWindows[^1], typeof(DockPanel), out Rect rect));
                return rect;
            }
        }

        public void Drag(Float2 from, params Float2[] path)
        {
            Pointer(from, false);
            Pointer(from, true);
            foreach (Float2 at in path) Pointer(at, true);
        }

        private void Pointer(Float2 at, bool down)
        {
            _paper.SetPointerState(PaperMouseBtn.Unknown, at.X, at.Y, false, true);
            _paper.SetPointerState(PaperMouseBtn.Left, at.X, at.Y, down, false);
            Frame();
        }

        public void Frame() => Frame(null, null);

        public void Frame(Action<Paper>? afterDocked, Action<Paper, FloatingWindow>? afterFloatingWindow)
        {
            _paper.BeginFrame(0.016f);
            Dock.Draw(_paper, 0, 0, 800, 600, afterDocked, afterFloatingWindow);
            TooltipSystem.Draw(_paper);
            _paper.EndFrame();
        }

        public List<PaperElement> CaptureLayout() => _paper.CaptureLayout();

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
