using System;
using System.Collections.Generic;

using Prowl.Scribe;
using Prowl.Vector;
using Prowl.Vector.Spatial;

namespace Prowl.Quill;

/// <summary>
/// Configuration settings for the font atlas used in text rendering.
/// </summary>
public class FontAtlasSettings
{
    /// <summary>
    /// Whether to allow the atlas to expand when it runs out of space. Default is true.
    /// </summary>
    public bool AllowExpansion = true;

    /// <summary>
    /// The factor by which to expand the atlas when more space is needed. Default is 2.
    /// </summary>
    public float ExpansionFactor = 2f;

    /// <summary>
    /// The initial size of the font atlas in pixels. Default is 1024.
    /// </summary>
    public int AtlasSize = 1024;

    /// <summary>
    /// The maximum size the atlas can expand to. Default is 4096.
    /// </summary>
    public int MaxAtlasSize = 4096;

    /// <summary>
    /// Whether to cache text layouts for improved performance. Default is true.
    /// </summary>
    public bool UseLayoutCache = true;

    /// <summary>
    /// The maximum number of layouts to cache. Default is 256.
    /// </summary>
    public int MaxLayoutCacheSize = 256;

    /// <summary>
    /// Empty texels kept around each glyph in the atlas. Text outlines and shadows sample this far
    /// past a glyph, so it limits how wide they can get. Default is 8.
    /// </summary>
    public int AtlasPadding = 8;
}

/// <summary>
/// An outline and drop shadow drawn with text from the same glyph distance field, in one draw. Values
/// are in logical units when set on the canvas and in framebuffer pixels on a <see cref="DrawCall"/>.
/// </summary>
public struct TextEffect : IEquatable<TextEffect>
{
    public Color32 OutlineColor;
    public float OutlineWidth;
    public Color32 ShadowColor;
    public Float2 ShadowOffset;
    /// <summary> How soft the shadow edge is, the width it fades over. 0 is a sharp copy of the outlined text. </summary>
    public float ShadowBlur;

    public TextEffect(Color32 outlineColor, float outlineWidth, Color32 shadowColor, Float2 shadowOffset, float shadowBlur)
    {
        OutlineColor = outlineColor;
        OutlineWidth = outlineWidth;
        ShadowColor = shadowColor;
        ShadowOffset = shadowOffset;
        ShadowBlur = shadowBlur;
    }

    public readonly bool HasOutline => OutlineColor.A > 0 && OutlineWidth > 0;
    public readonly bool HasShadow => ShadowColor.A > 0;
    public readonly bool IsVisible => HasOutline || HasShadow;

    public readonly bool Equals(TextEffect other) =>
        OutlineColor.Equals(other.OutlineColor) && OutlineWidth == other.OutlineWidth && ShadowColor.Equals(other.ShadowColor)
        && ShadowOffset.X == other.ShadowOffset.X && ShadowOffset.Y == other.ShadowOffset.Y && ShadowBlur == other.ShadowBlur;

    public override readonly bool Equals(object? obj) => obj is TextEffect other && Equals(other);

    public override readonly int GetHashCode() => HashCode.Combine(OutlineColor, OutlineWidth, ShadowColor, ShadowOffset.X, ShadowOffset.Y, ShadowBlur);
}

/// <summary>
/// Handles text rendering by integrating with the Scribe font system. Several canvases can share one
/// so they share one glyph atlas. The atlas lives through the renderer of the canvas that created it,
/// and glyph quads go to whichever canvas most recently began a frame or drew text.
/// </summary>
public class TextRenderer : IFontRenderer
{
    private readonly Canvas _owner;
    internal Canvas _canvas;

    private FontSystem _fontSystem;
    private readonly List<object> _retiredTextures = [];

    /// <summary>
    /// Gets the underlying font system for advanced text operations.
    /// </summary>
    public FontSystem FontEngine => _fontSystem;

    internal TextRenderer(Canvas canvas, FontAtlasSettings settings)
    {
        _owner = canvas;
        _canvas = canvas;

        _fontSystem = new FontSystem(this, settings.AtlasSize, settings.AtlasSize, true, settings.AtlasPadding)
        {
            AllowExpansion = settings.AllowExpansion,
            ExpansionFactor = settings.ExpansionFactor,
            MaxAtlasSize = settings.MaxAtlasSize,
            CacheLayouts = settings.UseLayoutCache,
            MaxLayoutCacheSize = settings.MaxLayoutCacheSize
        };
    }

    /// <summary>
    /// Creates a new texture with the specified dimensions.
    /// </summary>
    public object CreateTexture(int width, int height) => _owner._renderer.CreateTexture((uint)width, (uint)height);

    /// <summary>
    /// Updates texture data in the specified region. Scribe now produces multi-channel signed
    /// distance fields, so the data is already RGBA (4 bytes per pixel) and is uploaded directly.
    /// </summary>
    public void UpdateTextureRegion(object texture, AtlasRect bounds, byte[] data)
    {
        _owner._renderer.SetTextureData(texture, new IntRect(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height), data);
    }

    /// <summary>Held until the canvas drawing this frame has rendered, since its earlier draw calls may still sample it.</summary>
    public void DestroyTexture(object texture) => _retiredTextures.Add(texture);

    internal void ReleaseRetiredTextures()
    {
        if (_retiredTextures.Count == 0) return;
        foreach (object texture in _retiredTextures)
            _owner._renderer.DestroyTexture(texture);
        _retiredTextures.Clear();
    }

    /// <summary>
    /// Draws glyph quads, four corners each in the order top left, top right, bottom left, bottom right.
    /// With a text effect set on the canvas, the shadow and outline of every glyph are drawn first as
    /// padded copies of the quads flagged by their UV, then the glyphs, all in one draw call.
    /// </summary>
    public void DrawQuads(object texture, ReadOnlySpan<IFontRenderer.Vertex> vertices, ReadOnlySpan<int> indices)
    {
        // Bind the font atlas as dedicated canvas state (a separate sampler unit) rather than the
        // brush texture, so this text batches into the same draw call as surrounding shapes.
        _canvas.SetFontAtlas(texture);
        _canvas._textDraws++;

        int triangles = 0;
        TextEffect effect = _canvas.TextEffect;
        if (effect.IsVisible && vertices.Length >= 4)
        {
            TextEffect pixels = ToPixels(effect, _canvas.GetTransform(), _canvas.FramebufferScale);
            _canvas.SetDrawTextEffect(in pixels);

            float fb = _canvas.FramebufferScale;
            float outlineReach = (effect.HasOutline ? effect.OutlineWidth : 0f) * fb;
            if (effect.HasShadow)
                triangles += AppendEffectLayer(vertices, ShadowLayer, outlineReach + (effect.ShadowBlur + Float2.Length(effect.ShadowOffset)) * fb + 1.5f);
            if (effect.HasOutline)
                triangles += AppendEffectLayer(vertices, OutlineLayer, outlineReach + 1.5f);
        }

        triangles += AppendGlyphs(vertices, indices);
        if (triangles > 0)
            _canvas.AddTriangleCount(triangles);

        // The atlas stays bound as canvas state (persistent, part of the batch hash) so shapes
        // drawn after this text keep batching with it.
    }

    private const float FillLayer = 2f;
    private const float OutlineLayer = 6f;
    private const float ShadowLayer = 10f;

    // The effect in framebuffer pixels under the current transform, so text drawn scaled or rotated keeps its look.
    private static TextEffect ToPixels(in TextEffect effect, in Transform2D t, float fb)
    {
        float scale = MathF.Sqrt(MathF.Abs(t.A * t.D - t.B * t.C)) * fb;
        Float2 o = effect.ShadowOffset;
        return new TextEffect(
            effect.HasOutline ? effect.OutlineColor : default, effect.HasOutline ? effect.OutlineWidth * scale : 0f,
            effect.ShadowColor, effect.HasShadow ? new Float2((t.A * o.X + t.C * o.Y) * fb, (t.B * o.X + t.D * o.Y) * fb) : default,
            effect.HasShadow ? effect.ShadowBlur * scale : 0f);
    }

    private int AppendGlyphs(ReadOnlySpan<IFontRenderer.Vertex> vertices, ReadOnlySpan<int> indices)
    {
        Transform2D transform = _canvas.GetTransform();
        float fbScale = _canvas.FramebufferScale;

        // Scribe hands us an indexed mesh (4 unique vertices + 6 indices per glyph). Each vertex
        // is transformed once and written straight into the canvas buffers.
        GeometryBuffer<Vertex> vbuf = _canvas._vertices;
        vbuf.Reserve(vertices.Length);
        Vertex[] dst = vbuf._array;
        int baseVertex = vbuf._count;
        uint baseIndex = (uint)baseVertex;

        // A run is nearly always one colour, so it is converted and premultiplied once per change.
        float globalAlpha = _canvas.GlobalAlpha;
        FontColor lastColor = default;
        byte r = 0, g = 0, b = 0, a = 0;
        bool haveColor = false;

        bool translationOnly = transform.IsIdentityOrTranslation;
        // Scribe positions are already in pixel space. With no rotation, scale or skew the
        // divide to logical and multiply back by framebuffer scale cancel, leaving an offset.
        float ox = transform.E * fbScale;
        float oy = transform.F * fbScale;
        float invScale = 1.0f / fbScale;

        for (int i = 0; i < vertices.Length; i++)
        {
            ref readonly IFontRenderer.Vertex v = ref vertices[i];
            FontColor c = v.Color;
            if (!haveColor || c.R != lastColor.R || c.G != lastColor.G || c.B != lastColor.B || c.A != lastColor.A)
            {
                lastColor = c;
                haveColor = true;
                Premultiply(c, globalAlpha, out r, out g, out b, out a);
            }

            ref Vertex d = ref dst[baseVertex + i];
            if (translationOnly)
            {
                d.X = v.Position.X + ox;
                d.Y = v.Position.Y + oy;
            }
            else
            {
                Float2 p = _canvas.TransformPoint(new Float2(v.Position.X * invScale, v.Position.Y * invScale));
                d.X = p.X;
                d.Y = p.Y;
            }

            // UV offset of 2.0 signals text mode to shader (UV >= 2 means text)
            d.U = v.TextureCoordinate.X + FillLayer;
            d.V = v.TextureCoordinate.Y + FillLayer;
            d.R = r;
            d.G = g;
            d.B = b;
            d.A = a;
        }
        vbuf._count = baseVertex + vertices.Length;

        // Each source triangle (i0,i1,i2) is emitted as (i0,i2,i1), the winding the canvas expects.
        int indexCount = indices.Length / 3 * 3;
        GeometryBuffer<uint> ibuf = _canvas._indices;
        ibuf.Reserve(indexCount);
        uint[] idst = ibuf._array;
        int io = ibuf._count;
        for (int i = 0; i < indexCount; i += 3)
        {
            idst[io + i] = baseIndex + (uint)indices[i];
            idst[io + i + 1] = baseIndex + (uint)indices[i + 2];
            idst[io + i + 2] = baseIndex + (uint)indices[i + 1];
        }
        ibuf._count = io + indexCount;
        return indexCount / 3;
    }

    /// <summary>
    /// Appends every glyph quad grown by <paramref name="pad"/> pixels on each side, with its UVs grown to
    /// match, so the effect has room to draw past the glyph. Growth stops at the empty atlas border
    /// around the glyph so a neighbour can never be sampled. The colour only carries the text alpha.
    /// </summary>
    private int AppendEffectLayer(ReadOnlySpan<IFontRenderer.Vertex> vertices, float layer, float pad)
    {
        Transform2D transform = _canvas.GetTransform();
        bool translationOnly = transform.IsIdentityOrTranslation;
        float fbScale = _canvas.FramebufferScale;
        float ox = transform.E * fbScale, oy = transform.F * fbScale;
        float invScale = 1.0f / fbScale;
        float globalAlpha = _canvas.GlobalAlpha;
        float border = Math.Max(0, _fontSystem.Padding - 1);
        Float2 atlasSize = new Float2(_fontSystem.Width, _fontSystem.Height);

        int quads = vertices.Length / 4;
        GeometryBuffer<Vertex> vbuf = _canvas._vertices;
        vbuf.Reserve(quads * 4);
        GeometryBuffer<uint> ibuf = _canvas._indices;
        ibuf.Reserve(quads * 6);
        Vertex[] dst = vbuf._array;
        uint[] idst = ibuf._array;
        int written = 0;

        for (int q = 0; q < quads; q++)
        {
            ref readonly IFontRenderer.Vertex tl = ref vertices[q * 4];
            Float2 p0 = new(tl.Position.X, tl.Position.Y);
            Float2 ex = new Float2(vertices[q * 4 + 1].Position.X, vertices[q * 4 + 1].Position.Y) - p0;
            Float2 ey = new Float2(vertices[q * 4 + 2].Position.X, vertices[q * 4 + 2].Position.Y) - p0;
            Float2 uvx = vertices[q * 4 + 1].TextureCoordinate - tl.TextureCoordinate;
            Float2 uvy = vertices[q * 4 + 2].TextureCoordinate - tl.TextureCoordinate;
            float lx = Float2.Length(ex), ly = Float2.Length(ey);
            if (lx < 1e-4f || ly < 1e-4f) continue;

            float fx = Grow(pad, lx, uvx, atlasSize, border) / lx;
            float fy = Grow(pad, ly, uvy, atlasSize, border) / ly;

            byte a = (byte)Math.Clamp((int)(tl.Color.A * globalAlpha), 0, 255);
            int baseVertex = vbuf._count;
            for (int corner = 0; corner < 4; corner++)
            {
                float sx = (corner & 1) == 0 ? -1f : 1f;
                float sy = (corner & 2) == 0 ? -1f : 1f;
                ref readonly IFontRenderer.Vertex v = ref vertices[q * 4 + corner];
                Float2 p = new Float2(v.Position.X, v.Position.Y) + ex * (sx * fx) + ey * (sy * fy);
                Float2 uv = v.TextureCoordinate + uvx * (sx * fx) + uvy * (sy * fy);

                ref Vertex d = ref dst[baseVertex + corner];
                if (translationOnly)
                {
                    d.X = p.X + ox;
                    d.Y = p.Y + oy;
                }
                else
                {
                    Float2 t = _canvas.TransformPoint(p * invScale);
                    d.X = t.X;
                    d.Y = t.Y;
                }
                d.U = uv.X + layer;
                d.V = uv.Y + layer;
                d.R = a;
                d.G = a;
                d.B = a;
                d.A = a;
            }
            vbuf._count = baseVertex + 4;

            // The glyph pattern (0,1,2),(1,3,2) in the winding the canvas expects.
            uint bv = (uint)baseVertex;
            int io = ibuf._count;
            idst[io] = bv; idst[io + 1] = bv + 2; idst[io + 2] = bv + 1;
            idst[io + 3] = bv + 1; idst[io + 4] = bv + 2; idst[io + 5] = bv + 3;
            ibuf._count = io + 6;
            written += 2;
        }
        return written;
    }

    // Pixels to grow a quad edge by, kept inside the empty atlas border past the glyph.
    private static float Grow(float pad, float edgePixels, Float2 edgeUv, Float2 atlasSize, float border)
    {
        float texels = Float2.Length(new Float2(edgeUv.X * atlasSize.X, edgeUv.Y * atlasSize.Y));
        if (texels < 1e-4f) return pad;
        return Math.Min(pad, border * edgePixels / texels);
    }

    // Global alpha and premultiplied alpha, the same as Canvas.AddVertices applies per vertex.
    private static void Premultiply(FontColor c, float globalAlpha, out byte r, out byte g, out byte b, out byte a)
    {
        r = c.R; g = c.G; b = c.B; a = c.A;
        if (globalAlpha != 1.0f)
            a = (byte)(a * globalAlpha);

        if (a != 255)
        {
            float alpha = a / 255f;
            r = (byte)(r * alpha);
            g = (byte)(g * alpha);
            b = (byte)(b * alpha);
        }
    }

    private static FontColor ToFSColor(Prowl.Vector.Color32 color)
    {
        return new FontColor(color.R, color.G, color.B, color.A);
    }
}
