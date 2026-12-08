using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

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

    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint w, uint h) => new Int2((int)w, (int)h);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> calls) { }
    }
}
