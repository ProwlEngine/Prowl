using System;

using Prowl.PaperUI.LayoutEngine;
using Prowl.PaperUI.RichText;
using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;
namespace Prowl.PaperUI;

public static class TextMeasurement
{
    private static Float2 Memo(ref ElementData element, Float2 size, float availableWidth, bool widthIndependent)
    {
        element._textMemoSize = size;
        element._textMemoWidth = availableWidth;
        element._textMemoWidthIndependent = widthIndependent;
        element._textMemoValid = true;
        return size;
    }

    internal static Float2 ProcessText(this ref ElementData element, Paper gui, float availableWidth)
    {
        if (string.IsNullOrWhiteSpace(element.Paragraph)) return Float2.Zero;

        // Per-frame memo: this runs several times per frame (stretch resolution) plus once at
        // render. Once we've computed the size this frame, reuse it while the width still applies
        // (width-independent plain text always applies; width-dependent text must match). The
        // cached _textLayout/_richText set on the first compute stay valid on
        // the same per-frame ElementData, so the render pass still finds them.
        if (element._textMemoValid
            && (element._textMemoWidthIndependent || element._textMemoWidth == availableWidth))
            return element._textMemoSize;

        element.ProcessedText = true;

        Canvas canvas = gui.Canvas ?? throw new InvalidOperationException("Canvas is not set.");

        // TextLayout/markdown sizes returned by the canvas are in pixel space
        // (scaled by FramebufferScale). The layout engine works in logical units.
        float invScale = 1.0f / canvas.FramebufferScale;

        if (element.DrawsRichText)
        {
            // Everything the canvas lays out is in physical pixels, so scale in and back out.
            float scale = canvas.FramebufferScale;
            bool wraps = element.WrapMode == TextWrapMode.Wrap;
            Scribe.TextAlignment alignment = ToScribeAlignment(element.TextAlignment);
            // The width only matters to wrapping and to centred or right aligned text. Leaving it
            // out otherwise keeps the block from laying out again every time the element resizes.
            bool dependsOnWidth = wraps || alignment != Scribe.TextAlignment.Left;
            bool usesWidth = dependsOnWidth && availableWidth > 0f && float.IsFinite(availableWidth);
            var rich = new RichText.RichTextSettings {
                Regular = element.Font,
                Bold = element.FontBold,
                Italic = element.FontItalic,
                BoldItalic = element.FontBoldItalic,
                Mono = element.FontMono,
                PixelSize = element._elementStyle.GetFontSize() * scale,
                Quality = element._elementStyle.GetTextQuality(),
                LineHeight = element._elementStyle.GetLineHeight(),
                LetterSpacing = element._elementStyle.GetLetterSpacing() * scale,
                WordSpacing = element._elementStyle.GetWordSpacing() * scale,
                TabSize = element._elementStyle.GetTabSize(),
                Color = element._elementStyle.GetTextColor(),
                WrapMode = element.WrapMode,
                MaxWidth = usesWidth ? availableWidth * scale : 0f,
                Alignment = alignment,
            };

            RichTextBlock? block = gui.GetElementStorageById<RichText.RichTextBlock>(element.ID, Paper.RichTextBlockKey, null);
            if (block == null)
            {
                block = new RichText.RichTextBlock();
                gui.SetElementStorageById(element.ID, Paper.RichTextBlockKey, block);
            }

            block.Update(element.Paragraph, rich, canvas.Text.FontEngine);
            element._richText = block;

            return Memo(ref element, block.Size * invScale, availableWidth, !dependsOnWidth);
        }

        TextLayoutSettings settings = TextLayoutSettings.Default;

        settings.WordSpacing = element._elementStyle.GetWordSpacing();
        settings.LetterSpacing = element._elementStyle.GetLetterSpacing();
        settings.LineHeight = element._elementStyle.GetLineHeight();
        settings.TabSize = element._elementStyle.GetTabSize();
        settings.PixelSize = element._elementStyle.GetFontSize();
        settings.Quality = element._elementStyle.GetTextQuality();

        settings.Alignment = ToScribeAlignment(element.TextAlignment);

        settings.Font = element.Font;
        settings.WrapMode = element.WrapMode;
        settings.MaxWidth = availableWidth;
        settings.Customizer = TextMask.For(element.MaskChar);
        gui.ApplyTextDefaults(ref settings);

        // Left aligned text with no wrap or truncation lays out the same at any element width,
        // so its key leaves the width out and a resize never lays it out again.
        bool widthIndependent = settings.Alignment == Scribe.TextAlignment.Left
            && element.WrapMode == TextWrapMode.NoWrap && !element.Truncate;
        bool truncates = element.Truncate && element.WrapMode != TextWrapMode.Wrap && availableWidth > 0f;

        float fbScale = canvas.FramebufferScale;
        var key = new PlainTextKey(element.Paragraph, settings, fbScale,
            widthIndependent ? 0f : availableWidth, truncates);
        TextLayoutCache cache = gui.GetTextCache(element.ID);

        TextLayout? layout = cache.Find(key);
        if (layout == null)
        {
            FontSystem fonts = canvas.Text.FontEngine;
            string text = element.Paragraph;
            bool wasCut = false;

            // Single-line truncation: if the text overflows the element, drop trailing characters
            // and append an ellipsis that is guaranteed to fit.
            if (truncates)
            {
                TextLayoutSettings measure = settings;
                measure.WrapMode = TextWrapMode.NoWrap;
                measure.MaxWidth = 0f;
                measure = Scaled(measure, fbScale);
                TextLayout scratch = gui._textScratch;

                float LogicalW(string s)
                {
                    fonts.UpdateLayout(scratch, s, measure);
                    return scratch.Size.X / fbScale;
                }

                if (LogicalW(text) > availableWidth)
                {
                    const string Ell = "...";
                    float ellW = LogicalW(Ell);
                    // Binary-search the longest prefix whose width + ellipsis still fits.
                    int lo = 0, hi = text.Length;
                    while (lo < hi)
                    {
                        int mid = (lo + hi + 1) / 2;
                        if (LogicalW(text[..mid]) + ellW <= availableWidth) lo = mid;
                        else hi = mid - 1;
                    }
                    text = lo > 0 ? text[..lo] + Ell : Ell;
                    wasCut = true;
                }
            }

            layout = cache.Take(key, !widthIndependent, wasCut);
            fonts.UpdateLayout(layout, text, Scaled(settings, fbScale));
        }

        element._textLayout = layout;
        return Memo(ref element, layout.Size * invScale, availableWidth, widthIndependent);
    }

    // Logical units to the physical pixels the font engine works in, as Canvas.CreateLayout does.
    internal static TextLayoutSettings Scaled(TextLayoutSettings settings, float scale)
    {
        settings.PixelSize *= scale;
        settings.LetterSpacing *= scale;
        settings.WordSpacing *= scale;
        if (settings.MaxWidth > 0)
            settings.MaxWidth *= scale;
        return settings;
    }

    private static Scribe.TextAlignment ToScribeAlignment(TextAlignment a)
    {
        if (a == TextAlignment.Left || a == TextAlignment.MiddleLeft || a == TextAlignment.BottomLeft)
            return Scribe.TextAlignment.Left;
        if (a == TextAlignment.Center || a == TextAlignment.MiddleCenter || a == TextAlignment.BottomCenter)
            return Scribe.TextAlignment.Center;
        if (a == TextAlignment.Right || a == TextAlignment.MiddleRight || a == TextAlignment.BottomRight)
            return Scribe.TextAlignment.Right;
        return Scribe.TextAlignment.Left;
    }
}

/// <summary>
/// The plain text layouts an element owns. Text that depends on the element width keeps two,
/// since layout can measure it at one width and then place it at another every frame.
/// </summary>
internal sealed class TextLayoutCache
{
    private TextLayout? _layout, _other;
    private PlainTextKey _key, _otherKey;
    // Whether each layout's text was cut to fit, so a cache hit still knows.
    private bool _cut, _otherCut;

    /// <summary>
    /// Whether the text of the most recently used layout was cut to fit. Every Find hit and Take makes
    /// its layout the current one, and the render pass is the last to ask, so between frames this
    /// describes the text that was drawn.
    /// </summary>
    public bool CurrentTruncated => _layout != null && _cut;

    public TextLayout? Find(in PlainTextKey key)
    {
        if (_layout != null && _key.Equals(key)) return _layout;
        if (_other == null || !_otherKey.Equals(key)) return null;

        Swap();
        return _layout;
    }

    /// <summary>The layout to rebuild for <paramref name="key"/>. With <paramref name="keepCurrent"/> the oldest one is given up.</summary>
    public TextLayout Take(in PlainTextKey key, bool keepCurrent, bool truncated = false)
    {
        if (keepCurrent) Swap();
        _key = key;
        _cut = truncated;
        return _layout ??= new TextLayout();
    }

    private void Swap()
    {
        (_layout, _other) = (_other, _layout);
        (_key, _otherKey) = (_otherKey, _key);
        (_cut, _otherCut) = (_otherCut, _cut);
    }
}

/// <summary>Fingerprint of everything that decides a plain text layout. A mismatch rebuilds it.</summary>
internal readonly struct PlainTextKey : IEquatable<PlainTextKey>
{
    readonly string _text;
    readonly float _pixelSize, _letterSpacing, _wordSpacing, _lineHeight, _fbScale, _width;
    readonly int _tabSize;
    readonly FontQuality _quality;
    readonly FontFile? _font;
    readonly GlyphCustomizer? _customizer;
    readonly bool _noLigatures, _truncated;
    readonly TextWrapMode _wrap;
    readonly Scribe.TextAlignment _alignment;

    // Width is 0 for text whose layout does not depend on the element width.
    public PlainTextKey(string text, in TextLayoutSettings s, float fbScale, float width, bool truncated)
    {
        _text = text;
        _pixelSize = s.PixelSize;
        _letterSpacing = s.LetterSpacing;
        _wordSpacing = s.WordSpacing;
        _lineHeight = s.LineHeight;
        _tabSize = s.TabSize;
        _quality = s.Quality;
        _font = s.Font;
        _customizer = s.Customizer;
        _noLigatures = s.NoLigatures;
        _wrap = s.WrapMode;
        _alignment = s.Alignment;
        _fbScale = fbScale;
        _width = width;
        _truncated = truncated;
    }

    public bool Equals(PlainTextKey o) =>
        ReferenceEquals(_font, o._font) && ReferenceEquals(_customizer, o._customizer)
        && _tabSize == o._tabSize && _quality == o._quality && _noLigatures == o._noLigatures
        && _wrap == o._wrap && _alignment == o._alignment && _truncated == o._truncated
        && _pixelSize == o._pixelSize && _letterSpacing == o._letterSpacing && _wordSpacing == o._wordSpacing
        && _lineHeight == o._lineHeight && _fbScale == o._fbScale && _width.Equals(o._width)
        && (ReferenceEquals(_text, o._text) || string.Equals(_text, o._text));

    public override bool Equals(object? obj) => obj is PlainTextKey o && Equals(o);

    public override int GetHashCode() => HashCode.Combine(_text, _pixelSize, _tabSize, (int)_quality, _font, _fbScale, _width);
}
