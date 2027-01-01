using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

[Collection("Navigation keys")]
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

    [Theory]
    [InlineData(189f)] // In the margins beside the drawn thumb
    [InlineData(199f)]
    public void Dragging_the_thumb_scrolls_the_shown_content_with_the_pointer(float x)
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse);
        var thumb = new Float2(x, 10);

        scene.Move(thumb, false);
        scene.Move(thumb, true);

        // The thumb is 24 tall with its margins in a track of 100, so 76 pixels of travel cover the 400 pixels of scrolling.
        foreach (float travel in new[] { 20f, 40f, 30f })
        {
            scene.Move(thumb + new Float2(0, travel), true);
            scene.Frame();
            Assert.Equal(travel * 400f / 76f, scene.ScrollY, 1);
        }

        scene.Move(thumb + new Float2(0, 30), false);
        scene.Frame();
        Assert.Equal(30f * 400f / 76f, scene.ScrollY, 1);
    }

    // An inner view of 200x100 at the top of an outer one of 200x200, which scrolls 800.
    private static void Nested(ScrollScene scene, float innerContent) =>
        Origami.ScrollView(scene.Paper, "outer", 200, 200).SmoothScroll(false).Body(outer =>
        {
            scene.OuterY = outer.ScrollY;
            Origami.ScrollView(scene.Paper, "inner", 200, 100).SmoothScroll(false).Body(inner =>
            {
                scene.ScrollY = inner.ScrollY;
                scene.Paper.Box("content").Width(200).Height(innerContent);
            });
            scene.Paper.Box("rest").Width(200).Height(900);
        });

    [Fact]
    public void The_wheel_scrolls_the_inner_view_to_its_end_before_the_one_around_it()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse, s => Nested(s, 101));
        scene.Move(new Float2(50, 50), false);

        scene.Wheel(-1);
        Assert.Equal((1f, 0f), (scene.ScrollY, scene.OuterY));

        scene.Wheel(-1);
        Assert.True(scene.OuterY > 0f);
    }

    [Fact]
    public void Throwing_an_inner_view_leaves_the_outer_one_still()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch, s => Nested(s, 500));

        scene.Paper.TouchDown(1, new Float2(100, 90));
        scene.Frame();
        for (float y = 80; y >= 50; y -= 10) scene.Touch(1, y);
        scene.Paper.TouchUp(1, new Float2(100, 50));
        for (int i = 0; i < 60; i++) scene.Frame();

        Assert.True(scene.ScrollY > 40f);
        Assert.Equal(0f, scene.OuterY);
    }

    [Fact]
    public void A_second_finger_scrolls_the_inner_view_while_the_first_drags_the_outer_one()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch, s => Nested(s, 500));
        Origami.ScrollTo("inner", new Float2(0, 400));
        scene.Frame();
        scene.Frame();

        // The inner view is at its end, so the first finger drags the outer one.
        scene.Paper.TouchDown(1, new Float2(100, 90));
        scene.Frame();
        scene.Touch(1, 70);
        Assert.Equal((400f, 20f), (scene.ScrollY, scene.OuterY));

        // The outer one is taken, so the second finger stays with the inner one, and can turn back to scroll it.
        scene.Paper.TouchDown(2, new Float2(50, 60));
        scene.Frame();
        scene.Touch(2, 40, 50);
        scene.Touch(2, 50, 50);
        Assert.Equal((390f, 20f), (scene.ScrollY, scene.OuterY));
    }

    [Fact]
    public void A_finger_held_still_on_the_thumb_can_still_drag_it()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch);
        // The bars only show under the pointer, so let them appear before the finger lands on one.
        scene.Move(new Float2(197, 10), false);
        scene.Frame();
        scene.Paper.TouchDown(1, new Float2(197, 10));
        scene.Frame();
        // Held still past a long press, which must not end the drag.
        for (int i = 0; i < 40; i++) scene.Frame();
        scene.Touch(1, 40, 197);
        Assert.Equal(30f * 400f / 76f, scene.ScrollY, 1);
    }

    [Theory]
    [InlineData(100f, true)]
    [InlineData(700f, false)]
    public void Dragging_an_item_near_the_edge_scrolls_only_the_view_under_the_pointer(float x, bool scrolls)
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse);
        DragDrop.StartDrag(new TestPayload());
        try
        {
            for (int i = 0; i < 20; i++) scene.Move(new Float2(x, 95), true);
        }
        finally { DragDrop.Cancel(); }

        Assert.Equal(scrolls, scene.ScrollY > 0f);
    }

    [Fact]
    public void ScrollTo_reaches_content_added_in_the_same_frame()
    {
        float height = 200;
        using var scene = new ScrollScene(PaperPointerKind.Mouse, s => List(s, height));
        scene.Frame();

        height = 500;
        Origami.ScrollTo("list", new Float2(0, 400));
        for (int i = 0; i < 40; i++) scene.Frame();

        Assert.Equal(400f, scene.ScrollY, 1);
    }

    [Fact]
    public void Pressing_the_track_scrolls_a_page_and_holding_it_stops_at_the_pointer()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse);
        var track = new Float2(197, 60);
        scene.Move(track, false);
        scene.Frame();

        scene.Move(track, true);
        for (int i = 0; i < 22; i++) scene.Frame();
        Assert.Equal(90f, scene.ScrollY, 1);

        for (int i = 0; i < 100; i++) scene.Frame();
        // Thumb of 24 over 76 of travel for 400: under the pointer from a scroll of 189 to 316.
        Assert.InRange(scene.ScrollY, 189f, 316f);
    }

    [Fact]
    public void Pressing_the_bar_is_not_a_press_on_what_holds_the_view()
    {
        int presses = 0, rightClicks = 0;
        using var scene = new ScrollScene(PaperPointerKind.Mouse, s =>
        {
            using (s.Paper.Box("holder").Width(200).Height(100).OnPress(_ => presses++).OnRightClick(_ => rightClicks++).Enter())
                List(s, 500);
        });

        foreach (float y in new[] { 10f, 90f })
        {
            scene.Move(new Float2(197, y), false);
            scene.Move(new Float2(197, y), true);
            scene.Move(new Float2(197, y), false);
            scene.Paper.SetPointerState(PaperMouseBtn.Right, 197, y, true, false);
            scene.Frame();
            scene.Paper.SetPointerState(PaperMouseBtn.Right, 197, y, false, false);
            scene.Frame();
        }
        Assert.Equal((0, 0), (presses, rightClicks));
        Assert.True(scene.ScrollY > 0f);
    }

    [Fact]
    public void Page_and_edge_keys_scroll_the_view_holding_the_focus()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse);
        scene.Key(PaperKey.End);
        Assert.Equal(0f, scene.ScrollY);

        scene.Move(new Float2(50, 50), false);
        scene.Move(new Float2(50, 50), true);
        scene.Move(new Float2(50, 50), false);

        scene.Key(PaperKey.PageDown);
        Assert.Equal(90f, scene.ScrollY, 1);
        scene.Key(PaperKey.End);
        Assert.Equal(400f, scene.ScrollY, 1);
        scene.Key(PaperKey.PageUp);
        Assert.Equal(310f, scene.ScrollY, 1);
        scene.Key(PaperKey.Home);
        Assert.Equal(0f, scene.ScrollY, 1);
    }

    [Fact]
    public void Page_keys_scroll_sideways_when_only_the_width_overflows()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse, s =>
            Origami.ScrollView(s.Paper, "list", 200, 100).Horizontal().Body(view =>
            {
                s.ScrollY = view.ScrollX;
                s.Paper.Box("content").Width(500).Height(50);
            }));
        scene.Move(new Float2(50, 25), false);
        scene.Move(new Float2(50, 25), true);
        scene.Move(new Float2(50, 25), false);

        scene.Key(PaperKey.PageDown);
        Assert.Equal(180f, scene.ScrollY, 1);
    }

    [Fact]
    public void Content_that_shrinks_during_a_thumb_drag_lets_go_of_the_thumb()
    {
        float height = 500;
        using var scene = new ScrollScene(PaperPointerKind.Mouse, s =>
            Origami.ScrollView(s.Paper, "list", 200, 100).ForceScrollbar().Body(view =>
            {
                s.ScrollY = view.ScrollY;
                s.Paper.Box("content").Width(200).Height(height);
            }));
        scene.Move(new Float2(197, 10), false);
        scene.Move(new Float2(197, 10), true);
        scene.Move(new Float2(197, 30), true);
        height = 50;
        scene.Frame();
        scene.Frame();
        scene.Move(new Float2(197, 30), false);
        height = 500;
        scene.Frame();
        scene.Frame();

        // Scrolling eases again, which it does not while the thumb is held.
        Origami.ScrollTo("list", new Float2(0, 300));
        scene.Frame();
        scene.Frame();
        Assert.InRange(scene.ScrollY, 0f, 299f);
    }

    // Rows of 20, of which only those in view are built.
    private static void Rows(ScrollScene scene) =>
        Origami.ScrollView(scene.Paper, "list", 200, 100).Body(view =>
        {
            scene.ScrollY = view.ScrollY;
            using (scene.Paper.Box("content").Width(200).Height(2000).Enter())
                for (int i = (int)(view.ScrollY / 20); i <= (int)((view.ScrollY + view.Height) / 20); i++)
                    scene.Paper.Box("row", i).PositionType(PositionType.SelfDirected).Position(0, i * 20).Width(200).Height(20);
        });

    [Fact]
    public void Page_keys_keep_working_once_the_focused_row_is_no_longer_built()
    {
        using var scene = new ScrollScene(PaperPointerKind.Mouse, Rows);
        scene.Move(new Float2(50, 10), false);
        scene.Move(new Float2(50, 10), true);
        scene.Move(new Float2(50, 10), false);

        for (int page = 1; page <= 4; page++)
        {
            scene.Key(PaperKey.PageDown);
            Assert.Equal(page * 90f, scene.ScrollY, 1);
        }
    }

    [Fact]
    public void Touch_scrolls_again_after_the_dragged_row_scrolled_out_of_being_built()
    {
        using var scene = new ScrollScene(PaperPointerKind.Touch, Rows);
        scene.Paper.TouchDown(1, new Float2(100, 95));
        scene.Frame();
        scene.Paper.TouchMove(1, new Float2(100, 50));
        scene.Frame();
        Origami.ScrollTo("list", new Float2(0, 1000));
        scene.Frame();
        scene.Frame();
        scene.Paper.TouchUp(1, new Float2(100, 50));
        scene.Frame();
        scene.Frame();

        scene.Paper.TouchDown(2, new Float2(100, 90));
        scene.Frame();
        scene.Paper.TouchMove(2, new Float2(100, 40));
        scene.Frame();
        scene.Frame();
        Assert.Equal(1050f, scene.ScrollY, 1);
    }

    private static void List(ScrollScene scene, float height) =>
        Origami.ScrollView(scene.Paper, "list", 200, 100).Body(view =>
        {
            scene.ScrollY = view.ScrollY;
            scene.Paper.Box("content").Width(200).Height(height);
        });

    private sealed class TestPayload : DragPayload
    {
        public override string DisplayName => "Test";
    }

    private sealed class ScrollScene : IDisposable
    {
        private readonly IDisposable _themeScope;
        private readonly Paper _paper;
        private readonly Action<ScrollScene> _draw;

        public Paper Paper => _paper;
        public float ScrollY, OuterY;

        public ScrollScene(PaperPointerKind kind, Action<ScrollScene>? draw = null)
        {
            _draw = draw ?? (scene => List(scene, 500));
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

        public void Move(Float2 at, bool down)
        {
            _paper.SetPointerState(PaperMouseBtn.Unknown, at.X, at.Y, false, true);
            _paper.SetPointerState(PaperMouseBtn.Left, at.X, at.Y, down, false);
            Frame();
        }

        public void Touch(long finger, float y, float x = 100)
        {
            _paper.TouchMove(finger, new Float2(x, y));
            Frame();
            Frame();
        }

        public void Wheel(float delta)
        {
            _paper.SetPointerWheel(delta);
            Frame();
            Frame();
        }

        public void Key(PaperKey key)
        {
            _paper.SetKeyState(key, true);
            Frame();
            _paper.SetKeyState(key, false);
            for (int i = 0; i < 40; i++) Frame();
        }

        public void Frame()
        {
            _paper.BeginFrame(0.016f);
            _draw(this);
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
