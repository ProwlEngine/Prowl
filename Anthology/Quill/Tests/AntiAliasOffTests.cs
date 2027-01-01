// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Quill;
using Prowl.Vector;

namespace Tests;

/// <summary>With anti aliasing off a canvas emits no fringe geometry, only the solid shape.</summary>
public class AntiAliasOffTests
{
    [Fact]
    public void A_rect_border_is_one_solid_band()
    {
        Canvas canvas = NewCanvas();

        canvas.RectBorder(10, 10, 100, 50, 4, new Color32(255, 255, 255, 255));

        Assert.Equal(4 * 2, canvas.Vertices.Length);
        Assert.Equal(4 * 6, canvas.Indices.Length);
        AssertAllSolid(canvas);
    }

    [Fact]
    public void A_circle_border_is_one_solid_band()
    {
        Canvas canvas = NewCanvas();

        canvas.CircleBorder(100, 100, 40, 3, new Color32(255, 255, 255, 255), segments: 16);

        Assert.Equal(16 * 2, canvas.Vertices.Length);
        Assert.Equal(16 * 6, canvas.Indices.Length);
        AssertAllSolid(canvas);
    }

    [Fact]
    public void A_rounded_border_keeps_its_outline()
    {
        Canvas canvas = NewCanvas();

        canvas.RoundedRectBorder(0, 0, 100, 100, 10, 2, new Color32(255, 255, 255, 255));

        float minX = float.MaxValue, maxX = float.MinValue;
        foreach (Vertex v in canvas.Vertices)
        {
            minX = Math.Min(minX, v.X);
            maxX = Math.Max(maxX, v.X);
        }
        Assert.Equal(-1f, minX, 0.01f);
        Assert.Equal(101f, maxX, 0.01f);
    }

    private static void AssertAllSolid(Canvas canvas)
    {
        foreach (Vertex v in canvas.Vertices)
            Assert.Equal(1f, v.U);
    }

    private static Canvas NewCanvas()
    {
        var canvas = new Canvas(new NullRenderer(), new FontAtlasSettings());
        canvas.BeginFrame(800, 600);
        canvas.SetAntiAlias(false);
        return canvas;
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
