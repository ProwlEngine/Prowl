// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

/// <summary>What happens to the atlas texture as glyphs fill it.</summary>
public class AtlasTests
{
    private static readonly FontColor White = new(255, 255, 255, 255);
    private const string ManyGlyphs = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

    [Fact]
    public void Growing_the_atlas_hands_back_the_old_texture()
    {
        var renderer = new RecordingRenderer();
        var fs = new FontSystem(renderer, 64, 64);
        FontFile font = LatinFont(fs);

        object first = fs.Texture;
        fs.DrawText("ABCDEFGH", Float2.Zero, White, 32, font);

        Assert.NotSame(first, fs.Texture);
        Assert.Contains(renderer.Destroyed, t => ReferenceEquals(t, first));
        Assert.DoesNotContain(renderer.Destroyed, t => ReferenceEquals(t, fs.Texture));
    }

    [Fact]
    public void A_full_atlas_at_its_largest_starts_over_instead_of_dropping_glyphs()
    {
        var renderer = new RecordingRenderer();
        var fs = new FontSystem(renderer, 64, 64) { MaxAtlasSize = 64 };
        FontFile font = LatinFont(fs);

        foreach (char c in ManyGlyphs)
            fs.DrawText(c.ToString(), Float2.Zero, White, 32, font);
        renderer.LastDrawTexture = null;
        fs.DrawText("@", Float2.Zero, White, 32, font);

        Assert.Same(fs.Texture, renderer.LastDrawTexture);
        Assert.Equal(64, fs.Width);
    }

    [Fact]
    public void Starting_over_hands_back_the_old_texture()
    {
        var renderer = new RecordingRenderer();
        var fs = new FontSystem(renderer, 64, 64) { MaxAtlasSize = 64 };
        FontFile font = LatinFont(fs);

        object first = fs.Texture;
        foreach (char c in ManyGlyphs)
            fs.DrawText(c.ToString(), Float2.Zero, White, 32, font);

        Assert.Contains(renderer.Destroyed, t => ReferenceEquals(t, first));
        Assert.DoesNotContain(renderer.Destroyed, t => ReferenceEquals(t, fs.Texture));
    }

    private static FontFile LatinFont(FontSystem fs) => fs.EnumerateSystemFonts().First(f => (ManyGlyphs + "@").All(c => f.FindGlyphIndex(c) > 0));

    private sealed class RecordingRenderer : IFontRenderer
    {
        public readonly List<object> Destroyed = [];
        public object? LastDrawTexture;

        public object CreateTexture(int width, int height) => new object();
        public void UpdateTextureRegion(object texture, AtlasRect bounds, byte[] data) { }
        public void DestroyTexture(object texture) => Destroyed.Add(texture);
        public void DrawQuads(object texture, ReadOnlySpan<IFontRenderer.Vertex> vertices, ReadOnlySpan<int> indices) => LastDrawTexture = texture;
    }
}
