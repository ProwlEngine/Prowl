using Prowl.Vector;

using Xunit;

namespace Prowl.Graphite.Rendering.Tests;

public class GizmoBatchTests
{
    [Fact]
    public void Opacity_ScalesAlphaUntilTheBatchIsCleared()
    {
        var batch = new GizmoBatch();
        var color = new Color32(10, 20, 30, 200);

        batch.Line(Float3.Zero, Float3.UnitX, color);
        batch.Opacity = 0.5f;
        batch.Line(Float3.Zero, Float3.UnitX, color);
        Assert.Equal(color, batch._vertices[0].Color);
        Assert.Equal(new Color32(10, 20, 30, 100), batch._vertices[1].Color);

        batch.Clear();
        batch.Line(Float3.Zero, Float3.UnitX, color);
        Assert.Equal(color, batch._vertices[0].Color);
    }
}
