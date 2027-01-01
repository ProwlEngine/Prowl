// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Vector.Tests;

public class RayTests
{
    private static readonly Float3 s_eye = new(1, 2, 3);
    private static readonly Float4x4 s_view = Float4x4.CreateLookAt(s_eye, new Float3(5, 2, 3), Float3.UnitY);

    [Fact]
    public void ShapesInFront()
    {
        var ray = new Ray(s_eye, new Float3(0, 0, 9));

        Assert.Equal(new Float3(1, 2, 5), ray.GetPoint(2));
        Assert.True(ray.Intersects(new Plane(Float3.UnitZ, 7), out float plane));
        Assert.True(ray.Intersects(new Sphere(new Float3(1, 2, 9), 1), out float near, out float far));
        Assert.True(ray.Intersects(new AABB(0, 0, 5, 9, 9, 6), out float enter, out float leave));
        Assert.True(ray.Intersects(new Triangle(new Float3(0, 0, 4), new Float3(9, 0, 4), new Float3(0, 9, 4)), out float triangle, out _, out _));
        Assert.Equal((4f, 5f, 7f, 2f, 3f, 1f), (plane, near, far, enter, leave, triangle));
        Assert.False(ray.Intersects(new Sphere(new Float3(1, 2, -9), 1), out _, out _));
    }

    [Theory]
    [InlineData(100f)]
    [InlineData(float.PositiveInfinity)]
    public void ScreenPointsLookThroughTheScreen(float farPlane)
    {
        // Looking along +X, so the right of the screen is -Z, with a 90 degree field of view
        var projection = Float4x4.CreatePerspectiveFov(Maths.PI / 2, 2f, 0.5f, farPlane);

        Ray middle = Ray.ScreenPointToRay(new Float2(200, 100), s_view, projection, 400, 200);
        TestUtil.AssertClose(s_eye + new Float3(0.5f, 0, 0), middle.Origin, 1e-3f);
        TestUtil.AssertClose(Float3.UnitX, middle.Direction, 1e-3f);

        // The top right corner
        Float3 corner = Float3.Normalize(new Float3(1, 1, -2));
        TestUtil.AssertClose(corner, Ray.ScreenPointToRay(new Float2(400, 0), s_view, projection, 400, 200).Direction, 1e-3f);
        Ray fromEye = Ray.ScreenPointToRayFromCamera(new Float2(400, 0), s_eye, s_view, projection, 400, 200);
        Assert.Equal(s_eye, fromEye.Origin);
        TestUtil.AssertClose(corner, fromEye.Direction, 1e-3f);
    }

    [Fact]
    public void ScreenPointsOfAnOrthographicViewAreParallel()
    {
        Ray ray = Ray.ScreenPointToRay(new Float2(400, 0), s_view, Float4x4.CreateOrtho(8, 4, 1, 10), 400, 200);

        TestUtil.AssertClose(Float3.UnitX, ray.Direction);
        TestUtil.AssertClose(s_eye + new Float3(1, 2, -4), ray.Origin);
    }
}
