// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Quill;
using Prowl.Scribe;
using Prowl.Vector;

namespace Tests;

/// <summary>Canvases sharing one text renderer each get their own glyphs.</summary>
public class SharedTextTests
{
    [Fact]
    public void Text_lands_in_the_canvas_that_draws_it()
    {
        var first = new Canvas(new NullRenderer(), new FontAtlasSettings());
        var second = new Canvas(new NullRenderer(), first.Text);
        FontFile font = LoadFont();

        first.BeginFrame(800, 600);
        second.BeginFrame(800, 600);
        first.DrawText("Hello", 10, 10, new Color32(255, 255, 255, 255), 16, font);

        Assert.True(first.Vertices.Length > 0);
        Assert.Equal(0, second.Vertices.Length);
        Assert.Same(first.Text.FontEngine, second.Text.FontEngine);
    }

    [Fact]
    public void Beginning_a_frame_takes_the_text_target()
    {
        var first = new Canvas(new NullRenderer(), new FontAtlasSettings());
        var second = new Canvas(new NullRenderer(), first.Text);
        FontFile font = LoadFont();
        TextLayout layout = first.CreateLayout("Hello", new TextLayoutSettings { PixelSize = 16, Font = font, Quality = FontQuality.Normal });

        first.BeginFrame(800, 600);
        second.BeginFrame(800, 600);
        second.Text.FontEngine.DrawLayout(layout, Float2.Zero, new FontColor(255, 255, 255, 255));

        Assert.Equal(0, first.Vertices.Length);
        Assert.True(second.Vertices.Length > 0);
    }

    [Fact]
    public void A_replaced_atlas_is_freed_once_the_canvas_has_rendered()
    {
        var renderer = new NullRenderer();
        var canvas = new Canvas(renderer, new FontAtlasSettings { AtlasSize = 64 });
        FontFile font = LoadFont();
        object first = canvas.Text.FontEngine.Texture;

        canvas.BeginFrame(800, 600);
        canvas.DrawText("ABCDEFGHIJKLMNOP", 0, 0, new Color32(255, 255, 255, 255), 32, font);
        Assert.Empty(renderer.Destroyed);

        canvas.Render();
        Assert.Contains(renderer.Destroyed, t => ReferenceEquals(t, first));
    }

    private static FontFile LoadFont()
    {
        using var stream = typeof(SharedTextTests).Assembly.GetManifestResourceStream("TestFont.ttf")!;
        return new FontFile(stream);
    }

    private sealed class NullRenderer : ICanvasRenderer
    {
        public readonly List<object> Destroyed = [];
        public void Dispose() { }
        public object CreateTexture(uint w, uint h) => new object();
        public Int2 GetTextureSize(object texture) => new(64, 64);
        public void SetTextureData(object texture, IntRect bounds, byte[] data) { }
        public void DestroyTexture(object texture) => Destroyed.Add(texture);
        public void RenderCalls(Canvas canvas, IReadOnlyList<DrawCall> calls) { }
    }
}
