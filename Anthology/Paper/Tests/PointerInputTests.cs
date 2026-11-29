// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Vector;

namespace Tests;

/// <summary>
/// Pointer input a host feeds from something other than a mouse: a ray or a fingertip that may
/// leave the canvas entirely, jitter more than a mouse, and land on empty parts of the layout.
/// </summary>
public class PointerInputTests
{
    [Fact]
    public void The_vertical_drag_threshold_is_its_own_value()
    {
        var paper = NewPaper();
        paper.DragThreshold = new Float2(100, 4);

        bool dragged = false;
        Frame(paper, 50, 50, down: false, p => Target(p).OnDragStart(_ => dragged = true));
        Frame(paper, 50, 50, down: true, p => Target(p).OnDragStart(_ => dragged = true));
        Frame(paper, 50, 60, down: true, p => Target(p).OnDragStart(_ => dragged = true));

        Assert.True(dragged);
    }

    [Fact]
    public void A_wider_threshold_keeps_a_jittery_press_a_click()
    {
        var paper = NewPaper();
        paper.DragThreshold = new Float2(20, 20);

        int clicks = 0;
        bool dragged = false;
        void Tree(Paper p) => Target(p).OnClick(_ => clicks++).OnDragStart(_ => dragged = true);

        Frame(paper, 50, 50, down: false, Tree);
        Frame(paper, 50, 50, down: true, Tree);
        Frame(paper, 58, 44, down: true, Tree);
        Frame(paper, 52, 56, down: false, Tree);

        Assert.False(dragged);
        Assert.Equal(1, clicks);
    }

    [Fact]
    public void The_drag_threshold_defaults_to_the_system_value()
    {
        var paper = NewPaper();
        Int2 system = SystemInformation.DragThreshold;

        Assert.Equal(new Float2(system.X, system.Y), paper.DragThreshold);
    }

    [Fact]
    public void An_absent_pointer_hovers_nothing()
    {
        var paper = NewPaper();

        Frame(paper, 50, 50, down: false, p => Target(p));
        Assert.NotEqual(0, paper.HoveredElementId);

        paper.SetPointerAbsent();
        Frame(paper, p => Target(p));

        Assert.False(paper.IsPointerPresent);
        Assert.Equal(0, paper.HoveredElementId);
        Assert.False(paper.WantsCapturePointer);
    }

    [Fact]
    public void Moving_the_pointer_brings_it_back()
    {
        var paper = NewPaper();
        paper.SetPointerAbsent();
        Frame(paper, p => Target(p));

        Frame(paper, 50, 50, down: false, p => Target(p));

        Assert.True(paper.IsPointerPresent);
        Assert.NotEqual(0, paper.HoveredElementId);
    }

    [Fact]
    public void Going_absent_does_not_report_a_jump_as_motion()
    {
        var paper = NewPaper();
        Frame(paper, 50, 50, down: false, p => Target(p));

        paper.SetPointerAbsent();
        Frame(paper, p => Target(p));

        Assert.Equal(Float2.Zero, paper.PointerDelta);
    }

    [Fact]
    public void The_pointer_kind_is_kept_until_changed()
    {
        var paper = NewPaper();
        Assert.Equal(PaperPointerKind.Mouse, paper.PointerKind);

        paper.PointerKind = PaperPointerKind.Touch;
        Frame(paper, 50, 50, down: false, p => Target(p));

        Assert.Equal(PaperPointerKind.Touch, paper.PointerKind);
    }

    [Fact]
    public void Empty_canvas_is_not_a_hit()
    {
        var paper = NewPaper();
        Frame(paper, p => Target(p));

        Assert.False(paper.HitsElement(new Float2(500, 400)));
    }

    [Fact]
    public void A_bare_layout_container_is_not_a_hit()
    {
        var paper = NewPaper();
        Frame(paper, p => p.Box("holder").Width(300).Height(300));

        Assert.False(paper.HitsElement(new Float2(150, 150)));
    }

    [Fact]
    public void A_filled_element_is_a_hit()
    {
        var paper = NewPaper();
        Frame(paper, p => p.Box("panel").Width(300).Height(300).BackgroundColor(Color.White));

        Assert.True(paper.HitsElement(new Float2(150, 150)));
        Assert.False(paper.HitsElement(new Float2(400, 150)));
    }

    [Fact]
    public void An_element_with_a_handler_is_a_hit_even_when_unfilled()
    {
        var paper = NewPaper();
        Frame(paper, p => Target(p).OnClick(_ => { }));

        Assert.True(paper.HitsElement(new Float2(50, 50)));
    }

    [Fact]
    public void A_bare_child_over_a_filled_parent_is_a_hit()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (p.Box("panel").Width(300).Height(300).BackgroundColor(Color.White).Enter())
                p.Box("spacer").Width(100).Height(100);
        });

        Assert.True(paper.HitsElement(new Float2(50, 50)));
    }

    [Fact]
    public void A_non_interactable_element_is_not_a_hit()
    {
        var paper = NewPaper();
        Frame(paper, p => p.Box("panel").Width(300).Height(300).BackgroundColor(Color.White).IsNotInteractable());

        Assert.False(paper.HitsElement(new Float2(150, 150)));
    }

    [Fact]
    public void Hit_testing_a_point_leaves_hover_alone()
    {
        var paper = NewPaper();
        Frame(paper, 50, 50, down: false, p => Target(p).BackgroundColor(Color.White));
        int hovered = paper.HoveredElementId;

        paper.HitsElement(new Float2(500, 400));

        Assert.Equal(hovered, paper.HoveredElementId);
        Assert.Equal(new Float2(50, 50), paper.PointerPos);
    }

    private static Paper NewPaper() => new(new NullRenderer(), 800, 600, new FontAtlasSettings());

    private static ElementBuilder Target(Paper p) => p.Box("target").Width(100).Height(100);

    private static void Frame(Paper paper, float x, float y, bool down, Action<Paper> tree)
    {
        paper.SetPointerState(PaperMouseBtn.Unknown, x, y, false, true);
        paper.SetPointerState(PaperMouseBtn.Left, x, y, down, false);
        Frame(paper, tree);
    }

    private static void Frame(Paper paper, Action<Paper> tree)
    {
        paper.BeginFrame(1f / 60f);
        tree(paper);
        paper.EndFrame();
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
