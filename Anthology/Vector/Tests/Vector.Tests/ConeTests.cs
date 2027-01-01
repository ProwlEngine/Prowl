// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Vector.Tests;

public class ConeTests
{
    // Standing on y = 0, 4 high with a base radius of 3
    private static readonly Cone s_cone = new(new Float3(0, 4, 0), Float3.Zero, 3);

    [Fact]
    public void Measurements()
    {
        Assert.Equal((4f, -Float3.UnitY), (s_cone.Height, s_cone.AxisDirection));
        TestUtil.AssertClose(12 * Maths.PI, s_cone.Volume);
        TestUtil.AssertClose(15 * Maths.PI, s_cone.LateralSurfaceArea);
        TestUtil.AssertClose(24 * Maths.PI, s_cone.TotalSurfaceArea);
        Assert.Equal(s_cone, Cone.FromAxisDirection(new Float3(0, 4, 0), new Float3(0, -2, 0), 4, 3));
    }

    [Theory]
    [InlineData(0, 3.9f, 0, true)]
    [InlineData(1.4f, 2, 0, true)]
    [InlineData(1.6f, 2, 0, false)]
    [InlineData(0, -0.1f, 0, false)]
    [InlineData(0, 4.1f, 0, false)]
    public void ContainsPoints(float x, float y, float z, bool expected) => Assert.Equal(expected, s_cone.Contains(new Float3(x, y, z)));

    [Fact]
    public void SupportIsTheApexOrTheRim()
    {
        Assert.Equal(s_cone.Apex, s_cone.SupportMap(Float3.UnitY));
        Assert.Equal(new Float3(3, 0, 0), s_cone.SupportMap(Float3.UnitX));
        Assert.Equal(new Float3(0, 0, -3), s_cone.SupportMap(new Float3(0, -5, -1)));
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 1, 0)]
    [InlineData(0, 0, 0.5f)]
    [InlineData(0.8f, 0, 0)] // Short, and along the axis the radius is first measured with
    public void TransformScalesTheRadius(float x, float y, float z)
    {
        var cone = new Cone(Float3.Zero, new Float3(x, y, z), 3);
        Cone moved = cone.Transform(Float4x4.CreateTRS(new Float3(1, 2, 3), Quaternion.FromEuler(10, 20, 30), new Float3(2)));

        TestUtil.AssertClose(6f, moved.BaseRadius, 1e-3f);
        TestUtil.AssertClose(cone.Height * 2, moved.Height);
        TestUtil.AssertClose(new Float3(1, 2, 3), moved.Apex);
    }

    [Fact]
    public void MeshFacesOutward()
        => Assert.InRange(TestUtil.SignedVolume(s_cone.GetGeometryData(24)), s_cone.Volume * 0.95f, s_cone.Volume);
}
