// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Quill;
using Prowl.Vector;

namespace Tests;

/// <summary>A canvas cuts curves finer as its curve detail rises, and keeps it across frames and state resets.</summary>
public class CurveDetailTests
{
    [Fact]
    public void More_detail_cuts_a_rounded_rect_into_more_segments()
    {
        int coarse = RoundedRectVertices(1f);
        int fine = RoundedRectVertices(4f);

        Assert.True(fine > coarse * 2, $"Detail 4 gave {fine} vertices against {coarse} at 1");
    }

    [Fact]
    public void Curve_detail_survives_a_state_reset_and_a_new_frame()
    {
        var canvas = new Canvas(new NullRenderer(), new FontAtlasSettings());
        canvas.CurveDetail = 3f;

        canvas.BeginFrame(800, 600);
        canvas.ResetState();

        Assert.Equal(3f, canvas.CurveDetail);
    }

    private static int RoundedRectVertices(float detail)
    {
        var canvas = new Canvas(new NullRenderer(), new FontAtlasSettings());
        canvas.BeginFrame(800, 600);
        canvas.CurveDetail = detail;
        canvas.RoundedRectFilled(0, 0, 200, 200, 60, 60, 60, 60, new Color32(255, 255, 255, 255));
        return canvas.Vertices.Length;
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
