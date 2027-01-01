// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Vector;

namespace Tests;

/// <summary>Which ancestors count as hovered, above all when a pop-up is open from a button.</summary>
public class HoverTests
{
    private static readonly Float2 s_overButton = new(50, 10);
    private static readonly Float2 s_overPanel = new(50, 100);
    private static readonly Float2 s_outside = new(500, 400);

    private readonly Paper _paper = new(new NullRenderer(), 800, 600, new FontAtlasSettings());
    private readonly List<string> _events = [];
    private int _button, _panel, _item;

    [Theory]
    [InlineData(50, 10)]
    [InlineData(50, 100)]
    [InlineData(500, 400)]
    public void An_open_popup_leaves_its_button_unhovered(float x, float y)
    {
        Frame(new Float2(x, y), open: true);

        Assert.False(_paper.IsElementHovered(_button));
        Assert.Equal(PaperCursor.Default, _paper.CurrentCursor);
    }

    [Fact]
    public void Popup_contents_keep_the_popup_hovered()
    {
        Frame(s_overPanel, open: true);

        Assert.True(_paper.IsElementHovered(_item));
        Assert.True(_paper.IsElementHovered(_panel));
    }

    [Fact]
    public void Opening_and_closing_a_popup_leaves_and_enters_the_button()
    {
        Frame(s_overButton, open: false);
        Assert.Equal(PaperCursor.Pointer, _paper.CurrentCursor);
        Assert.Equal(["enter"], _events);

        Frame(s_overButton, open: true);
        Frame(s_overPanel, open: true);
        Frame(s_outside, open: true);
        Assert.Equal(["enter", "leave"], _events);

        Frame(s_overButton, open: false);
        Assert.Equal(["enter", "leave", "enter"], _events);
        Assert.Equal(PaperCursor.Pointer, _paper.CurrentCursor);
    }

    [Theory]
    [InlineData(Layer.Topmost, false)]
    [InlineData(Layer.Base, true)]
    public void A_raised_layer_or_stopping_events_alone_keeps_the_parent_hovered(int layer, bool stopEvents)
    {
        int parent = 0;
        _paper.PointerPos = s_overButton;
        _paper.BeginFrame(1f / 60f);
        using (_paper.Box("parent").Size(100, 20).Cursor(PaperCursor.Pointer).Enter())
        {
            parent = _paper.CurrentParent.Data.ID;
            ElementBuilder child = _paper.Box("child").Size(100, 20).Layer(layer);
            if (stopEvents) child.StopEventPropagation();
        }
        _paper.EndFrame();

        Assert.NotEqual(parent, _paper.HoveredElementId);
        Assert.True(_paper.IsElementHovered(parent));
        Assert.Equal(PaperCursor.Pointer, _paper.CurrentCursor);
    }

    // A button and its pop-up, built the way drop-downs are: a backdrop and a hooked panel, both inside the button.
    private void Frame(Float2 pointer, bool open)
    {
        _paper.PointerPos = pointer;
        _paper.BeginFrame(1f / 60f);
        using (_paper.Box("button").Size(100, 20).Cursor(PaperCursor.Pointer)
            .OnEnter(_ => _events.Add("enter")).OnLeave(_ => _events.Add("leave")).Enter())
        {
            _button = _paper.CurrentParent.Data.ID;
            if (open)
            {
                _paper.Box("backdrop").PositionType(PositionType.SelfDirected).Position(-9999, -9999).Size(99999, 99999)
                    .Layer(Layer.Overlay).StopEventPropagation();
                using (_paper.Box("panel").PositionType(PositionType.SelfDirected).Position(0, 24).Size(200, 200)
                    .HookToParent().Layer(Layer.Topmost).StopEventPropagation().Enter())
                {
                    _panel = _paper.CurrentParent.Data.ID;
                    _item = _paper.Box("item").Size(200, 200).Handle.Data.ID;
                }
            }
        }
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
