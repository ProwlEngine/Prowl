using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

// Origami's frame state is global, so these run apart from the other widget tests.
[CollectionDefinition(nameof(PopupStateTests), DisableParallelization = true)]
public class PopupStateCollection;

[Collection(nameof(PopupStateTests))]
public sealed class PopupStateTests : IDisposable
{
    private readonly Harness _ui = new();

    public void Dispose()
    {
        Modal.PopAll();
        _ui.Dispose();
    }

    private static CustomDrawModal Empty() => new((_, _, _) => { });

    private static void Dropdown(Paper paper, string id) => Origami.Dropdown(paper, id, 0, _ => { }, ["A", "B", "C"]).Width(120).Show();

    [Fact]
    public void PopAll_ModalPushedFromDismissalStaysOpen()
    {
        CustomDrawModal follow = Empty();
        var first = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => Modal.Push(follow) };
        Modal.Push(first);

        Modal.PopAll();

        Assert.False(Modal.Contains(first));
        Assert.True(Modal.Contains(follow));
    }

    [Fact]
    public void PopAll_DismissalThatThrowsStillDismissesTheRest()
    {
        var dismissed = new List<string>();
        var a = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => dismissed.Add("a") };
        var b = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => throw new InvalidOperationException("b") };
        Modal.Push(a);
        Modal.Push(b);

        Assert.Throws<AggregateException>(Modal.PopAll);

        Assert.Equal(["a"], dismissed);
        Assert.Equal(0, Modal.Count);
    }

    [Fact]
    public void IsPopupOpen_FollowsAnOpenDropdown()
    {
        void Panel(Paper p) => Dropdown(p, "dd");
        _ui.Frame(Panel);
        _ui.Frame(Panel);
        Assert.False(Origami.IsPopupOpen);

        _ui.Click(new Float2(10, 10), Panel);
        _ui.Frame(Panel);
        Assert.True(Origami.IsPopupOpen);

        _ui.PressEscape(Panel);
        Assert.False(Origami.IsPopupOpen);
    }

    [Fact]
    public void Escape_ClosesDropdownInModalButNotTheModal()
    {
        var modal = new CustomDrawModal((p, _, _) => Dropdown(p, "mdd"));
        Modal.Push(modal);

        _ui.Frame(null);
        _ui.Frame(null);
        _ui.Click(new Float2(10, 10), null);
        Assert.True(Modal.HasOpenPopup(modal));

        _ui.PressEscape(null);
        Assert.True(Modal.Contains(modal));
        _ui.Frame(null);
        _ui.Frame(null);
        Assert.False(Modal.HasOpenPopup(modal));

        _ui.PressEscape(null);
        Assert.False(Modal.Contains(modal));
    }

    [Fact]
    public void HasOpenPopup_IgnoresDropdownOutsideTheModal()
    {
        void Panel(Paper p) => Dropdown(p, "pdd");
        _ui.Frame(Panel);
        _ui.Frame(Panel);
        _ui.Click(new Float2(10, 10), Panel);
        Assert.True(Origami.IsPopupOpen);

        CustomDrawModal modal = Empty();
        Modal.Push(modal);
        _ui.Frame(Panel);
        _ui.Frame(Panel);

        Assert.True(Origami.IsPopupOpen);
        Assert.False(Modal.HasOpenPopup(modal));
    }

    [Fact]
    public void Escape_ModalPushedWhileTopClosesOnEscapeStaysOpen()
    {
        CustomDrawModal next = Empty();
        CustomDrawModal? first = null;
        first = new CustomDrawModal((p, _, _) =>
        {
            if (!p.IsKeyPressed(PaperKey.Escape)) return;
            Modal.Remove(first!);
            Modal.Push(next);
        }) { CloseOnEscape = false };
        Modal.Push(first);

        _ui.Frame(null);
        _ui.PressEscape(null);

        Assert.False(Modal.Contains(first));
        Assert.True(Modal.Contains(next));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Draw_AModalMovingInTheStackDoesNotSkipTheOnesAbove(bool pushAgain)
    {
        int bottomDraws = 0, middleDraws = 0, topDraws = 0;
        CustomDrawModal? bottom = null;
        bottom = new CustomDrawModal((_, _, _) =>
        {
            if (bottomDraws++ > 0) return;
            Modal.Remove(bottom!);
            if (pushAgain) Modal.Push(bottom!);
        });
        Modal.Push(bottom);
        Modal.Push(new CustomDrawModal((_, _, _) => middleDraws++));
        Modal.Push(new CustomDrawModal((_, _, _) => topDraws++));

        _ui.Frame(null);

        Assert.Equal((1, 1, 1), (bottomDraws, middleDraws, topDraws));
        Assert.Equal(pushAgain, Modal.Contains(bottom));
    }

    [Fact]
    public void Draw_BackdropModalStaysOpenWhenOneBelowCloses()
    {
        CustomDrawModal below = Empty();
        var menu = new CustomDrawModal((_, _, _) => { }) { CloseOnBackdrop = true };
        Modal.Push(below);
        Modal.Push(menu);

        _ui.Frame(null);
        _ui.Frame(null);
        _ui.Frame(null);
        Modal.Remove(below);
        _ui.Frame(null);
        _ui.Frame(null);

        Assert.True(Modal.Contains(menu));
    }

    [Fact]
    public void Dialog_EnterPressesThePrimaryButton()
    {
        var pressed = new List<string>();
        DialogModal dialog = Origami.Dialog("Title", _ => { });
        dialog.Button("Cancel", () => pressed.Add("cancel"));
        dialog.Button("OK", () => pressed.Add("ok"), OrigamiVariant.Primary);

        _ui.Frame(null);
        _ui.PressEnter(null);

        Assert.Equal(["ok"], pressed);
    }

    [Fact]
    public void Dialog_EnterThatOpensItDoesNotPressThePrimaryButton()
    {
        bool pressed = false;
        void Opener(Paper p)
        {
            if (p.IsKeyPressed(PaperKey.Enter) && !Modal.IsOpen)
                Origami.Dialog("Title", _ => { }).Button("OK", () => pressed = true, OrigamiVariant.Primary);
        }

        _ui.Frame(Opener);
        _ui.PressEnter(Opener);

        Assert.True(Modal.IsOpen);
        Assert.False(pressed);
    }

    [Fact]
    public void Dialog_KeepsTheFocusItsContentSets()
    {
        int fieldId = 0;
        bool pressed = false;
        Origami.Dialog("Title", p =>
        {
            ElementHandle field = p.Box("field").Width(50).Height(20).Handle;
            if (fieldId != 0) return;
            fieldId = field.Data.ID;
            p.SetFocus(field);
        }).Button("OK", () => pressed = true, OrigamiVariant.Primary);

        _ui.Frame(null);
        _ui.Frame(null);

        Assert.NotEqual(0, fieldId);
        Assert.Equal(fieldId, _ui.Paper.FocusedElementId);
        _ui.PressEnter(null);
        Assert.False(pressed);
    }

    private sealed class Harness : IDisposable
    {
        private readonly Stream _stream;
        private readonly IDisposable _theme;
        private readonly Paper _paper;

        public Harness()
        {
            _stream = typeof(PopupStateTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
            var theme = OrigamiTheme.CreateDefaults();
            theme.Font = new FontFile(_stream);
            _theme = Origami.PushTheme(theme);
            _paper = new Paper(new NullRenderer(), 800, 600, new FontAtlasSettings());
            _paper.PointerPos = new Float2(-100, -100);
        }

        public void Frame(Action<Paper>? draw)
        {
            _paper.BeginFrame(0.125f);
            Origami.BeginFrame(_paper, 0.125f);
            draw?.Invoke(_paper);
            Origami.EndFrame(_paper);
            _paper.EndFrame();
        }

        public void Click(Float2 pos, Action<Paper>? draw)
        {
            _paper.PointerPos = pos;
            Frame(draw);
            _paper.SetPointerState(PaperMouseBtn.Left, (int)pos.X, (int)pos.Y, true, false);
            Frame(draw);
            _paper.SetPointerState(PaperMouseBtn.Left, (int)pos.X, (int)pos.Y, false, false);
            Frame(draw);
            Frame(draw);
            _paper.PointerPos = new Float2(-100, -100);
        }

        public Paper Paper => _paper;

        public void PressEnter(Action<Paper>? draw)
        {
            _paper.SetKeyState(PaperKey.Enter, true);
            Frame(draw);
            _paper.SetKeyState(PaperKey.Enter, false);
            Frame(draw);
        }

        public void PressEscape(Action<Paper>? draw)
        {
            _paper.SetKeyState(PaperKey.Escape, true);
            Frame(draw);
            _paper.SetKeyState(PaperKey.Escape, false);
            Frame(draw);
        }

        public void Dispose()
        {
            _theme.Dispose();
            _stream.Dispose();
        }
    }

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint w, uint h) => new Int2((int)w, (int)h);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> calls) { }
    }
}
