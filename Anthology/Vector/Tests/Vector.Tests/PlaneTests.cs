// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Vector.Tests;

public class PlaneTests
{
    // Y = 2, facing up
    private static readonly Plane s_plane = Plane.FromNormalAndPoint(Float3.UnitY, new Float3(5, 2, 5));

    [Fact]
    public void DIsTheDistanceAlongTheNormal()
    {
        Assert.Equal(2f, s_plane.D);

        var three = new Plane(new Float3(0, 2, 0), new Float3(0, 2, 1), new Float3(1, 2, 0));
        TestUtil.AssertClose(Float3.UnitY, three.Normal);
        TestUtil.AssertClose(2f, three.D);
    }

    [Fact]
    public void SidesAndDistances()
    {
        Float3 above = new(1, 5, 1), below = new(1, -5, 1);

        Assert.Equal((3f, -7f), (s_plane.GetSignedDistanceToPoint(above), s_plane.GetSignedDistanceToPoint(below)));
        Assert.Equal(7f, s_plane.GetDistanceToPoint(below));
        Assert.Equal(new Float3(1, 2, 1), s_plane.ClosestPointOnPlane(below));
        Assert.True(s_plane.GetSide(above));
        Assert.False(s_plane.GetSide(below));
        Assert.True(s_plane.SameSide(above, above * 2));
        Assert.False(s_plane.SameSide(above, below));
    }

    [Fact]
    public void FlippingAndMoving()
    {
        Assert.Equal(-3f, s_plane.Flipped().GetSignedDistanceToPoint(new Float3(0, 5, 0)));
        Assert.Equal(0f, s_plane.Translated(new Float3(7, 1, 0)).GetSignedDistanceToPoint(new Float3(0, 3, 0)));
    }

    [Fact]
    public void ThreePlanesMeetAtAPoint()
    {
        Float3 point = new(1, 2, 3);
        Float3 meet = Plane.Intersection(
            Plane.FromNormalAndPoint(Float3.UnitX, point), Plane.FromNormalAndPoint(Float3.Normalize(new Float3(1, 1, 0)), point), Plane.FromNormalAndPoint(Float3.UnitZ, point));

        TestUtil.AssertClose(point, meet);
    }
}
