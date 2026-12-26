// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;

using Xunit;

namespace Prowl.Vector.Tests;

public class AABBTests
{
    [Fact]
    public void TransformBy_bounds_every_transformed_corner()
    {
        var box = new AABB(new Float3(-1, 0.5f, 2), new Float3(3, 4, 2.5f));
        Float4x4[] matrices =
        [
            Float4x4.Identity,
            Float4x4.RotateZ(0.7f),
            Float4x4.CreateTranslation(new Float3(5, -2, 9)),
            Float4x4.CreateTranslation(new Float3(1, 2, 3)) * Float4x4.RotateZ(-1.3f) * Float4x4.CreateScale(2, 0.5f, 3),
        ];

        foreach (var m in matrices)
        {
            var corners = box.GetCorners();
            Float3 min = Float4x4.TransformPoint(corners[0], m), max = min;
            foreach (var c in corners)
            {
                var p = Float4x4.TransformPoint(c, m);
                min = new Float3(Maths.Min(min.X, p.X), Maths.Min(min.Y, p.Y), Maths.Min(min.Z, p.Z));
                max = new Float3(Maths.Max(max.X, p.X), Maths.Max(max.Y, p.Y), Maths.Max(max.Z, p.Z));
            }

            var result = box.TransformBy(m);
            Assert.Equal(min, result.Min);
            Assert.Equal(max, result.Max);
        }
    }

    [Fact]
    public void TransformBy_a_quarter_turn_of_a_cube_grows_it_by_root_two()
    {
        var box = new AABB(new Float3(-1, -1, -1), new Float3(1, 1, 1));

        var result = box.TransformBy(Float4x4.RotateZ(Maths.PI / 4));

        float r = Maths.Sqrt(2f);
        Assert.Equal(-r, result.Min.X, 4);
        Assert.Equal(r, result.Max.X, 4);
        Assert.Equal(-r, result.Min.Y, 4);
        Assert.Equal(r, result.Max.Y, 4);
        Assert.Equal(-1f, result.Min.Z, 4);
        Assert.Equal(1f, result.Max.Z, 4);
    }

    private static readonly AABB s_box = new(1, 2, 3, 3, 6, 9);

    [Fact]
    public void Measurements()
    {
        Assert.Equal((new Float3(2, 4, 6), new Float3(2, 4, 6), new Float3(1, 2, 3)), (s_box.Center, s_box.Size, s_box.Extents));
        Assert.Equal((48f, 88f), (s_box.Volume, s_box.SurfaceArea));
        Assert.Equal(s_box, new AABB(3, 6, 9, 1, 2, 3));
        Assert.Equal(s_box, AABB.FromCenterAndSize(new Float3(2, 4, 6), new Float3(2, 4, 6)));
        Assert.Equal(s_box, AABB.FromPoints(s_box.GetCorners()));
        Assert.Equal(8, s_box.GetCorners().Distinct().Count());
        for (int i = 0; i < 8; i++) Assert.Equal(s_box.GetCorners()[i], s_box.GetCorner(i));
        Assert.Throws<IndexOutOfRangeException>(() => s_box.GetCorner(8));
    }

    [Fact]
    public void Faces_are_half_the_size_out_along_their_normal()
    {
        for (int i = 0; i < 6; i++)
            TestUtil.AssertClose(s_box.Center + AABB.GetFaceNormal(i) * s_box.Extents, s_box.GetFaceCenter(i));
        Assert.Equal(6, Enumerable.Range(0, 6).Select(AABB.GetFaceNormal).Distinct().Count());
        TestUtil.AssertClose(s_box.Volume, TestUtil.SignedVolume(s_box.GetGeometryData()), 1e-3f);
    }

    [Fact]
    public void Closest_point_and_distance()
    {
        var outside = new Float3(6, 10, 5);

        Assert.Equal(new Float3(3, 6, 5), s_box.ClosestPointTo(outside));
        Assert.Equal((25f, 5f), (s_box.GetSqrDistanceToPoint(outside), s_box.GetDistanceToPoint(outside)));
        Assert.Equal(new Float3(3, 2, 9), s_box.SupportMap(new Float3(1, -1, 1)));
        Assert.True(s_box.Contains(s_box.SampleVolume()));
    }

    [Fact]
    public void Containing_and_overlapping()
    {
        Assert.True(s_box.Contains(new Float3(1, 2, 3)) && s_box.Contains(s_box) && s_box.Intersects(new AABB(3, 6, 9, 10, 10, 10)));
        Assert.False(s_box.Contains(new Float3(0.9f, 3, 4)) || s_box.Contains(s_box.Expanded(0.1f)) || s_box.Intersects(new AABB(3.1f, 2, 3, 10, 10, 10)));
        Assert.True(s_box.Intersects(new Sphere(new Float3(4, 4, 6), 1)));
        Assert.False(s_box.Intersects(new Sphere(new Float3(4, 7, 6), 1)));
        Assert.Equal(new AABB(2, 2, 3, 3, 5, 9), s_box.ClippedBy(new AABB(2, 0, 0, 9, 5, 20)));
        Assert.False(s_box.ClippedBy(new AABB(20, 20, 20, 30, 30, 30)).IsValid());
    }

    [Fact]
    public void Growing()
    {
        Assert.Equal(new AABB(0, 2, 3, 3, 6, 12), s_box.Encapsulating(new Float3(0, 3, 12)));
        Assert.Equal(new AABB(0, 0, 0, 3, 6, 9), s_box.Encapsulating(new AABB(0, 0, 0, 1, 1, 1)));
        Assert.Equal(new AABB(0, 1, 2, 4, 7, 10), s_box.Expanded(1));
        Assert.Equal(new AABB(0, 0, 0, 4, 8, 12), s_box.Expanded(new Float3(1, 2, 3)));
        Assert.Equal(new AABB(0, 0, 0, 3, 6, 9), AABB.FromAABBs([s_box, new AABB(0, 0, 0, 1, 1, 1)]));
        Assert.Equal(new AABB(-1, 0, 1, 3, 4, 5), AABB.FromSphere(new Sphere(new Float3(1, 2, 3), 2)));
        Assert.False(s_box.Expanded(-2).IsValid());
        Assert.True(s_box.IsValid() && new AABB(1, 1, 1, 2, 1, 2).IsEmpty() && !s_box.IsEmpty());
    }
}
