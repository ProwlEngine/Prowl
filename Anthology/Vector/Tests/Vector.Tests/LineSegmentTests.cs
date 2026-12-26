// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Vector.Tests;

public class LineSegmentTests
{
    private static readonly LineSegment s_segment = new(1, 0, 0, 5, 0, 0);

    [Fact]
    public void PointsAlongIt()
    {
        Assert.Equal((4f, 16f, new Float3(3, 0, 0), Float3.UnitX), (s_segment.Length, s_segment.LengthSquared, s_segment.Center, s_segment.NormalizedDirection));
        Assert.Equal(new Float3(2, 0, 0), s_segment.GetPoint(0.25f));
        Assert.Equal(new Float3(9, 0, 0), s_segment.GetPoint(2f));
        Assert.Equal(new Float3(5, 0, 0), s_segment.GetPointClamped(2f));
        Assert.Equal([new(1, 0, 0), new(3, 0, 0), new(5, 0, 0)], s_segment.Subdivide(2));
        Assert.Equal(new Float3(5, 0, 0), s_segment.SupportMap(new Float3(1, 9, 0)));
        Assert.Equal(new LineSegment(Float3.One, new Float3(1, 1, 4)), LineSegment.FromRay(new Ray(Float3.One, Float3.UnitZ), 3));
    }

    [Fact]
    public void ClosestToAPoint()
    {
        var point = new Float3(2, 3, 0);

        Assert.Equal(new Float3(2, 0, 0), s_segment.ClosestPointTo(point));
        Assert.Equal(0.25f, s_segment.GetClosestParameter(point));
        Assert.Equal((9f, 3f), (s_segment.GetSqrDistanceToPoint(point), s_segment.GetDistanceToPoint(point)));
        Assert.Equal(new Float3(5, 0, 0), s_segment.ClosestPointTo(new Float3(7, 1, 0)));
        Assert.Equal(1f, s_segment.GetClosestParameter(new Float3(7, 1, 0)));
        Assert.True(s_segment.ContainsPoint(new Float3(4, 0, 0)));
        Assert.False(s_segment.ContainsPoint(new Float3(6, 0, 0)));
    }

    [Fact]
    public void ASegmentOfNoLengthIsAPoint()
    {
        var point = new LineSegment(Float3.One, Float3.One);

        Assert.True(point.IsDegenerate());
        Assert.False(s_segment.IsDegenerate());
        Assert.Equal(0f, point.GetClosestParameter(Float3.Zero));
        Assert.Equal(Float3.One, point.ClosestPointTo(Float3.Zero));
    }

    [Fact]
    public void ClosestToAnotherSegment()
    {
        s_segment.GetClosestPoints(new LineSegment(3, 2, -1, 3, 2, 3), out Float3 a, out Float3 b, out float s, out float t);

        TestUtil.AssertClose(new Float3(3, 0, 0), a);
        TestUtil.AssertClose(new Float3(3, 2, 0), b);
        TestUtil.AssertClose(new Float2(0.5f, 0.25f), new Float2(s, t));
        TestUtil.AssertClose(2f, s_segment.GetDistanceToSegment(new LineSegment(3, 2, -1, 3, 2, 3)));
    }

    [Fact]
    public void Changing()
    {
        Assert.Equal(new LineSegment(0, 0, 0, 7, 0, 0), s_segment.Extended(1, 2));
        Assert.Equal(new LineSegment(5, 0, 0, 1, 0, 0), s_segment.Reversed());
        Assert.Equal(new LineSegment(3, 1, 0, 11, 1, 0), s_segment.Transform(Float4x4.CreateTRS(new Float3(1, 1, 0), Quaternion.Identity, new Float3(2))));
        Assert.True(s_segment.IntersectsPlane(new Plane(Float3.UnitX, 2), out Float3 at));
        Assert.Equal(new Float3(2, 0, 0), at);
        Assert.False(s_segment.IntersectsPlane(new Plane(Float3.UnitX, 6), out _));
        Assert.Equal((2, 1), (s_segment.GetGeometryData().Vertices.Count, s_segment.GetGeometryData().Edges.Count));
    }
}
