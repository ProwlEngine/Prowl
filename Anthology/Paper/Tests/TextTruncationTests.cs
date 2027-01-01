using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

public class TextTruncationTests
{
    private sealed class NullRenderer : ICanvasRenderer
    {
        public void Dispose() { }
        public object CreateTexture(uint w, uint h) => new Int2((int)w, (int)h);
        public Int2 GetTextureSize(object texture) => (Int2)texture;
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> calls) { }
    }

    private const string LongText = "the quick brown fox jumps over the lazy dog";

    private static readonly FontFile Font = LoadFont();

    private static FontFile LoadFont()
    {
        using var stream = typeof(TextTruncationTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
        return new FontFile(stream);
    }

    private static Paper NewPaper() => new(new NullRenderer(), 400, 300, new FontAtlasSettings());

    /// <summary>
    /// Builds one frame with a label inside a 200px row (next to a control taking the rest), and
    /// returns what <see cref="ElementBuilder.WasTextTruncated"/> said while the label was being built.
    /// </summary>
    private static bool Frame(Paper p, Func<Paper, ElementBuilder> label)
    {
        bool seen;
        p.BeginFrame(.01f);
        using (p.Row("row").PositionType(PositionType.SelfDirected).Position(0, 0).Width(200).Height(30).Enter())
        {
            seen = label(p).WasTextTruncated;
            p.Box("control").Width(UnitValue.Stretch(3f)).Height(30);
        }
        p.EndFrame();
        return seen;
    }

    private static Func<Paper, ElementBuilder> Fixed(float width, string text, bool truncate = true)
        => p => p.Box("label").Width(width).Height(30).Text(text, Font).FontSize(16).TextTruncate(truncate);

    private static Func<Paper, ElementBuilder> Stretched(string text)
        => p => p.Box("label").Width(UnitValue.Stretch(2f)).Height(30).Text(text, Font).FontSize(16).TextTruncate();

    [Fact]
    public void NothingIsReportedOnTheFirstFrame()
        => Assert.False(Frame(NewPaper(), Fixed(60, LongText)));

    [Fact]
    public void TextCutLastFrameIsReportedThisFrame()
    {
        Paper p = NewPaper();
        Frame(p, Fixed(60, LongText));
        Assert.True(Frame(p, Fixed(60, LongText)));
    }

    [Fact]
    public void AStretchedLabelThatWasCutIsReported()
    {
        // Stretch-sized text is laid out at its final width only when drawn, not during layout.
        Paper p = NewPaper();
        Frame(p, Stretched(LongText));
        Assert.True(Frame(p, Stretched(LongText)));
    }

    [Fact]
    public void TextThatFitsIsNotReported()
    {
        Paper p = NewPaper();
        Frame(p, Stretched("ab"));
        Assert.False(Frame(p, Stretched("ab")));
    }

    [Fact]
    public void OverflowingTextWithoutTextTruncateIsNotReported()
    {
        Paper p = NewPaper();
        Frame(p, Fixed(60, LongText, truncate: false));
        Assert.False(Frame(p, Fixed(60, LongText, truncate: false)));
    }

    [Fact]
    public void TheReportClearsAFrameAfterTheElementGrowsWideEnough()
    {
        Paper p = NewPaper();
        Frame(p, Fixed(60, "abcdefghij"));
        Assert.True(Frame(p, Fixed(195, "abcdefghij")));  // describes the 60px frame
        Assert.False(Frame(p, Fixed(60, "abcdefghij")));  // describes the 195px frame
        Assert.True(Frame(p, Fixed(60, "abcdefghij")));   // back to cut, from the cached 60px layout
    }

    [Fact]
    public void TheReportIsDroppedWhenTheElementIsNoLongerBuilt()
    {
        Paper p = NewPaper();
        int id = 0;
        Frame(p, paper => { ElementBuilder b = Fixed(60, LongText)(paper); id = b.Handle.Data.ID; return b; });
        Assert.True(p.WasTextTruncated(id));

        // A frame without the label lets Paper drop its cached text.
        p.BeginFrame(.01f);
        p.Box("other").Width(10).Height(10);
        p.EndFrame();
        Assert.False(p.WasTextTruncated(id));
    }
}
