using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

// Origami's frame state is global, so these run apart from the other widget tests.
[CollectionDefinition(nameof(PopupStateTests), DisableParallelization = true)]
public class PopupStateCollection;

[Collection(nameof(PopupStateTests))]
public class PopupStateTests
{
    [Fact]
    public void PopAll_DismissesEveryModal()
    {
        var dismissed = new List<string>();
        var a = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => dismissed.Add("a") };
        var b = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => dismissed.Add("b") };
        Modal.Push(a);
        Modal.Push(b);

        Modal.PopAll();

        Assert.False(Modal.Contains(a));
        Assert.False(Modal.Contains(b));
        Assert.Equal(["b", "a"], dismissed);
    }

    [Fact]
    public void PopAll_ModalPushedFromDismissalStaysOpen()
    {
        var follow = new CustomDrawModal((_, _, _) => { });
        var first = new CustomDrawModal((_, _, _) => { }) { OnDismissed = _ => Modal.Push(follow) };
        Modal.Push(first);

        Modal.PopAll();

        Assert.False(Modal.Contains(first));
        Assert.True(Modal.Contains(follow));
        Modal.Remove(follow);
    }

    [Fact]
    public void IsPopupOpen_FollowsAnOpenDropdown()
    {
        using var stream = typeof(PopupStateTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
        var theme = OrigamiTheme.CreateDefaults();
        theme.Font = new FontFile(stream);
        using IDisposable scope = Origami.PushTheme(theme);
        var paper = new Paper(new NullRenderer(), 800, 600, new FontAtlasSettings());
        paper.PointerPos = new Float2(-100, -100);

        int value = 0;
        void Frame()
        {
            paper.BeginFrame(0.125f);
            Origami.BeginFrame(paper, 0.125f);
            Origami.Dropdown(paper, "dd", value, v => value = v, ["A", "B", "C"]).Width(120).Show();
            Origami.EndFrame(paper);
            paper.EndFrame();
        }
        void Click(Float2 pos)
        {
            paper.PointerPos = pos;
            Frame();
            paper.SetPointerState(PaperMouseBtn.Left, (int)pos.X, (int)pos.Y, true, false);
            Frame();
            paper.SetPointerState(PaperMouseBtn.Left, (int)pos.X, (int)pos.Y, false, false);
            Frame();
            Frame();
        }

        Frame();
        Frame();
        Assert.False(Origami.IsPopupOpen);

        Click(new Float2(10, 10));
        Assert.True(Origami.IsPopupOpen);

        paper.PointerPos = new Float2(-100, -100);
        Frame();
        Assert.True(Origami.IsPopupOpen);

        paper.SetKeyState(PaperKey.Escape, true);
        Frame();
        paper.SetKeyState(PaperKey.Escape, false);
        Assert.False(Origami.IsPopupOpen);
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
    public void Draw_ModalRemovingItselfDoesNotSkipTheOneAbove()
    {
        using var ui = new Harness();
        CustomDrawModal? below = null;
        below = new CustomDrawModal((_, _, _) => Modal.Remove(below!));
        int aboveDraws = 0;
        var above = new CustomDrawModal((_, _, _) => aboveDraws++);
        Modal.Push(below);
        Modal.Push(above);

        ui.Frame(null);

        Assert.False(Modal.Contains(below));
        Assert.Equal(1, aboveDraws);
        Modal.Remove(above);
    }

    [Fact]
    public void Escape_ClosesDropdownInModalButNotTheModal()
    {
        using var ui = new Harness();
        int value = 0;
        var modal = new CustomDrawModal((p, _, _) =>
            Origami.Dropdown(p, "mdd", value, v => value = v, ["A", "B", "C"]).Width(120).Show());
        Modal.Push(modal);

        ui.Frame(null);
        ui.Frame(null);
        ui.Click(new Float2(10, 10), null);
        Assert.True(Modal.HasOpenPopup(modal));

        ui.PressEscape(null);
        Assert.True(Modal.Contains(modal));
        ui.Frame(null);
        ui.Frame(null);
        Assert.False(Modal.HasOpenPopup(modal));

        ui.PressEscape(null);
        Assert.False(Modal.Contains(modal));
    }

    [Fact]
    public void HasOpenPopup_IgnoresDropdownOutsideTheModal()
    {
        using var ui = new Harness();
        int value = 0;
        void Panel(Paper p) => Origami.Dropdown(p, "pdd", value, v => value = v, ["A", "B", "C"]).Width(120).Show();

        ui.Frame(Panel);
        ui.Frame(Panel);
        ui.Click(new Float2(10, 10), Panel);
        Assert.True(Origami.IsPopupOpen);

        var modal = new CustomDrawModal((_, _, _) => { });
        Modal.Push(modal);
        ui.Frame(Panel);
        ui.Frame(Panel);

        Assert.True(Origami.IsPopupOpen);
        Assert.False(Modal.HasOpenPopup(modal));
        Modal.Remove(modal);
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
