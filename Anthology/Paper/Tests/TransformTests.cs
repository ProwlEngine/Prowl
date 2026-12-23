// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Tests;

/// <summary>
/// Element transforms, and the hit testing that reads them. Transforms are resolved once per frame
/// and cached, with an identity flag carrying the common case, so what matters is that the cached
/// value composes down the tree the same way accumulating it at each step did, and that the flag is
/// only set when there really is nothing to apply.
/// </summary>
public class TransformTests
{
    [Fact]
    public void An_untransformed_tree_hit_tests_by_position()
    {
        var paper = NewPaper();

        Assert.Equal("target", HoveredAt(paper, 150, 50, Trees.TwoBoxes));
        Assert.Equal("other", HoveredAt(paper, 50, 50, Trees.TwoBoxes));
    }

    /// <summary>A translated element is hit where it was moved to, not where it was laid out.</summary>
    [Fact]
    public void A_translated_element_is_hit_at_its_moved_position()
    {
        var paper = NewPaper();

        // "target" is laid out at x 100..200 and pushed 200px right, so it now covers 300..400.
        Assert.Equal("target", HoveredAt(paper, 350, 50, Trees.TranslatedTarget));
        Assert.NotEqual("target", HoveredAt(paper, 150, 50, Trees.TranslatedTarget));
    }

    /// <summary>
    /// A transform on a parent has to reach its children too. This is the case the cached world
    /// transform exists for, and the one a stale or unpropagated cache would get wrong.
    /// </summary>
    [Fact]
    public void A_transform_on_a_parent_moves_its_children()
    {
        var paper = NewPaper();

        Assert.Equal("child", HoveredAt(paper, 350, 50, Trees.TranslatedParent));
        Assert.NotEqual("child", HoveredAt(paper, 150, 50, Trees.TranslatedParent));
    }

    /// <summary>Transforms compose down the tree rather than replacing one another.</summary>
    [Fact]
    public void Nested_transforms_compose()
    {
        var paper = NewPaper();

        // Laid out at 0..100, moved +100 by its parent and +100 again by the one above that, so it
        // ends up covering 200..300. A transform that replaced rather than composed would leave it
        // at 100..200.
        Assert.Equal("child", HoveredAt(paper, 250, 50, Trees.NestedTranslations));
        Assert.NotEqual("child", HoveredAt(paper, 150, 50, Trees.NestedTranslations));
    }

    /// <summary>A child's scale applies inside its parent's translation, so it does not scale the translation.</summary>
    [Fact]
    public void A_scaled_child_of_a_translated_parent_is_hit_where_it_is_drawn()
    {
        // The child doubles to 200 by 200, then moves by (100, 50). The opposite order puts it at 200..400, 100..300.
        AssertChildPlacement(new Rect(100, 50, 300, 250), hit: new Float2(120, 70), miss: new Float2(350, 280),
            (p, draw) =>
            {
                using (Row(p, "parent").Width(200).Height(200).Translate(100, 50).Enter())
                using (Box(p, "child").Width(100).Height(100).TransformOrigin(0, 0).Scale(2, 2).Enter())
                    p.Draw(draw);
            });
    }

    /// <summary>A child's translation follows its parent's rotated axes.</summary>
    [Fact]
    public void A_translated_child_of_a_rotated_parent_is_hit_where_it_is_drawn()
    {
        // A quarter turn about (100, 100) maps (x, y) to (200 - y, x), so moving right moves the child
        // down the screen. The opposite order puts it at 250..300, 0..50.
        AssertChildPlacement(new Rect(150, 100, 200, 150), hit: new Float2(175, 125), miss: new Float2(275, 25),
            (p, draw) =>
            {
                using (Row(p, "parent").Width(200).Height(200).TransformOrigin(0.5f, 0.5f).Rotate(90).Enter())
                using (Box(p, "child").Width(50).Height(50).Translate(100, 0).Enter())
                    p.Draw(draw);
            });
    }

    /// <summary>Checks that the canvas transform, screen rect and hit test all put "child" at the same place.</summary>
    private static void AssertChildPlacement(Rect expected, Float2 hit, Float2 miss, Action<Paper, Action<Canvas, Rect>> tree)
    {
        var paper = NewPaper();
        Transform2D? drawn = null;
        Run(paper, p => tree(p, (canvas, _) => drawn = canvas.GetTransform()));

        Assert.True(drawn.HasValue, "the child was not drawn");
        ref var child = ref Data(paper, "child");
        Float2 a = drawn.Value.TransformPoint(child.LayoutRect.Min);
        Float2 b = drawn.Value.TransformPoint(child.LayoutRect.Max);
        AssertRect(expected, new Rect(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Max(a.X, b.X), MathF.Max(a.Y, b.Y)));

        AssertRect(expected, Paper.ScreenRectOf(paper.FindElementHandleByID(Ids["child"])));
        Assert.True(paper.HitsElement(hit));
        Assert.False(paper.HitsElement(miss));
    }

    private static void AssertRect(Rect expected, Rect actual)
    {
        Assert.Equal(expected.Min.X, actual.Min.X, 0.01f);
        Assert.Equal(expected.Min.Y, actual.Min.Y, 0.01f);
        Assert.Equal(expected.Max.X, actual.Max.X, 0.01f);
        Assert.Equal(expected.Max.Y, actual.Max.Y, 0.01f);
    }

    /// <summary>Scaling about the origin moves the far edge, so a point outside the box falls in.</summary>
    [Fact]
    public void A_scaled_element_is_hit_over_its_scaled_area()
    {
        var paper = NewPaper();

        Assert.Equal("target", HoveredAt(paper, 250, 50, Trees.ScaledTarget));
        Assert.NotEqual("target", HoveredAt(paper, 450, 50, Trees.ScaledTarget));
    }

    /// <summary>
    /// The flag that lets every walk skip the matrix. It has to be false for an element under a
    /// transformed ancestor even though that element declares nothing itself, or hit testing would
    /// use the pointer unmoved and miss.
    /// </summary>
    [Fact]
    public void The_identity_flag_accounts_for_ancestors()
    {
        var paper = NewPaper();
        Run(paper, Trees.TranslatedParent);

        Assert.True(Data(paper, "plain")._isIdentityTransform);
        Assert.True(Data(paper, "plain")._isIdentityWorldTransform);

        // Declares the transform: not identity locally, and not in the world either.
        Assert.False(Data(paper, "moved")._isIdentityTransform);
        Assert.False(Data(paper, "moved")._isIdentityWorldTransform);

        // Declares nothing itself, but inherits one: identity locally, not in the world.
        Assert.True(Data(paper, "child")._isIdentityTransform);
        Assert.False(Data(paper, "child")._isIdentityWorldTransform);
    }

    /// <summary>The cached inverse has to actually undo the cached transform.</summary>
    [Fact]
    public void The_cached_inverse_undoes_the_cached_transform()
    {
        var paper = NewPaper();
        Run(paper, Trees.NestedTranslations);

        ref var child = ref Data(paper, "child");
        var point = new Float2(123f, 45f);
        Float2 roundTrip = child._worldInverse.TransformPoint(child._worldTransform.TransformPoint(point));

        Assert.Equal(point.X, roundTrip.X, 3);
        Assert.Equal(point.Y, roundTrip.Y, 3);
    }

    /// <summary>
    /// An event on a transformed element reports the pointer in the element's own space. Hit testing
    /// already undid the transform; without this the event would hand a slider or a text caret the
    /// screen position, and anything scaled would answer as if it were not.
    /// </summary>
    [Fact]
    public void An_event_on_a_scaled_element_reports_the_pointer_in_its_own_space()
    {
        var paper = NewPaper();
        Run(paper, Trees.ScaledTarget);

        // "target" is 100 wide, scaled 3x from its left edge, so screen x 150 is its own x 50.
        var handle = paper.FindElementHandleByID(Ids["target"]);
        var e = new Prowl.PaperUI.Events.ElementEvent(handle, handle.Data.LayoutRect, new Float2(150f, 50f));

        Assert.Equal(50f, e.LocalPosition.X, 3);
        Assert.Equal(0.5f, e.NormalizedPosition.X, 3);
        Assert.Equal(150f, e.PointerPosition.X, 3);
    }

    [Fact]
    public void A_drag_across_a_scaled_parent_reports_its_distance_in_the_childs_units()
    {
        var paper = NewPaper();
        Run(paper, Trees.ScaledParent);

        var handle = paper.FindElementHandleByID(Ids["child"]);
        var drag = new Prowl.PaperUI.Events.DragEvent(handle, handle.Data.LayoutRect, new Float2(60f, 20f),
            new Float2(30f, 20f), new Float2(30f, 0f), new Float2(30f, 0f), Prowl.PaperUI.Events.DragPhase.Dragging);

        // The parent scales by 2, so 30 screen pixels are 15 of the child's own.
        Assert.Equal(15f, drag.Delta.X, 3);
        Assert.Equal(15f, drag.TotalDelta.X, 3);
        Assert.Equal(15f, drag.StartPosition.X, 3);
        Assert.Equal(30f, drag.ScreenDelta.X, 3);
    }

    [Fact]
    public void An_untransformed_event_is_left_alone()
    {
        var paper = NewPaper();
        Run(paper, Trees.TwoBoxes);

        var handle = paper.FindElementHandleByID(Ids["target"]);
        var e = new Prowl.PaperUI.Events.ElementEvent(handle, handle.Data.LayoutRect, new Float2(150f, 50f));

        Assert.Equal(150f, e.LocalPosition.X, 3);
        Assert.Equal(50f, e.RelativePosition.X, 3);
    }

    private static Paper NewPaper() => new(new NullRenderer(), 800, 600, new FontAtlasSettings());

    private static void Run(Paper paper, Action<Paper> tree)
    {
        paper.BeginFrame(1f / 60f);
        tree(paper);
        paper.EndFrame();
    }

    private static ref Prowl.PaperUI.LayoutEngine.ElementData Data(Paper paper, string name)
    {
        var handle = paper.FindElementHandleByID(Ids[name]);
        Assert.True(handle.IsValid, $"no element named {name}");
        return ref handle.Data;
    }

    /// <summary>Runs a frame with the pointer at a position and reports which element it landed on.</summary>
    private static string HoveredAt(Paper paper, float x, float y, Action<Paper> tree)
    {
        // Interaction reads the pointer during EndFrame, and hover is resolved from the tree built
        // in the same frame, so one frame per query is enough. HoveredElementId is the topmost hit,
        // where IsElementHovered would also be true for every container along the way.
        paper.SetPointerPosition(x, y);
        Run(paper, tree);

        foreach ((string name, int id) in Ids)
            if (id == paper.HoveredElementId)
                return name;

        return "none";
    }

    private static readonly Dictionary<string, int> Ids = new();

    private static ElementBuilder Box(Paper p, string name)
    {
        var b = p.Box(name);
        Ids[name] = b.Handle.Data.ID;
        return b;
    }

    private static ElementBuilder Row(Paper p, string name)
    {
        var b = p.Row(name);
        Ids[name] = b.Handle.Data.ID;
        return b;
    }

    /// <summary>Image rotation is in degrees: a quarter turn swaps a 100 by 50 image's extents about its centre.</summary>
    [Fact]
    public void An_image_rotates_by_degrees()
    {
        var renderer = new ImageBoundsRenderer();
        var paper = new Paper(renderer, 800, 600, new FontAtlasSettings());
        paper.BeginFrame(0.016f);
        paper.Box("image").PositionType(PositionType.SelfDirected).Width(100).Height(50).Image(renderer.Texture, rotation: 90f);
        paper.EndFrame();

        // The antialiasing fringe adds half a pixel on every side.
        Assert.Equal(25f, renderer.Min.X, 1f);
        Assert.Equal(75f, renderer.Max.X, 1f);
        Assert.Equal(-25f, renderer.Min.Y, 1f);
        Assert.Equal(75f, renderer.Max.Y, 1f);
    }

    /// <summary>Records the bounds of every vertex drawn with <see cref="Texture"/>.</summary>
    private sealed class ImageBoundsRenderer : ICanvasRenderer
    {
        public readonly object Texture = new Int2(4, 4);
        public Float2 Min = new(float.MaxValue, float.MaxValue), Max = new(float.MinValue, float.MinValue);

        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }

        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls)
        {
            int start = 0;
            foreach (DrawCall call in drawCalls)
            {
                if (ReferenceEquals(call.Texture, Texture))
                {
                    for (int i = start; i < start + call.ElementCount; i++)
                    {
                        Float2 position = canvas.Vertices[(int)canvas.Indices[i]].Position;
                        Min = new Float2(MathF.Min(Min.X, position.X), MathF.Min(Min.Y, position.Y));
                        Max = new Float2(MathF.Max(Max.X, position.X), MathF.Max(Max.Y, position.Y));
                    }
                }
                start += call.ElementCount;
            }
        }
    }

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint width, uint height) => new Int2((int)width, (int)height);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> drawCalls) { }
    }

    private static class Trees
    {
        public static void TwoBoxes(Paper p)
        {
            using (Row(p, "bar").Height(100).Enter())
            {
                Box(p, "other").Width(100).Height(100);
                Box(p, "target").Width(100).Height(100);
            }
        }

        public static void TranslatedTarget(Paper p)
        {
            using (Row(p, "bar").Height(100).Enter())
            {
                Box(p, "other").Width(100).Height(100);
                Box(p, "target").Width(100).Height(100).Translate(200, 0);
            }
        }

        public static void TranslatedParent(Paper p)
        {
            using (Row(p, "bar").Height(100).Enter())
            {
                Box(p, "plain").Width(100).Height(100);
                using (Row(p, "moved").Width(100).Height(100).Translate(200, 0).Enter())
                    Box(p, "child").Width(100).Height(100);
            }
        }

        public static void NestedTranslations(Paper p)
        {
            using (Row(p, "outer").Height(100).Translate(100, 0).Enter())
            using (Row(p, "inner").Width(100).Height(100).Translate(100, 0).Enter())
                Box(p, "child").Width(100).Height(100);
        }

        public static void ScaledParent(Paper p)
        {
            using (Row(p, "scaled").Width(200).Height(100).TransformOrigin(0, 0).Scale(2, 2).Enter())
                Box(p, "child").Width(100).Height(50);
        }

        public static void ScaledTarget(Paper p)
        {
            using (Row(p, "bar").Height(100).Enter())
                Box(p, "target").Width(100).Height(100).TransformOrigin(0, 0).Scale(3, 1);
        }
    }
}
