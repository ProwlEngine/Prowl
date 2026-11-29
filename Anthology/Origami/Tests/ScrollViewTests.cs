using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

public class ScrollViewTests
{
    [Fact]
    public void A_touch_drag_on_the_content_scrolls_it()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch);

        scene.Drag(new Float2(100, 80), new Float2(100, 20));

        Assert.Equal(60f, scene.ScrollY, 1);
    }

    [Fact]
    public void A_mouse_drag_on_the_content_does_not_scroll_it()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse);

        scene.Drag(new Float2(100, 80), new Float2(100, 20));

        Assert.Equal(0f, scene.ScrollY, 1);
    }

    [Fact]
    public void A_touch_drag_stops_at_the_end_of_the_content()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch);

        for (int i = 0; i < 10; i++)
            scene.Drag(new Float2(100, 90), new Float2(100, 10));

        Assert.Equal(400f, scene.ScrollY, 1);
    }

    private sealed class ScrollScene : IDisposable
    {
        private readonly IDisposable _themeScope;
        private readonly Paper _paper;

        public float ScrollY;

        public ScrollScene(PaperPointerKind kind)
        {
            using var stream = typeof(ScrollViewTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
            var theme = OrigamiTheme.CreateDefaults();
            theme.Font = new FontFile(stream);
            _themeScope = Origami.PushTheme(theme);
            _paper = new Paper(new NullRenderer(), 800, 600, new FontAtlasSettings());
            _paper.PointerKind = kind;
            _paper.DragThreshold = new Float2(4, 4);
            _paper.SetPointerAbsent();
            Frame();
        }

        public void Drag(Float2 from, Float2 to)
        {
            Move(from, false);
            Move(from, true);
            for (int i = 1; i <= 4; i++)
                Move(from + (to - from) * (i / 4f), true);
            Move(to, false);
        }

        private void Move(Float2 at, bool down)
        {
            _paper.SetPointerState(PaperMouseBtn.Unknown, at.X, at.Y, false, true);
            _paper.SetPointerState(PaperMouseBtn.Left, at.X, at.Y, down, false);
            Frame();
        }

        private void Frame()
        {
            _paper.BeginFrame(0.016f);
            Origami.ScrollView(_paper, "list", 200, 100).Body(view =>
            {
                ScrollY = view.ScrollY;
                _paper.Box("content").Width(200).Height(500);
            });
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
