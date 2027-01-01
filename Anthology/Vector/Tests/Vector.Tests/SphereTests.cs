// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;

using Prowl.Vector.Geometry;

using Xunit;

namespace Prowl.Vector.Tests;

public class SphereTests
{
    private static readonly Sphere s_sphere = new(new Float3(1, 2, 3), 2);

    [Fact]
    public void Measurements()
    {
        TestUtil.AssertClose(4f, s_sphere.Diameter);
        TestUtil.AssertClose(4 * Maths.PI, s_sphere.Circumference);
        TestUtil.AssertClose(16 * Maths.PI, s_sphere.SurfaceArea);
        TestUtil.AssertClose(32 * Maths.PI / 3, s_sphere.Volume);
        Assert.Equal(0f, new Sphere(Float3.Zero, -1).Radius);
    }

    [Fact]
    public void PointsAndDistances()
    {
        var outside = new Float3(1, 2, 8);

        Assert.True(s_sphere.Contains(new Float3(1, 2, 5)));
        Assert.False(s_sphere.Contains(outside));
        TestUtil.AssertClose(3f, s_sphere.GetSignedDistanceToPoint(outside));
        TestUtil.AssertClose(-2f, s_sphere.GetSignedDistanceToPoint(s_sphere.Center));
        TestUtil.AssertClose(2f, s_sphere.GetDistanceToPoint(s_sphere.Center));
        TestUtil.AssertClose(new Float3(1, 2, 5), s_sphere.ClosestPointTo(outside));
        TestUtil.AssertClose(new Float3(1, 4, 3), s_sphere.SupportMap(new Float3(0, 9, 0)));
    }

    [Fact]
    public void OtherShapes()
    {
        Assert.True(s_sphere.Contains(new Sphere(new Float3(2, 2, 3), 1)));
        Assert.False(s_sphere.Contains(new Sphere(new Float3(2, 2, 3), 1.1f)));
        Assert.True(s_sphere.Intersects(new Sphere(new Float3(5, 2, 3), 2)));
        Assert.False(s_sphere.Intersects(new Sphere(new Float3(5, 2, 3), 1.9f)));

        // Past the corner of the box, though within its bounds grown by the radius
        Assert.False(s_sphere.Intersects(new AABB(2.5f, 3.5f, 0, 9, 9, 9)));
        Assert.True(s_sphere.Intersects(new AABB(2, 3, 0, 9, 9, 9)));
    }

    [Fact]
    public void Growing()
    {
        Assert.Equal(5f, s_sphere.Encapsulating(new Float3(1, 2, 8)).Radius);
        Assert.Equal(s_sphere, s_sphere.Encapsulating(new Float3(1, 2, 4)));
        Assert.Equal(6f, s_sphere.Encapsulating(new Sphere(new Float3(1, 2, 8), 1)).Radius);
        Assert.Equal(new Sphere(new Float3(2, 0, 0), 2), Sphere.FromDiameter(Float3.Zero, new Float3(4, 0, 0)));
        Assert.Equal(new Sphere(new Float3(2, 0, 0), 2), Sphere.FromPoints([Float3.Zero, new Float3(4, 0, 0)]));
    }

    [Fact]
    public void FromPointsIsCloseToTheSmallest()
    {
        Assert.Equal(new Sphere(Float3.Zero, 0), Sphere.FromPoints([]));
        Assert.Equal(new Sphere(Float3.One, 0), Sphere.FromPoints([Float3.One, Float3.One, Float3.One]));

        var random = new Random(1);
        for (int i = 0; i < 50; i++)
        {
            // Inside a sphere of 2, with both ends of a diameter so that none is smaller, and most bunched to one side
            var center = new Float3(5, -3, 1);
            Float3 Direction() => Float3.Normalize(new Float3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
            Float3 end = Direction() * 2;
            Float3[] points = [.. Enumerable.Range(0, 60).Select(n => center + (n % 4 == 0 ? Direction() * 2 : end * 0.8f + Direction() * 0.3f)), center + end, center - end];
            Sphere around = Sphere.FromPoints(points);

            Assert.All(points, p => Assert.True(around.GetSignedDistanceToPoint(p) < 1e-4f));
            Assert.InRange(around.Radius, 1.999f, 2.5f);
        }
    }

    [Fact]
    public void TransformTakesTheLargestScale()
    {
        Sphere moved = s_sphere.Transform(Float4x4.CreateTRS(new Float3(0, 0, 10), Quaternion.RotateZ(Maths.PI / 2), new Float3(1, 3, 2)));

        TestUtil.AssertClose(new Float3(-6, 1, 16), moved.Center);
        TestUtil.AssertClose(6f, moved.Radius);
    }

    [Fact]
    public void SamplesAndMeshLieOnTheSphere()
    {
        for (int i = 0; i < 20; i++)
        {
            TestUtil.AssertClose(0f, s_sphere.GetSignedDistanceToPoint(s_sphere.SampleSurface()));
            Assert.True(s_sphere.GetSignedDistanceToPoint(s_sphere.SampleVolume()) < 1e-4f);
        }

        GeometryData mesh = s_sphere.GetGeometryData(12);
        Assert.All(mesh.Vertices.Select(v => v.Point), p => TestUtil.AssertClose(0f, s_sphere.GetSignedDistanceToPoint(p)));
        Assert.InRange(TestUtil.SignedVolume(mesh), s_sphere.Volume * 0.85f, s_sphere.Volume);
    }
}
