// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;

using Xunit;

namespace Prowl.Vector.Tests;

/// <summary>The double matrices are compared with these float ones by <see cref="DoubleTwinTests"/>.</summary>
public class MatrixTests
{
    private const float Quarter = Maths.PI / 2;

    private static readonly Float4x4 s_mixed = Float4x4.CreateTRS(new Float3(1, 2, 3), Quaternion.FromEuler(20, 40, 60), new Float3(2, 3, 4));

    private static void AssertClose(float[] expected, float[] actual, float eps = 1e-4f)
        => Assert.All(expected.Zip(actual), p => TestUtil.AssertClose(p.First, p.Second, eps));

    [Fact]
    public void ElementsAreReadByRowThenColumn()
    {
        var m = new Float4x4(
            0, 1, 2, 3,
            10, 11, 12, 13,
            20, 21, 22, 23,
            30, 31, 32, 33);

        Assert.Equal(12f, m[1, 2]);
        Assert.Equal(new Float4(2, 12, 22, 32), m.C2);
        Assert.Equal(m.C2, m[2]);
        Assert.Equal(m.C3, m.Translation);
        Assert.Equal((new Float4(0, 1, 2, 3), new Float4(10, 11, 12, 13), new Float4(20, 21, 22, 23), new Float4(30, 31, 32, 33)), (m.GetRow0(), m.GetRow1(), m.GetRow2(), m.GetRow3()));
        Assert.Equal(new Float3x3(0, 1, 2, 10, 11, 12, 20, 21, 22), new Float3x3(m));
        Assert.Equal(12f, Float4x4.Transpose(m)[2, 1]);

        var rows = new Float4x4();
        rows.SetRow0(m.GetRow0());
        rows.SetRow1(m.GetRow1());
        rows.SetRow2(m.GetRow2());
        rows.SetRow3(m.GetRow3());
        Assert.Equal(m, rows);
        rows[1, 2] = 99;
        Assert.Equal(99f, rows.C2.Y);
        Assert.True(m != rows);

        var small = new Float3x3();
        small.SetRow0(new Float3(0, 1, 2));
        small.SetRow1(new Float3(10, 11, 12));
        small.SetRow2(new Float3(20, 21, 22));
        Assert.Equal(new Float3x3(m), small);
        Assert.Equal((new Float3(0, 1, 2), new Float3(10, 11, 12), new Float3(20, 21, 22)), (small.GetRow0(), small.GetRow1(), small.GetRow2()));
        Assert.Equal(new Float2(3, 4), new Float2x2(1, 2, 3, 4).GetRow1());
        Assert.Equal(m, (Float4x4)(System.Numerics.Matrix4x4)m);
    }

    [Fact]
    public void RotationsTurnTheSameWayAsQuaternions()
    {
        var v = new Float3(1, 2, 3);
        Float3 axis = Float3.Normalize(new Float3(1, -2, 3));

        TestUtil.AssertClose(Quaternion.RotateX(0.7f) * v, Float3x3.RotateX(0.7f) * v);
        TestUtil.AssertClose(Quaternion.RotateY(0.7f) * v, Float3x3.RotateY(0.7f) * v);
        TestUtil.AssertClose(Quaternion.RotateZ(0.7f) * v, Float3x3.RotateZ(0.7f) * v);
        TestUtil.AssertClose(Quaternion.AxisAngle(axis, 0.7f) * v, Float3x3.FromAxisAngle(axis, 0.7f) * v);
        TestUtil.AssertClose(Quaternion.RotateX(0.7f) * v, Float4x4.TransformPoint(v, Float4x4.RotateX(0.7f)));
        TestUtil.AssertClose(Quaternion.RotateY(0.7f) * v, Float4x4.TransformPoint(v, Float4x4.RotateY(0.7f)));
        TestUtil.AssertClose(Quaternion.RotateZ(0.7f) * v, Float4x4.TransformPoint(v, Float4x4.RotateZ(0.7f)));
        TestUtil.AssertClose(Quaternion.AxisAngle(axis, 0.7f) * v, Float4x4.TransformPoint(v, Float4x4.FromAxisAngle(axis, 0.7f)));
        TestUtil.AssertClose(Float3.UnitY, new Float3(Float2x2.Rotate(Quarter) * Float2.UnitX, 0));
        TestUtil.AssertClose(Quaternion.LookRotation(v, Float3.UnitY) * v, Float3x3.CreateLookRotation(v, Float3.UnitY) * v);
    }

    [Fact]
    public void TRSScalesThenRotatesThenMoves()
    {
        var m = Float4x4.CreateTRS(new Float3(10, 0, 0), Quaternion.RotateZ(Quarter), new Float3(2, 3, 4));
        Float4x4 product = Float4x4.CreateTranslation(new Float3(10, 0, 0)) * Float4x4.RotateZ(Quarter) * Float4x4.CreateScale(new Float3(2, 3, 4));

        TestUtil.AssertClose(new Float3(7, 2, 4), Float4x4.TransformPoint(Float3.One, m));
        AssertClose(product.ToArray(), m.ToArray());
    }

    [Fact]
    public void InverseUndoesTheMatrix()
    {
        AssertClose(Float4x4.Identity.ToArray(), (s_mixed * s_mixed.Invert()).ToArray());
        var m3 = new Float3x3(s_mixed);
        AssertClose(Float3x3.Identity.ToArray(), (m3.Invert() * m3).ToArray());
        var m2 = new Float2x2(1, 2, 3, 5);
        AssertClose(Float2x2.Identity.ToArray(), (m2 * m2.Invert()).ToArray());

        Assert.False(Float4x4.Invert(Float4x4.Zero, out _));
        Assert.False(Float3x3.Invert(Float3x3.Scale(1, 0, 1), out _));
        Assert.False(Float2x2.Invert(new Float2x2(1, 2, 2, 4), out _));
    }

    [Fact]
    public void DeterminantIsTheVolumeScale()
    {
        TestUtil.AssertClose(24f, Float4x4.Determinant(s_mixed), 1e-3f);
        TestUtil.AssertClose(24f, Float3x3.Determinant(new Float3x3(s_mixed)), 1e-3f);
        TestUtil.AssertClose(-1f, Float2x2.Determinant(new Float2x2(1, 2, 3, 5)));
        TestUtil.AssertClose(-6f, Float3x3.Determinant(Float3x3.Scale(new Float3(1, -2, 3))));
    }

    [Fact]
    public void NormalsStaySquareToTheirSurface()
    {
        // Two directions along a surface and its normal, through a skewed scale
        Float3 a = new(1, 1, 0), b = new(0, 1, 2), normal = Float3.Cross(a, b);
        var m3 = new Float3x3(s_mixed);

        foreach (Float3 moved in (Float3[])[Float3x3.TransformNormal(normal, m3), Float4x4.TransformNormal(normal, s_mixed)])
        {
            TestUtil.AssertClose(1f, Float3.Length(moved));
            TestUtil.AssertClose(0f, Float3.Dot(moved, m3 * a));
            TestUtil.AssertClose(0f, Float3.Dot(moved, m3 * b));
        }

        // The same in 2D, with a matrix that both turns and stretches
        Float2x2 m2 = Float2x2.Rotate(0.5f) * Float2x2.Scale(1, 3);
        var m2in3 = new Float3x3(m2[0, 0], m2[0, 1], 5, m2[1, 0], m2[1, 1], 6, 0, 0, 1);
        Float2 along = new(2, 1), side = new(-1, 2);
        foreach (Float2 moved in (Float2[])[Float2x2.TransformNormal(side, m2), Float3x3.TransformNormal(side, m2in3)])
        {
            TestUtil.AssertClose(0f, Float2.Dot(moved, m2 * along));
            Assert.True(Float2.Dot(moved, m2 * side) > 0);
        }

        TestUtil.AssertClose(new Float3(5, 6, 1), new Float3(Float3x3.TransformPoint(Float2.Zero, m2in3), 1));
    }

    [Fact]
    public void ViewMatricesLookDownZ()
    {
        Float3 eye = new(1, 2, 3), target = new(5, 2, 3);
        var view = Float4x4.CreateLookAt(eye, target, Float3.UnitY);

        TestUtil.AssertClose(Float3.Zero, Float4x4.TransformPoint(eye, view));
        TestUtil.AssertClose(new Float3(0, 0, 4), Float4x4.TransformPoint(target, view));
        TestUtil.AssertClose(new Float3(0, 1, 0), Float4x4.TransformPoint(eye + Float3.UnitY, view));
        AssertClose(view.ToArray(), Float4x4.CreateLookTo(eye, target - eye, Float3.UnitY).ToArray());
    }

    [Fact]
    public void ProjectionsFillClipSpaceFromNearToFar()
    {
        var perspective = Float4x4.CreatePerspectiveFov(Quarter, 2f, 1f, 10f);
        TestUtil.AssertClose(new Float3(1, 1, 0), Float4x4.TransformPoint(new Float3(2, 1, 1), perspective));
        TestUtil.AssertClose(new Float3(-1, -1, 1), Float4x4.TransformPoint(new Float3(-20, -10, 10), perspective));

        // A far plane at infinity
        Float4 distant = Float4x4.CreatePerspectiveFov(Quarter, 2f, 1f, float.PositiveInfinity) * new Float4(0, 0, 1e6f, 1);
        TestUtil.AssertClose(1f, distant.Z / distant.W);

        TestUtil.AssertClose(new Float3(1, 1, 0), Float4x4.TransformPoint(new Float3(4, 2, 1), Float4x4.CreateOrtho(8, 4, 1, 10)));
        var offCentre = Float4x4.CreateOrthoOffCenter(2, 6, 1, 3, 1, 10);
        TestUtil.AssertClose(new Float3(-1, -1, 0), Float4x4.TransformPoint(new Float3(2, 1, 1), offCentre));
        TestUtil.AssertClose(new Float3(1, 1, 1), Float4x4.TransformPoint(new Float3(6, 3, 10), offCentre));
    }
}
