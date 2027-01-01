// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

using Prowl.PaperUI;
using Prowl.PaperUI.Events;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

/// <summary>
/// Building and drawing a frame should not allocate once the UI has settled, so a long-running UI
/// doesn't keep the garbage collector busy.
/// </summary>
public class AllocationTests
{
    private static readonly string[] s_labels = Enumerable.Range(0, 20).Select(i => "Item " + i).ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Steady_state_frames_do_not_allocate(bool inspectedBefore)
    {
        var paper = NewPaper();
        FontFile font = LoadFont();
        paper.CreateStyleFamily("row")
            .Base(new StyleTemplate().Height(20).BackgroundColor(Color.Gray).Transition(GuiProp.BackgroundColor, 0.1f))
            .Hovered(new StyleTemplate().BackgroundColor(Color.LightGray))
            .Register();

        // The scene repeats every Cycle frames: hover moves on and off the first rows, and the width
        // changes, so hover, transitions and relayout all run while measuring.
        const int Cycle = 20;
        int frame = 0;
        void Tree()
        {
            using (paper.Column("root").Width(300 + frame % 5).BackgroundColor(Color.DarkGray).Enter())
            {
                for (int i = 0; i < s_labels.Length; i++)
                {
                    using (paper.Row("row", i)
                        .Style("row")
                        .Rounded(4)
                        .BoxShadow(0, (frame / 10) % 2 * 4, 4, 0, Color.Black)
                        .Transition(GuiProp.BoxShadow, 0.1f)
                        .OnClick(i, static (index, e) => { })
                        .Enter())
                    {
                        paper.AnimateBool((frame / 10) % 2 == 0, 0.1f);
                        paper.Box("label").Text(s_labels[i], font).TextColor(Color.White);
                    }
                }
            }
        }

        void Frame()
        {
            if ((frame / 10) % 2 == 0) paper.SetPointerPosition(20, 10 + frame % 10);
            else paper.SetPointerAbsent();
            paper.BeginFrame(1f / 60f);
            Tree();
            paper.EndFrame();
            frame++;
        }

        for (int i = 0; i < 20 * Cycle; i++) Frame();

        // Inspecting a frame allocates its result, but must leave nothing behind that later frames pay for.
        if (inspectedBefore) Assert.NotEmpty(paper.FindOverflows(-1f));

        // The runtime can allocate now and then on its own, for example while tiered compilation
        // re-optimizes a method, so each frame of the cycle only has to come out clean once. Taking
        // the minimum per position in the cycle, rather than over every frame, still catches a kind
        // of frame (such as the one where hover starts) that allocates every time.
        long[] minimum = new long[Cycle];
        Array.Fill(minimum, long.MaxValue);
        for (int i = 0; i < 10 * Cycle; i++)
        {
            int position = frame % Cycle;
            long before = GC.GetAllocatedBytesForCurrentThread();
            Frame();
            minimum[position] = Math.Min(minimum[position], GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.True(minimum.All(bytes => bytes == 0), $"Fewest bytes allocated at each frame of the cycle: {string.Join(", ", minimum)}.");
    }

    [Fact]
    public void A_closed_screens_callbacks_are_collectible_after_the_next_frame()
    {
        var paper = NewPaper();
        Dictionary<string, WeakReference> targets = DrawScreen(paper);

        paper.BeginFrame(1f / 60f);
        paper.EndFrame();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.Empty(targets.Where(target => target.Value.IsAlive).Select(target => target.Key));
        GC.KeepAlive(paper);
    }

    // Not inlined, since the test method's own locals would keep the targets alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, WeakReference> DrawScreen(Paper paper)
    {
        var targets = new Dictionary<string, WeakReference>();
        CallbackTarget Target(string name)
        {
            var target = new CallbackTarget();
            targets[name] = new WeakReference(target);
            return target;
        }

        paper.BeginFrame(1f / 60f);
        paper.Box("click").OnClick(Target("OnClick").Click);
        // BeginFrame already releases a stateful handler, the others are released by the cleanup in EndFrame.
        paper.Box("state").OnClick(Target("OnClick state"), static (state, e) => { });
        paper.Box("postLayout").OnPostLayout(Target("OnPostLayout").PostLayout);
        paper.Box("sizer").ContentSizer(Target("ContentSizer").Size);
        using (paper.Box("draw").Size(10).Enter())
        {
            paper.Draw(Target("Draw").Draw);
            paper.DrawForeground(Target("DrawForeground").Draw);
        }
        paper.EndFrame();
        return targets;
    }

    // One object per callback, since lambdas in one method would share a closure and all leak together.
    private sealed class CallbackTarget
    {
        public void Click(ClickEvent e) { }
        public void PostLayout(ElementHandle handle, Rect rect) { }
        public (float, float)? Size(float? width, float? height) => (10, 10);
        public void Draw(Canvas canvas, Rect rect) { }
    }

    [Fact]
    public void Emptying_the_slots_of_destroyed_elements_does_not_allocate()
    {
        var paper = NewPaper();
        void Build(int count)
        {
            paper.BeginFrame(1f / 60f);
            for (int i = 0; i < count; i++)
                using (paper.Box("box", i).Size(10).Enter())
                    paper.Draw(static (canvas, rect) => { });
        }

        // The runtime can allocate now and then on its own, so one clean round is enough.
        long minimum = long.MaxValue;
        for (int round = 0; round < 50 && minimum > 0; round++)
        {
            Build(50);
            paper.EndFrame();
            for (int i = 20; i < 50; i++)
                paper.DestroyElement(new ElementHandle(paper, i));

            Build(5);
            long before = GC.GetAllocatedBytesForCurrentThread();
            paper.EndFrame();
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);
    }

    [Fact]
    public void A_stateful_handler_receives_the_state_of_the_frame_it_was_registered_in()
    {
        var paper = NewPaper();
        int clicked = -1;
        void Frame(int state, bool down)
        {
            paper.SetPointerState(PaperMouseBtn.Unknown, 50, 50, false, true);
            paper.SetPointerState(PaperMouseBtn.Left, 50, 50, down, false);
            paper.BeginFrame(1f / 60f);
            paper.Box("target").Size(100).OnClick(state, (s, e) => clicked = s);
            paper.EndFrame();
        }

        Frame(1, down: false);
        Frame(2, down: true);
        Frame(3, down: false);

        Assert.Equal(3, clicked);
    }

    [Fact]
    public void Element_storage_converts_and_replaces_values()
    {
        var paper = NewPaper();

        paper.SetRootStorage("value", 5);
        paper.SetRootStorage("value", 6);
        Assert.Equal(6, paper.GetRootStorage<int>("value"));
        Assert.Equal(6, paper.GetRootStorage<object>("value"));
        Assert.Equal(6, paper.GetRootStorage<int?>("value"));

        paper.SetRootStorage<object>("value", "text");
        Assert.Equal("text", paper.GetRootStorage<string>("value"));

        paper.SetRootStorage("value", 1.5f);
        Assert.Equal(1.5f, paper.GetRootStorage<float>("value"));
        Assert.Equal(0, paper.GetRootStorage<int>("missing"));

        // A caller's own StrongBox comes back as the box, not its contents.
        var callerBox = new System.Runtime.CompilerServices.StrongBox<int>(9);
        paper.SetRootStorage("box", callerBox);
        Assert.Same(callerBox, paper.GetRootStorage<System.Runtime.CompilerServices.StrongBox<int>>("box"));
        Assert.Same(callerBox, paper.GetRootStorage<object>("box"));
    }

    [Fact]
    public void Style_values_compare_by_their_fields()
    {
        Assert.Equal(new BoxShadow(1, 2, 3, 4, System.Drawing.Color.Red), new BoxShadow(1, 2, 3, 4, System.Drawing.Color.Red));
        Assert.True(new BoxShadow(1, 2, 3, 4, System.Drawing.Color.Red) != new BoxShadow(1, 2, 3, 5, System.Drawing.Color.Red));
        Assert.True(Prowl.PaperUI.Gradient.Linear(0, 0, 1, 1, System.Drawing.Color.Red, System.Drawing.Color.Blue) == Prowl.PaperUI.Gradient.Linear(0, 0, 1, 1, System.Drawing.Color.Red, System.Drawing.Color.Blue));
        Assert.True(Prowl.PaperUI.Gradient.Linear(0, 0, 1, 1, System.Drawing.Color.Red, System.Drawing.Color.Blue) != Prowl.PaperUI.Gradient.Radial(0, 0, 1, 1, System.Drawing.Color.Red, System.Drawing.Color.Blue));
        Assert.True(new TextOutline(Color.Red, 1) == new TextOutline(Color.Red, 1));
        Assert.True(new TextShadow(Color.Red, 1, 2, 3) != new TextShadow(Color.Red, 1, 2, 4));
    }

    private static Paper NewPaper() => new(new NullRenderer(), 800, 600, new FontAtlasSettings());

    private static FontFile LoadFont()
    {
        using Stream stream = typeof(AllocationTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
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
