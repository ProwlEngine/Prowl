// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

/// <summary>
/// Reading a laid out frame back: where every element ended up, what clips it, and which ones are cut off. What
/// matters is that the answers match what is drawn, so raised layers, transforms and scrolled content all count.
/// </summary>
public class InspectionTests
{
    // ================================================================
    //  CaptureLayout
    // ================================================================

    [Fact]
    public void Elements_are_listed_parents_first_with_their_place_in_the_tree()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "panel", 100, 50, 300, 200).Enter())
            {
                At(p, "a", 10, 20, 30, 40);
                At(p, "b", 60, 20, 30, 40);
            }
            At(p, "after", 500, 0, 10, 10);
        });

        List<PaperElement> elements = paper.CaptureLayout();

        Assert.Equal(["", "panel", "a", "b", "after"], elements.Select(e => e.Key));
        Assert.Equal([-1, 0, 1, 1, 0], elements.Select(e => e.Parent));
        Assert.Equal([0, 1, 2, 2, 1], elements.Select(e => e.Depth));
        Assert.Equal(new Rect(0, 0, 800, 600), elements[0].Bounds);
        Assert.Equal(new Rect(110, 70, 140, 110), elements[2].Bounds);
        Assert.All(elements, e => Assert.Equal(e.ID, e.Handle.Data.ID));
    }

    [Fact]
    public void Text_is_captured_unless_it_is_masked()
    {
        var paper = NewPaper();
        FontFile font = LoadFont();
        Frame(paper, p =>
        {
            At(p, "label", 0, 0, 100, 20).Text("Play", font);
            At(p, "password", 0, 30, 100, 20).Text("hunter2", font).IsPassword();
        });

        Assert.Equal("Play", Find(paper, "label").Text);
        Assert.Equal("", Find(paper, "password").Text);
    }

    [Fact]
    public void Bounds_are_where_transforms_put_the_element()
    {
        var paper = NewPaper();
        Rect drawn = default;
        Frame(paper, p =>
        {
            using (At(p, "moved", 100, 0, 200, 100).Translate(50, 10).Enter())
            using (At(p, "scaled", 0, 0, 100, 100).Scale(2).Enter())
                p.Draw((canvas, rect) => drawn = new Rect(
                    canvas.GetTransform().TransformPoint(rect.Min), canvas.GetTransform().TransformPoint(rect.Max)));
        });

        Assert.Equal(new Rect(150, 10, 350, 110), Find(paper, "moved").Bounds);
        // Scaled about its center, inside a parent that is itself moved.
        Assert.Equal(new Rect(100, -40, 300, 160), Find(paper, "scaled").Bounds);
        Assert.Equal(drawn, Find(paper, "scaled").Bounds);
    }

    [Fact]
    public void The_clip_is_what_every_clipping_ancestor_leaves()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "outer", 100, 100, 200, 200).Clip().Enter())
            using (At(p, "inner", 150, 0, 200, 100).Clip().Enter())
                At(p, "leaf", 0, 0, 400, 20);
        });

        Assert.Equal(new Rect(0, 0, 800, 600), Find(paper, "outer").Clip);
        Assert.Equal(new Rect(100, 100, 300, 300), Find(paper, "inner").Clip);
        PaperElement leaf = Find(paper, "leaf");
        Assert.Equal(new Rect(250, 100, 300, 200), leaf.Clip);
        Assert.Equal(new Rect(250, 100, 300, 120), leaf.VisibleBounds);
        Assert.True(Find(paper, "inner").Clips);
        Assert.False(leaf.Clips);
    }

    [Fact]
    public void A_raised_layer_escapes_its_ancestors_clip_unless_one_isolates_layers()
    {
        var paper = NewPaper();
        Rect drawnClip = default;
        void Tree(bool isolate) => Frame(paper, p =>
        {
            var panel = At(p, "panel", 100, 100, 200, 200).Clip();
            if (isolate) panel.IsolateLayers();
            using (panel.Enter())
            using (At(p, "row", 0, 0, 200, 20).Clip().Enter())
            using (At(p, "popup", 0, 20, 300, 300).Layer(Layer.Overlay).Enter())
            using (At(p, "item", 0, 0, 300, 20).Enter())
                p.Draw((canvas, _) => canvas.GetCurrentClipRect(out drawnClip));
        });

        Tree(isolate: false);
        Assert.Equal(new Rect(0, 0, 800, 600), Find(paper, "popup").Clip);
        Assert.Equal(new Rect(0, 0, 800, 600), Find(paper, "item").Clip);
        Assert.Equal(drawnClip, Find(paper, "item").Clip);

        Tree(isolate: true);
        Assert.Equal(new Rect(100, 100, 300, 300), Find(paper, "popup").Clip);
        Assert.Equal(new Rect(100, 100, 300, 300), Find(paper, "item").Clip);
        Assert.Equal(drawnClip, Find(paper, "item").Clip);
    }

    [Fact]
    public void Hidden_and_fully_transparent_subtrees_are_captured_as_not_visible()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "hidden", 0, 0, 100, 100).Visible(false).Enter()) At(p, "in_hidden", 0, 0, 10, 10);
            using (At(p, "clear", 0, 0, 100, 100).Opacity(0).Enter()) At(p, "in_clear", 0, 0, 10, 10);
            At(p, "shown", 0, 0, 10, 10);
        });

        Assert.Equal(["", "shown"], paper.CaptureLayout().Where(e => e.Visible).Select(e => e.Key));
        Assert.Equal(6, paper.CaptureLayout().Count);
    }

    [Fact]
    public void The_dev_tools_leave_themselves_out()
    {
        var paper = NewPaper();
        paper.DevTools.Enabled = true;
        paper.DevTools.Font = LoadFont();
        void Tree(Paper p) => At(p, "app", 0, 0, 100, 100);

        Frame(paper, Tree);
        Assert.Equal(["", "app"], paper.CaptureLayout().Select(e => e.Key));

        paper.SetKeyState(PaperKey.F12, true);
        Frame(paper, Tree);
        // Open, the DevTools move the app into a clipped area above their panel.
        Assert.Equal(["", "__dt_appviewport", "app"], paper.CaptureLayout().Select(e => e.Key));
        Assert.True(paper.CountOfAllElements > 3);
    }

    [Fact]
    public void ElementAt_finds_what_the_pointer_would_hit_without_moving_it()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            At(p, "under", 0, 0, 100, 100);
            At(p, "over", 50, 0, 100, 100);
        });

        Assert.Equal("under", paper.ElementAt(new Float2(25, 50)).Data.Key);
        Assert.Equal("over", paper.ElementAt(new Float2(75, 50)).Data.Key);
        Assert.False(paper.ElementAt(new Float2(-5, 50)).IsValid);
        Assert.Equal(0, paper.HoveredElementId);
    }

    [Fact]
    public void Nothing_is_read_from_a_tree_that_is_not_laid_out_yet()
    {
        var paper = NewPaper();
        void AssertNothing()
        {
            Assert.Empty(paper.CaptureLayout());
            Assert.Empty(paper.FindOverflows(0f));
            Assert.False(paper.ElementAt(new Float2(50, 50)).IsValid);
            Assert.False(paper.HitsElement(new Float2(50, 50)));
        }

        AssertNothing();
        // The second frame has fewer elements than the first, whose raised layers must not linger.
        for (int popups = 5; popups >= 0; popups -= 5)
        {
            int asked = 0;
            Frame(paper, p =>
            {
                AssertNothing();
                At(p, "box", 0, 0, 100, 100).BackgroundColor(Color.Red).Translate(10, 0)
                    .OnPostLayout((_, _) => { AssertNothing(); asked++; });
                for (int i = 0; i < popups; i++) p.Box("popup", i).Size(10).Layer(Layer.Overlay);
                AssertNothing();
            });

            Assert.Equal(1, asked);
            Assert.Equal(2 + popups, paper.CaptureLayout().Count);
            Assert.Equal("box", paper.ElementAt(new Float2(50, 90)).Data.Key);
        }
    }

    [Fact]
    public void Nothing_is_read_once_the_root_is_destroyed()
    {
        var paper = NewPaper();
        void Tree(Paper p)
        {
            At(p, "box", 0, 0, 100, 100);
            At(p, "popup", 0, 0, 100, 100).Layer(Layer.Overlay);
        }

        Frame(paper, Tree);
        paper.DestroyElement(paper.RootElement);
        Assert.Empty(paper.CaptureLayout());
        Assert.Empty(paper.FindOverflows(0f));
        Assert.False(paper.ElementAt(new Float2(50, 50)).IsValid);

        Frame(paper, Tree);
        Assert.Equal(3, paper.CaptureLayout().Count);
        paper.DestroyElement(Find(paper, "popup").Handle);
        Assert.Equal(["", "box"], paper.CaptureLayout().Select(e => e.Key));
        Assert.Equal("box", paper.ElementAt(new Float2(50, 50)).Data.Key);
    }

    [Fact]
    public void The_layout_can_be_read_from_an_event_handler()
    {
        var paper = NewPaper();
        int seen = 0;
        void Tree(Paper p) => At(p, "box", 0, 0, 100, 100).OnHover(_ => seen = paper.CaptureLayout().Count);

        paper.SetPointerPosition(50, 50);
        paper.BeginFrame(1f / 60f);
        Tree(paper);
        paper.EndFrame();

        Assert.Equal(2, seen);
    }

    [Fact]
    public void The_pointer_reads_the_same_inside_an_element_before_its_frame_is_laid_out()
    {
        var paper = NewPaper();
        paper.SetPointerPosition(30, 40);
        paper.BeginFrame(1f / 60f);
        ElementHandle box = default;
        using (At(paper, "box", 0, 0, 100, 100).Enter()) box = paper.CurrentParent;
        Float2 building = paper.PointerPosIn(box);
        paper.EndFrame();

        Assert.Equal(new Float2(30, 40), building);
        Assert.Equal(building, paper.PointerPosIn(box));
    }

    [Fact]
    public void An_opacity_that_is_not_a_number_is_visible_because_it_is_drawn()
    {
        var paper = NewPaper();
        bool drawn = false;
        Frame(paper, p =>
        {
            using (At(p, "box", 0, 0, 100, 100).Opacity(float.NaN).Enter())
                p.Draw((_, _) => drawn = true);
        });

        Assert.True(drawn);
        Assert.True(Find(paper, "box").Visible);
    }

    // ================================================================
    //  FindOverflows
    // ================================================================

    [Fact]
    public void Elements_past_the_viewport_are_reported_with_the_pixels_on_each_side()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            At(p, "fits", 0, 0, 800, 600);
            At(p, "top_left", -10, -20, 100, 100);
            At(p, "bottom_right", 750, 590, 100, 100);
            At(p, "outside", 900, 0, 50, 50);
            At(p, "empty", 900, 0, 0, 50);
        });

        List<PaperOverflow> overflows = paper.FindOverflows(0.5f);

        Assert.Equal(["top_left", "bottom_right", "outside"], overflows.Select(o => o.Element.Key));
        Assert.Equal([(10, 20, 0, 0), (0, 0, 50, 90), (0, 0, 150, 0)], overflows.Select(Sides));
    }

    [Fact]
    public void The_same_layout_overflows_only_at_the_smaller_viewport()
    {
        var paper = NewPaper();
        static void Tree(Paper p) => At(p, "bar", 900, 0, 500, 40);

        paper.SetResolution(1920, 1080);
        Frame(paper, Tree);
        Assert.Empty(paper.FindOverflows(0.5f));

        paper.SetResolution(1280, 800);
        Frame(paper, Tree);
        Assert.Equal((0, 0, 120, 0), Sides(Assert.Single(paper.FindOverflows(0.5f))));
    }

    [Fact]
    public void An_overflow_within_the_tolerance_is_ignored()
    {
        var paper = NewPaper();
        Frame(paper, p => At(p, "bar", 0, 0, 803, 40));

        Assert.Empty(paper.FindOverflows(3f));
        Assert.Single(paper.FindOverflows(2.9f));
    }

    [Fact]
    public void Content_cut_off_by_a_clipping_ancestor_is_reported()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "panel", 100, 100, 200, 100).Clip().Enter())
                At(p, "label", 150, 10, 80, 20);
            using (At(p, "open", 400, 100, 200, 100).Enter())
                At(p, "spills", 150, 10, 80, 20);
        });

        PaperOverflow overflow = Assert.Single(paper.FindOverflows(0.5f));
        Assert.Equal("label", overflow.Element.Key);
        Assert.Equal((0, 0, 30, 0), Sides(overflow));
    }

    [Fact]
    public void A_clip_outside_the_one_around_it_collapses_onto_its_nearest_edge()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            void Panel(string key, float x, float y)
            {
                using (At(p, key + "_panel", x, y, 100, 100).Clip().Enter())
                    At(p, key, 25, 25, 50, 50);
            }
            Panel("left", -200, 100);
            Panel("right", 900, 100);
            Panel("top", 100, -200);
            Panel("bottom", 100, 700);
        });

        Assert.Equal(new Rect(0, 100, 0, 200), Find(paper, "left").Clip);
        Assert.Equal(new Rect(800, 100, 800, 200), Find(paper, "right").Clip);
        Assert.Equal(new Rect(100, 0, 200, 0), Find(paper, "top").Clip);
        Assert.Equal(new Rect(100, 600, 200, 600), Find(paper, "bottom").Clip);

        // As far out on each side, so cut off by as much, and only on that side.
        Dictionary<string, (int, int, int, int)> cut = paper.FindOverflows(0.5f).ToDictionary(o => o.Element.Key, Sides);
        Assert.Equal((175, 0, 0, 0), cut["left"]);
        Assert.Equal((0, 0, 175, 0), cut["right"]);
        Assert.Equal((0, 175, 0, 0), cut["top"]);
        Assert.Equal((0, 0, 0, 175), cut["bottom"]);
        Assert.Equal(new Rect(800, 125, 800, 175), Find(paper, "right").VisibleBounds);
    }

    [Fact]
    public void Hidden_elements_and_popups_over_a_clip_are_not_reported()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            At(p, "hidden", 900, 0, 50, 50).Visible(false);
            At(p, "clear", 900, 0, 50, 50).Opacity(0);
            using (At(p, "panel", 100, 100, 200, 20).Clip().Enter())
                At(p, "popup", 0, 20, 200, 200).Layer(Layer.Overlay);
        });

        Assert.Empty(paper.FindOverflows(0.5f));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(130)]
    [InlineData(800)]
    public void Scrolled_content_is_reported_only_for_what_scrolling_cannot_reach(float scroll)
    {
        var paper = NewPaper();
        Frame(paper, p => List(p, "list", scroll, () =>
        {
            for (int i = 0; i < 20; i++)
                using (p.Row("row", i).Height(50).Enter())
                    p.Box("cell").Width(i == 7 ? 230 : 100);
        }));

        // Rows run far past the bottom, which scrolling fixes. The one wide cell runs past the right, which it does not.
        PaperOverflow overflow = Assert.Single(paper.FindOverflows(0.5f));
        Assert.Equal("cell", overflow.Element.Key);
        Assert.Equal((0, 0, 30, 0), Sides(overflow));
    }

    [Fact]
    public void Content_cut_off_by_a_card_is_reported_wherever_the_card_is_scrolled_to()
    {
        var paper = NewPaper();
        Frame(paper, p => List(p, "list", 0, () =>
        {
            p.Box("filler").Height(900);
            using (p.Box("card").Height(50).Clip().Enter())
                At(p, "tall", 0, 0, 100, 65);
        }));

        PaperOverflow overflow = Assert.Single(paper.FindOverflows(0.5f));
        Assert.Equal("tall", overflow.Element.Key);
        Assert.Equal((0, 0, 0, 15), Sides(overflow));
        Assert.Equal(0f, overflow.Element.VisibleBounds.Size.Y);
    }

    [Fact]
    public void A_scroll_container_past_the_viewport_is_itself_reported()
    {
        var paper = NewPaper();
        paper.SetResolution(150, 600);
        Frame(paper, p => List(p, "list", 0, () => p.Box("row").Width(40).Height(900)));

        Assert.Contains(paper.FindOverflows(0.5f), o => o.Element.Key == "list" && Sides(o) == (0, 0, 50, 0));
        Assert.DoesNotContain(paper.FindOverflows(0.5f), o => o.Element.Key == "row");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(130)]
    [InlineData(600)]
    public void Content_scrolled_by_a_transform_is_reachable_too(float scroll)
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "list", 0, 0, 200, 300).Clip().OnScroll(_ => { }).Enter())
            using (At(p, "content", 0, 0, 200, 900).Translate(0, -scroll).Enter())
                for (int i = 0; i < 18; i++) At(p, $"row{i}", 0, i * 50, 100, 50);
        });

        Assert.Empty(paper.FindOverflows(0.5f));
    }

    [Fact]
    public void Content_only_a_transform_pushes_past_the_edge_is_reachable()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            // Pages the size of the view, slid sideways by one.
            using (At(p, "pager", 0, 0, 200, 300).Clip().OnScroll(_ => { }).Enter())
            using (At(p, "page", 0, 0, 200, 300).Translate(200, 0).Enter())
                At(p, "button", 0, 0, 50, 50);
        });

        Assert.Empty(paper.FindOverflows(0.5f));
    }

    [Theory]
    [InlineData("raised")]
    [InlineData("clear")]
    [InlineData("hidden")]
    public void A_child_that_is_not_scrolled_content_does_not_make_its_parent_scrollable(string kind)
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            using (At(p, "panel", 0, 0, 200, 100).Clip().OnScroll(_ => { }).Enter())
            {
                ElementBuilder tall = At(p, "tall", 0, 0, 100, 500);
                if (kind == "raised") tall.Layer(Layer.Overlay);
                else if (kind == "clear") tall.Opacity(0);
                else tall.Visible(false);

                using (At(p, "row", 0, 80, 100, 20).Enter())
                    At(p, "label", 0, 0, 100, 35);
            }
        });

        PaperOverflow overflow = Assert.Single(paper.FindOverflows(0.5f));
        Assert.Equal("label", overflow.Element.Key);
        Assert.Equal((0, 0, 0, 15), Sides(overflow));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_raised_child_the_container_still_clips_is_scrolled_content(bool isolated)
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            // Either the container keeps raised layers inside, or it is itself on a layer above the child's.
            using (At(p, "popup", 0, 0, 200, 100).Layer(isolated ? Layer.Base : Layer.Topmost).Enter())
            {
                ElementBuilder list = At(p, "list", 0, 0, 200, 100).Clip().OnScroll(_ => { });
                if (isolated) list.IsolateLayers();
                using (list.Enter())
                    At(p, "content", 0, 0, 100, 500).Layer(Layer.Overlay);
            }
        });

        Assert.Empty(paper.FindOverflows(0.5f));
    }

    [Fact]
    public void Overflows_are_found_with_the_dev_tools_open_and_never_in_them()
    {
        var paper = NewPaper();
        paper.DevTools.Enabled = true;
        paper.DevTools.Font = LoadFont();
        void Tree(Paper p) => At(p, "bar", 750, 0, 100, 40).Text("Hello", paper.DevTools.Font);

        Frame(paper, Tree);
        paper.SetKeyState(PaperKey.F12, true);
        for (int i = 0; i < 3; i++) Frame(paper, Tree);
        Assert.Equal("bar", Assert.Single(paper.FindOverflows(0.5f)).Element.Key);

        // The inspector lists the app from its own snapshot, which must leave the panel out as well.
        ElementHandle tab = PanelElements(paper).First(e => e.Data.Paragraph == "Elements");
        Float2 at = tab.Data.LayoutRect.Center;
        foreach (bool down in new[] { false, true, false, false, false })
        {
            paper.SetPointerState(PaperMouseBtn.Unknown, at.X, at.Y, false, true);
            paper.SetPointerState(PaperMouseBtn.Left, at.X, at.Y, down, false);
            paper.BeginFrame(1f / 60f);
            Tree(paper);
            paper.EndFrame();
        }
        List<string> rows = [.. PanelElements(paper).Where(e => e.Data.Key == "lbl").Select(e => e.Data.Paragraph)];
        Assert.Equal(3, rows.Count);
        Assert.Contains("\"Hello\"", rows[2]);
        Assert.Equal("bar", Assert.Single(paper.FindOverflows(0.5f)).Element.Key);
    }

    [Fact]
    public void Destroying_a_layered_element_removes_it_before_its_slot_can_be_reused()
    {
        var paper = NewPaper();
        Frame(paper, p =>
        {
            At(p, "base", 10, 10, 200, 100);
            At(p, "popup", 10, 10, 200, 100).Layer(Layer.Overlay);
        });

        Assert.Equal("popup", paper.ElementAt(new Float2(30, 30)).Data.Key);
        ElementHandle popup = PanelElements(paper).First(e => e.Data.Key == "popup");
        paper.DestroyElement(popup);

        // Creating a new element reuses the freed index; it must not inherit the destroyed popup's layer.
        ElementHandle fresh = paper.CreateElement(999);
        fresh.Data.Layer = Layer.Overlay;
        Assert.Equal("base", paper.ElementAt(new Float2(30, 30)).Data.Key);
        Assert.Equal(["", "base"], paper.CaptureLayout().Select(e => e.Key));
    }

    private static IEnumerable<ElementHandle> PanelElements(Paper paper)
        => Enumerable.Range(0, paper.ElementCount).Select(i => new ElementHandle(paper, i));

    // A 200 by 300 list at the origin whose content is moved up by the scroll, the way scroll views are built on Paper.
    private static void List(Paper p, string key, float scroll, Action content)
    {
        using (At(p, key, 0, 0, 200, 300).Clip().OnScroll(_ => { }).Enter())
        using (p.Column("content").PositionType(PositionType.SelfDirected).Position(0, -scroll).Width(200).Height(p.Auto).Enter())
            content();
    }

    private static ElementBuilder At(Paper p, string key, float x, float y, float width, float height)
        => p.Box(key).PositionType(PositionType.SelfDirected).Position(x, y).Size(width, height);

    private static PaperElement Find(Paper paper, string key) => paper.CaptureLayout().Single(e => e.Key == key);

    private static (int, int, int, int) Sides(PaperOverflow o)
        => ((int)MathF.Round(o.Left), (int)MathF.Round(o.Top), (int)MathF.Round(o.Right), (int)MathF.Round(o.Bottom));

    private static void Frame(Paper paper, Action<Paper> tree)
    {
        paper.SetPointerAbsent();
        paper.BeginFrame(1f / 60f);
        tree(paper);
        paper.EndFrame();
    }

    private static Paper NewPaper() => new(new NullRenderer(), 800, 600, new FontAtlasSettings());

    private static FontFile LoadFont()
    {
        using Stream? stream = typeof(InspectionTests).Assembly.GetManifestResourceStream("TestFont.ttf");
        Assert.NotNull(stream);
        return new FontFile(stream);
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
