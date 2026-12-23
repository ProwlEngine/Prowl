using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

using Xunit;

namespace Prowl.OrigamiUI.Tests;

public class TextFieldTests
{
    [Fact]
    public void AutoFocusWithSelectAll_TypingReplacesTheText()
    {
        using var scene = new FieldScene("Old", commit: false);
        scene.Frame();
        scene.Type("New");

        Assert.Equal("New", scene.Value);
    }

    [Fact]
    public void CommitOnEnter_AppliesOnceOnEnter()
    {
        using var scene = new FieldScene("Old", commit: true);
        scene.Frame();
        scene.Type("New");
        Assert.Equal("Old", scene.Value);
        Assert.Equal(0, scene.Sets);

        scene.Press(PaperKey.Enter);

        Assert.Equal("New", scene.Value);
        Assert.Equal(1, scene.Sets);
    }

    [Fact]
    public void CommitOnEnter_EscapeDropsTheEdit()
    {
        using var scene = new FieldScene("Old", commit: true);
        scene.Frame();
        scene.Type("New");

        scene.Press(PaperKey.Escape);
        scene.Frame();
        scene.Frame();

        Assert.Equal("Old", scene.Value);
        Assert.Equal(0, scene.Sets);
    }

    [Fact]
    public void CommitOnEnter_UnchangedTextAppliesNothing()
    {
        using var scene = new FieldScene("Old", commit: true);
        scene.Frame();
        scene.Press(PaperKey.Enter);

        Assert.Equal(0, scene.Sets);
    }

    [Fact]
    public void CommitAll_AppliesATypedEditWhileStillFocused()
    {
        using var scene = new FieldScene("Old", commit: true);
        scene.Frame();
        scene.Type("New");
        Assert.True(TextFieldCommits.AnyFocused);

        TextFieldCommits.CommitAll();

        Assert.Equal("New", scene.Value);
        Assert.Equal(1, scene.Sets);
    }

    [Fact]
    public void DiscardAll_DropsATypedEdit()
    {
        using var scene = new FieldScene("Old", commit: true);
        scene.Frame();
        scene.Type("New");

        TextFieldCommits.DiscardAll();
        scene.Visible = false;
        scene.Frame();

        Assert.Equal("Old", scene.Value);
        Assert.Equal(0, scene.Sets);
    }

    [Theory]
    [InlineData(1, 1f)]
    [InlineData(4, 1f)]
    [InlineData(6, 1f)]
    [InlineData(4, 1.25f)]
    public void TextArea_EditBoxHoldsExactlyItsRows(int rows, float lineHeightScale)
    {
        FontFile font = LoadFont("TestFont.ttf");
        var theme = OrigamiTheme.CreateDefaults();
        theme.Font = font;

        float box = TextAreaEditBoxHeight(theme, rows, lineHeightScale, mono: false, out Paper paper);

        float text = LaidOutHeight(paper, font, theme.Metrics.FontSize, rows, lineHeightScale);
        Assert.InRange(box, text, text + 1f); // the field height is rounded up to a whole pixel
    }

    [Fact]
    public void TextArea_MonoEditBoxIsSizedForTheMonoFont()
    {
        FontFile font = LoadFont("TestFont.ttf");
        var theme = OrigamiTheme.CreateDefaults();
        theme.Font = font;
        FontFile? mono = theme.FontMono; // Origami's bundled JetBrains Mono
        Assert.NotNull(mono);

        float box = TextAreaEditBoxHeight(theme, 4, 1f, mono: true, out Paper paper);

        float text = LaidOutHeight(paper, mono, theme.Metrics.FontSize, 4, 1f);
        Assert.True(MathF.Abs(LaidOutHeight(paper, font, theme.Metrics.FontSize, 4, 1f) - text) > 1f, "the test fonts need different line heights");
        Assert.InRange(box, text, text + 1f);
    }

    private static FontFile LoadFont(string resource)
    {
        using var stream = typeof(TextFieldTests).Assembly.GetManifestResourceStream(resource)!;
        return new FontFile(stream);
    }

    // The height of a text area's edit box after one frame, found as host > field column > bordered row > edit box.
    private static float TextAreaEditBoxHeight(OrigamiTheme theme, int rows, float lineHeightScale, bool mono, out Paper paper)
    {
        using var pushed = Origami.PushTheme(theme);
        paper = new Paper(new NullRenderer(), 800, 600, new FontAtlasSettings()) { TextLineHeightScale = lineHeightScale };
        ElementHandle host;

        paper.BeginFrame(0.016f);
        using (paper.Box("host").Width(300).Enter())
        {
            host = paper.CurrentParent;
            Origami.TextArea(paper, "area", "text", _ => { }, rows).Mono(mono).Show();
        }
        paper.EndFrame();

        var column = new ElementHandle(paper, host.Data.ChildIndices[0]);
        var row = new ElementHandle(paper, column.Data.ChildIndices[0]);
        var edit = new ElementHandle(paper, row.Data.ChildIndices[0]);
        return edit.Data.LayoutRect.Size.Y;
    }

    private static float LaidOutHeight(Paper paper, FontFile font, float fontSize, int rows, float lineHeightScale)
    {
        TextLayoutSettings settings = TextLayoutSettings.Default;
        settings.Font = font;
        settings.PixelSize = fontSize;
        settings.LineHeight = lineHeightScale;
        string text = string.Join("\n", Enumerable.Repeat("Hxg", rows));
        return paper.Canvas.Text.FontEngine.CreateLayout(text, settings).Size.Y;
    }

    private sealed class FieldScene : IDisposable
    {
        private readonly IDisposable _themeScope;
        private readonly Paper _paper;
        private readonly bool _commit;

        public string Value;
        public int Sets;
        public bool Visible = true;

        public FieldScene(string value, bool commit)
        {
            using var stream = typeof(TextFieldTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
            var theme = OrigamiTheme.CreateDefaults();
            theme.Font = new FontFile(stream);
            _themeScope = Origami.PushTheme(theme);
            _paper = new Paper(new NullRenderer(), 800, 600, new FontAtlasSettings());
            _paper.PointerPos = new Float2(-100, -100);
            Value = value;
            _commit = commit;
        }

        public void Frame()
        {
            _paper.BeginFrame(0.016f);
            if (Visible)
            {
                var field = Origami.TextField(_paper, "field", Value, v => { Value = v; Sets++; })
                    .AutoFocus().SelectAllOnFocus().Width(200);
                if (_commit) field.CommitOnEnter();
                field.Show();
            }
            TextFieldCommits.EndFrame();
            _paper.EndFrame();
        }

        public void Type(string text)
        {
            _paper.AddInputCharacter(text);
            Frame();
            Frame();
        }

        public void Press(PaperKey key)
        {
            _paper.SetKeyState(key, true);
            Frame();
            _paper.SetKeyState(key, false);
            Frame();
        }

        public void Dispose() => _themeScope.Dispose();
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
