// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Vector.Tests;

/// <summary>
/// Culling asks these once per renderable per camera per frame, so they have to be right and cheap.
/// The frustum looks down +Z from the origin with a 90 degree field of view, near 1 and far 100,
/// which puts the side planes at |x| = z and |y| = z.
/// </summary>
public class FrustumTests
{
    private static readonly Frustum View = Frustum.FromCamera(Float3.Zero, Float3.UnitZ, Float3.UnitY, Maths.PI / 2, 1f, 1f, 100f);

    [Theory]
    [InlineData(0f, 0f, 10f, true)]      // straight ahead
    [InlineData(0f, 0f, 0f, true)]       // straddling the near plane
    [InlineData(0f, 0f, -10f, false)]    // behind the camera
    [InlineData(0f, 0f, 200f, false)]    // past the far plane
    [InlineData(50f, 0f, 10f, false)]    // off to one side
    [InlineData(-50f, 0f, 10f, false)]   // off to the other
    [InlineData(0f, 50f, 10f, false)]    // above
    [InlineData(10.5f, 0f, 10f, true)]   // overlapping a side plane
    public void Boxes(float x, float y, float z, bool expected)
    {
        var box = new AABB(new Float3(x - 1, y - 1, z - 1), new Float3(x + 1, y + 1, z + 1));
        Assert.Equal(expected, View.Intersects(box));
    }

    [Theory]
    [InlineData(0f, 0f, 10f, 1f, true)]
    [InlineData(30f, 0f, 10f, 1f, false)]
    [InlineData(10.5f, 0f, 10f, 2f, true)]
    [InlineData(0f, 0f, -5f, 1f, false)]
    public void Spheres(float x, float y, float z, float radius, bool expected)
    {
        Assert.Equal(expected, View.Intersects(new Sphere(new Float3(x, y, z), radius)));
    }

    [Theory]
    [InlineData(0f, 0f, 10f, true)]
    [InlineData(0f, 0f, 0.5f, false)]
    [InlineData(20f, 0f, 10f, false)]
    [InlineData(0f, 0f, 150f, false)]
    public void Points(float x, float y, float z, bool expected)
    {
        Assert.Equal(expected, View.Contains(new Float3(x, y, z)));
    }

    private static void AssertSamePlanes(Frustum expected, Frustum actual, float eps = 1e-3f)
    {
        for (int i = 0; i < 6; i++)
        {
            TestUtil.AssertClose(expected.Planes[i].Normal, actual.Planes[i].Normal, eps);
            TestUtil.AssertClose(expected.Planes[i].D, actual.Planes[i].D, eps);
        }
    }

    [Fact]
    public void ComesOutTheSameFromTheMatrices()
    {
        Float3 eye = new(1, 2, 3), forward = Float3.Normalize(new Float3(1, 0, 1));
        var view = Float4x4.CreateLookTo(eye, forward, Float3.UnitY);

        AssertSamePlanes(Frustum.FromCamera(eye, forward, Float3.UnitY, 1f, 1.5f, 1f, 20f),
            Frustum.FromMatrices(view, Float4x4.CreatePerspectiveFov(1f, 1.5f, 1f, 20f)));
        AssertSamePlanes(Frustum.CreateOrthographic(-2, 6, 1, 3, 1, 10),
            Frustum.FromMatrix(Float4x4.CreateOrthoOffCenter(-2, 6, 1, 3, 1, 10)));
    }

    [Fact]
    public void AFarPlaneAtInfinityCullsNothingInFront()
    {
        var infinite = Frustum.FromMatrices(Float4x4.CreateLookTo(new Float3(0, 0, -500), Float3.UnitZ, Float3.UnitY), Float4x4.CreatePerspectiveFov(1f, 1f, 1f, float.PositiveInfinity));

        foreach (float z in (float[])[-400, 0, 1e6f])
        {
            Assert.True(infinite.Contains(new Float3(0, 0, z)));
            Assert.True(infinite.Intersects(new Sphere(new Float3(0, 0, z), 1)));
            Assert.True(infinite.Intersects(AABB.FromCenterAndSize(new Float3(0, 0, z), Float3.One)));
        }

        Assert.False(infinite.Contains(new Float3(0, 0, -501)));
    }

    [Fact]
    public void CornersAndMesh()
    {
        var box = Frustum.CreateOrthographic(-2, 6, 1, 3, 1, 10);

        Assert.Equal(new AABB(-2, 1, 1, 6, 3, 10), AABB.FromPoints(box.GetCorners()));
        Assert.Equal(new Float3(-2, 1, 1), box.GetCorners()[0]);
        Assert.Equal(new Float3(6, 3, 10), box.SupportMap(Float3.One));
        TestUtil.AssertClose(144f, TestUtil.SignedVolume(box.GetGeometryData()), 1e-2f);
    }

    [Fact]
    public void TransformMovesThePlanes()
    {
        var matrix = Float4x4.CreateTRS(new Float3(1, 2, 3), Quaternion.FromEuler(10, 20, 30), new Float3(1, 2, 3));
        Frustum small = Frustum.FromCamera(Float3.Zero, Float3.UnitZ, Float3.UnitY, 1f, 1f, 1f, 5f), moved = small.Transform(matrix);

        for (int i = 0; i < 8; i++)
            TestUtil.AssertClose(Float4x4.TransformPoint(small.GetCorners()[i], matrix), moved.GetCorners()[i], 1e-3f);
    }

    [Fact]
    public void CopiesLeaveTheOriginalAlone()
    {
        var frustum = new Frustum((Plane[])View.Planes.Clone());
        frustum.Near = new Plane { Normal = new Float3(0, 0, 2), D = 2 };

        Assert.Equal(new Plane(Float3.UnitZ, 1), frustum.Normalized().Near);
        Assert.Equal(2f, frustum.Near.D);
        Assert.True(View.Expanded(1).Contains(new Float3(0, 0, 0.5f)));
        Assert.False(View.Contains(new Float3(0, 0, 0.5f)));
        Assert.True(View.IsValid());
        Assert.False(new Frustum(new Plane[6]).IsValid());
    }

    [Fact]
    public void ClassifyCountsThePlanesOutside()
    {
        Assert.Equal(0, View.ClassifyPoint(new Float3(0, 0, 10)));
        Assert.Equal(1, View.ClassifyPoint(new Float3(0, 0, 150)));
        Assert.Equal(2, View.ClassifyPoint(new Float3(50, 50, 10)));
        Assert.Equal(1, View.ClassifySphere(new Sphere(new Float3(30, 0, 10), 1)));
        Assert.Equal(0, View.ClassifySphere(new Sphere(new Float3(10.5f, 0, 10), 2)));
        Assert.Equal(1, View.ClassifyAABB(AABB.FromCenterAndSize(new Float3(30, 0, 10), Float3.One)));
    }
}
