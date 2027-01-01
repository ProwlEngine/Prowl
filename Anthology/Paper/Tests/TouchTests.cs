using Prowl.PaperUI;
using Prowl.PaperUI.Events;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

/// <summary>Fingers pressing on their own, and the gestures they make.</summary>
public class TouchTests
{
    private readonly Paper _paper = new(new NullRenderer(), 800, 600, new FontAtlasSettings());
    private readonly List<string> _log = [];
    private readonly List<GestureEvent> _gestures = [];
    private Action _tree = () => { };

    [Fact]
    public void Two_fingers_press_two_buttons_at_once()
    {
        _tree = () => { Logged("a", 0); Logged("b", 100); };
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        _paper.TouchDown(2, new Float2(150, 50));
        Frame();
        Assert.Equal(["a press", "b press"], _log);
        Assert.Equal(2, _paper.TouchCount);
        Assert.NotEqual(_paper.GetTouch(0).ElementId, _paper.GetTouch(1).ElementId);
        Assert.All(new[] { 0, 1 }, i => Assert.True(_paper.IsElementActive(_paper.GetTouch(i).ElementId)));

        _paper.TouchUp(1, new Float2(50, 50));
        Frame();
        _paper.TouchUp(2, new Float2(150, 50));
        Frame();
        Assert.Equal(["a press", "b press", "a click", "a release", "b click", "b release"], _log);
        Assert.Equal(0, _paper.TouchCount);
        Assert.Equal(0, _paper.ActiveElementId);
    }

    [Fact]
    public void Two_fingers_drag_two_elements_each_by_its_own_movement()
    {
        var moved = new Dictionary<string, Float2> { ["a"] = default, ["b"] = default };
        _tree = () =>
        {
            foreach ((string id, int x) in new[] { ("a", 0), ("b", 100) })
                Box(id, x).OnDragging(e => { moved[id] += e.Delta; Assert.Equal(id == "a" ? 1 : 2, _paper.CurrentTouchId); });
        };
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        _paper.TouchDown(2, new Float2(150, 50));
        for (int i = 0; i <= 5; i++)
        {
            _paper.TouchMove(1, new Float2(50, 50 + i * 10));
            _paper.TouchMove(2, new Float2(150 + i * 20, 50));
            Frame();
        }
        Assert.Equal(new Float2(0, 50), moved["a"]);
        Assert.Equal(new Float2(100, 0), moved["b"]);
        Assert.Null(_paper.CurrentTouchId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_tap_between_two_frames_is_a_click(bool withOther)
    {
        _tree = () => { Logged("a", 0); Box("b", 100); };
        Frame();
        if (withOther) _paper.TouchDown(9, new Float2(150, 50));
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        _paper.TouchUp(1, new Float2(50, 50));
        for (int i = 0; i < 4; i++) Frame();
        Assert.Equal(["a press", "a click", "a release"], _log);
    }

    [Fact]
    public void A_lifted_finger_leaves_nothing_hovered_and_gives_the_pointer_back()
    {
        int hovers = 0;
        _tree = () => Box("a", 0).OnHover(_ => hovers++);
        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        Assert.Equal(PaperPointerKind.Touch, _paper.PointerKind);
        _paper.TouchUp(1, new Float2(50, 50));
        Frame();
        int seen = hovers;
        Frame();
        Assert.Equal(seen, hovers);
        Assert.Equal(0, _paper.HoveredElementId);
        Assert.Equal(PaperPointerKind.Mouse, _paper.PointerKind);
    }

    [Fact]
    public void Two_taps_near_each_other_double_click()
    {
        int count = 0;
        _tree = () => Box("a", 0).OnDoubleClick(_ => count++);
        Frame();
        foreach (int x in new[] { 40, 55 }) Tap(1, new Float2(x, 50));
        Assert.Equal(1, count);
    }

    [Fact]
    public void A_cancelled_finger_ends_its_drag_and_clicks_nothing()
    {
        _tree = () => Logged("a", 0).OnDragEnd(_ => _log.Add("a drag end"));
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        _paper.TouchCancel(1);
        Frame();
        Assert.Equal(["a press", "a release"], _log);

        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        _paper.TouchMove(1, new Float2(80, 50));
        Frame();
        _paper.CancelTouches();
        Frame();
        Assert.Equal(["a drag end", "a release"], _log.Skip(3));
        Assert.Equal(0, _paper.TouchCount);
    }

    [Theory]
    [InlineData(true, new[] { "a press", "long", "a release" })]
    [InlineData(false, new[] { "a press", "a click", "a release" })]
    public void A_long_press_only_replaces_the_click_when_something_listens(bool listens, string[] expected)
    {
        _tree = () => { var a = Logged("a", 0); if (listens) a.OnLongPress(_ => _log.Add("long")); };
        Hold();
        Assert.Equal(expected, _log);
    }

    [Fact]
    public void A_finger_held_still_right_clicks_once()
    {
        _tree = () => Logged("a", 0).OnRightClick(e => _log.Add("menu " + e.Button));
        Hold();
        Assert.Equal(["a press", "menu Right", "a release"], _log);
    }

    [Fact]
    public void Spreading_and_turning_two_fingers_reports_the_whole_change()
    {
        _tree = () => { using (GestureArea().Enter()) { Logged("a", 0); Logged("b", 100); } };
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        _paper.TouchDown(2, new Float2(150, 50));
        Frame();
        Assert.Equal(GesturePhase.Start, Assert.Single(_gestures).Phase);

        // The first finger stays, the second goes round it a quarter turn and out to twice the distance.
        for (int i = 1; i <= 10; i++)
        {
            float angle = MathF.PI / 2 * i / 10, distance = 100 + 10 * i;
            _paper.TouchMove(2, new Float2(50 + MathF.Cos(angle) * distance, 50 + MathF.Sin(angle) * distance));
            Frame();
        }
        GestureEvent last = _gestures[^1];
        Assert.Equal(GesturePhase.Change, last.Phase);
        Assert.Equal(2f, last.TotalScale, 3);
        Assert.Equal(MathF.PI / 2, last.TotalRotation, 3);
        Assert.Equal(2f, _gestures.Aggregate(1f, (v, e) => v * e.Scale), 3);
        Float2 pan = _gestures.Aggregate(Float2.Zero, (v, e) => v + e.ScreenPan);
        Assert.Equal(-50f, pan.X, 2);
        Assert.Equal(100f, pan.Y, 2);

        _paper.TouchUp(2, new Float2(50, 250));
        Frame();
        Assert.Equal(GesturePhase.End, _gestures[^1].Phase);
        _paper.TouchUp(1, new Float2(50, 50));
        Frame();
        Assert.DoesNotContain(_log, l => l.EndsWith("click"));
        Assert.Equal(2, _log.Count(l => l.EndsWith("release")));
    }

    [Fact]
    public void A_gesture_ends_a_drag_that_was_under_way()
    {
        _tree = () => { using (GestureArea().Enter()) Box("a", 0).OnDragStart(_ => _log.Add("start")).OnDragEnd(_ => _log.Add("end")); };
        Frame();
        _paper.TouchDown(1, new Float2(20, 50));
        Frame();
        _paper.TouchMove(1, new Float2(60, 50));
        Frame();
        _paper.TouchDown(2, new Float2(90, 50));
        Frame();
        _paper.TouchMove(1, new Float2(10, 50));
        Frame();
        Assert.Equal(["start", "end"], _log);
        Assert.True(_gestures[^1].TotalScale > 1);
    }

    [Theory]
    [InlineData(30)]
    [InlineData(144)]
    public void A_drag_reports_the_speed_it_was_let_go_at(int fps)
    {
        Float2 velocity = default;
        _tree = () => Box("a", 0).OnDragEnd(e => velocity = e.Velocity);
        Frame(1f / fps);
        _paper.TouchDown(1, new Float2(10, 50));
        for (int i = 0; i <= fps / 5; i++)
        {
            _paper.TouchMove(1, new Float2(10 + 300f * i / fps, 50));
            Frame(1f / fps);
        }
        _paper.TouchUp(1, new Float2(10 + 300f * (fps / 5) / fps, 50));
        Frame(1f / fps);
        Assert.InRange(velocity.X, 270, 330);
    }

    [Fact]
    public void Clearing_input_from_a_finger_event_drops_every_finger()
    {
        _tree = () => { Logged("a", 0); Box("b", 100).OnPress(_ => _paper.ClearInput()); };
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        Frame();
        _paper.TouchDown(2, new Float2(150, 50));
        Frame();
        Assert.Equal(0, _paper.TouchCount);
        Assert.Equal(0, _paper.ActiveElementId);
        Assert.False(_paper.IsPointerDown(PaperMouseBtn.Left));
        _log.Clear();
        Tap(1, new Float2(50, 50));
        Assert.Equal(["a press", "a click", "a release"], _log);
    }

    [Fact]
    public void Resting_fingers_allocate_nothing()
    {
        _tree = () => { };
        _paper.TouchDown(1, new Float2(50, 50));
        _paper.TouchDown(2, new Float2(150, 50));
        for (int i = 0; i < 200; i++) Frame();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 50; i++) Frame();
        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    private void Hold()
    {
        Frame();
        _paper.TouchDown(1, new Float2(50, 50));
        for (int i = 0; i < 60; i++) Frame();
        _paper.TouchUp(1, new Float2(50, 50));
        Frame();
        Frame();
    }

    private void Tap(long id, Float2 at)
    {
        _paper.TouchDown(id, at);
        Frame();
        _paper.TouchUp(id, at);
        Frame();
    }

    private ElementBuilder Box(string id, int x) => _paper.Box(id).PositionType(PositionType.SelfDirected).Position(x, 0).Size(100);
    private ElementBuilder GestureArea() => _paper.Box("area").Size(400).OnGesture(e => _gestures.Add(e));
    private ElementBuilder Logged(string id, int x) => Box(id, x)
        .OnPress(_ => _log.Add(id + " press")).OnClick(_ => _log.Add(id + " click")).OnRelease(_ => _log.Add(id + " release"));

    private void Frame(float dt = 1f / 60f)
    {
        _paper.BeginFrame(dt);
        _tree();
        _paper.EndFrame();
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
