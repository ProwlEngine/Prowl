// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Vector;

using Xunit;

namespace Prowl.Vector.Tests;

public class QuaternionTests
{
    [Theory]
    // Ordinary rotations come back unchanged, with a Z of 0 rather than 360.
    [InlineData(40, 50, 60, 40, 50, 60)]
    [InlineData(45, 30, 0, 45, 30, 0)]
    [InlineData(89.9f, 20, 30, 89.9f, 20, 30)]
    // At the poles Y and Z turn about the same axis, so Y takes the whole turn.
    [InlineData(90, 30, 0, 90, 30, 0)]
    [InlineData(90, 0, 45, 90, 315, 0)]
    [InlineData(-90, 0, 45, 270, 45, 0)]
    public void ToEulerReversesFromEuler(float x, float y, float z, float expectedX, float expectedY, float expectedZ)
    {
        Float3 euler = Quaternion.ToEuler(Quaternion.FromEuler(x, y, z));

        TestUtil.AssertClose(new Float3(expectedX, expectedY, expectedZ), euler, 1e-3f);
    }

    [Fact]
    public void ToEulerIgnoresTheLengthOfTheQuaternion()
    {
        Quaternion q = Quaternion.FromEuler(40, 50, 60);
        var scaled = new Quaternion(q.X * 3f, q.Y * 3f, q.Z * 3f, q.W * 3f);

        TestUtil.AssertClose(new Float3(40, 50, 60), Quaternion.ToEuler(scaled), 1e-3f);
        Assert.Equal(Float3.Zero, Quaternion.ToEuler(default));
    }

    // Quaternions a rotation apart in sign are the same rotation, so they are compared by what they do
    private static void AssertSameRotation(Quaternion expected, Quaternion actual, float eps = 1e-4f)
    {
        TestUtil.AssertClose(expected * Float3.UnitX, actual * Float3.UnitX, eps);
        TestUtil.AssertClose(expected * Float3.UnitY, actual * Float3.UnitY, eps);
    }

    [Fact]
    public void AxisAnglesTurnAboutTheAxis()
    {
        const float Quarter = Maths.PI / 2;

        TestUtil.AssertClose(Float3.UnitZ, Quaternion.RotateX(Quarter) * Float3.UnitY);
        TestUtil.AssertClose(Float3.UnitX, Quaternion.RotateY(Quarter) * Float3.UnitZ);
        TestUtil.AssertClose(Float3.UnitY, Quaternion.RotateZ(Quarter) * Float3.UnitX);
        AssertSameRotation(Quaternion.RotateY(0.7f), Quaternion.AxisAngle(Float3.UnitY, 0.7f));
        AssertSameRotation(Quaternion.RotateY(0.7f), Quaternion.AngleAxis(0.7f, Float3.UnitY));

        // The right hand one is applied first
        TestUtil.AssertClose(Float3.UnitZ, Quaternion.RotateX(Quarter) * Quaternion.RotateZ(Quarter) * Float3.UnitX);
    }

    [Fact]
    public void InverseUndoesARotation()
    {
        var q = Quaternion.FromEuler(20, 130, 250);
        var v = new Float3(1, 2, 3);

        TestUtil.AssertClose(v, Quaternion.Inverse(q) * (q * v));
        TestUtil.AssertClose(v, Quaternion.Conjugate(q) * (q * v));
        AssertSameRotation(Quaternion.Identity, Quaternion.Inverse(q * 3f) * (q * 3f));
        Assert.Equal(Quaternion.Identity, Quaternion.Inverse(default));
    }

    [Theory]
    [InlineData(1e-5f)]
    [InlineData(2e-4f)]
    [InlineData(0.5f)]
    [InlineData(3f)]
    public void ToAxisAngleGivesBackTheAxisAndAngle(float angle)
    {
        Float3 axis = Float3.Normalize(new Float3(1, -2, 3));

        // The negated quaternion is the same rotation
        foreach (Quaternion q in (Quaternion[])[Quaternion.AxisAngle(axis, angle), -Quaternion.AxisAngle(axis, angle)])
        {
            Quaternion.ToAxisAngle(q, out Float3 actualAxis, out float actualAngle);
            TestUtil.AssertClose(axis, actualAxis, 1e-3f);
            TestUtil.AssertClose(1f, actualAngle / angle, 1e-3f);
        }

        TestUtil.AssertClose(axis * angle, Quaternion.ToRotationVector(Quaternion.AxisAngle(axis, angle)), angle * 1e-3f);
        AssertSameRotation(Quaternion.AxisAngle(axis, angle), Quaternion.FromRotationVector(axis * angle));
    }

    [Fact]
    public void ToAxisAngleOfNoRotationIsXAndZero()
    {
        Quaternion.ToAxisAngle(Quaternion.Identity, out Float3 axis, out float angle);

        Assert.Equal(Float3.UnitX, axis);
        Assert.Equal(0f, angle);
    }

    public static TheoryData<Float3, Float3> Looks => new()
    {
        { new(1, 2, 3), Float3.UnitY },
        { new(0, 0, -5), Float3.UnitY },
        // Forward along up, on each axis
        { Float3.UnitY, Float3.UnitY },
        { -Float3.UnitY, Float3.UnitY },
        { Float3.UnitX, Float3.UnitX },
        { -Float3.UnitX, Float3.UnitX },
        { Float3.UnitZ, Float3.UnitZ },
        { new(1, 1, 0), new(1, 1, 0) },
    };

    [Theory]
    [MemberData(nameof(Looks))]
    public void LookRotationFacesForward(Float3 forward, Float3 up)
    {
        var q = Quaternion.LookRotation(forward, up);

        TestUtil.AssertClose(1f, Quaternion.Length(q));
        TestUtil.AssertClose(Float3.Normalize(forward), Quaternion.Forward(q));
        TestUtil.AssertClose(0f, Float3.Dot(Quaternion.Right(q), up));
        Assert.True(Float3.Dot(Quaternion.Up(q), up) > -1e-4f);
    }

    [Theory]
    [InlineData(1, 0, 0, 0, 2, 0)]
    [InlineData(1, 0, 0, -3, 0, 0)]
    [InlineData(0, 1, 0, 0, -1, 0)]
    [InlineData(1, 2, 3, -3, 1, 5)]
    [InlineData(1, 0, 0, 1, 0.001f, 0)]
    public void FromToRotationTurnsOneOntoTheOther(float ax, float ay, float az, float bx, float by, float bz)
    {
        Float3 from = Float3.Normalize(new Float3(ax, ay, az)), to = Float3.Normalize(new Float3(bx, by, bz));

        TestUtil.AssertClose(to, Quaternion.FromToRotation(from * 2, to * 3) * from);
        Assert.Equal(Quaternion.Identity, Quaternion.FromToRotation(from, Float3.Zero));
    }

    [Fact]
    public void InterpolationTakesTheShortWayRound()
    {
        Quaternion from = Quaternion.Identity, to = Quaternion.RotateY(2f);

        foreach (Quaternion end in (Quaternion[])[to, -to])
        {
            AssertSameRotation(Quaternion.RotateY(0.5f), Quaternion.Slerp(from, end, 0.25f));
            AssertSameRotation(Quaternion.RotateY(1f), Quaternion.Nlerp(from, end, 0.5f));
            AssertSameRotation(to, Quaternion.Slerp(from, end, 1f));
            TestUtil.AssertClose(2f, Quaternion.Angle(from, end));
            AssertSameRotation(Quaternion.RotateY(0.3f), Quaternion.RotateTowards(from, end, 0.3f));
            AssertSameRotation(to, Quaternion.RotateTowards(from, end, 5f));
        }
    }

    [Fact]
    public void MatricesGiveBackTheRotation()
    {
        // One for each branch of the conversion: the trace or one of the diagonals the largest
        foreach (Quaternion q in new List<Quaternion> { Quaternion.FromEuler(10, 20, 30), Quaternion.RotateX(3f), Quaternion.RotateY(3f), Quaternion.RotateZ(3f) })
        {
            AssertSameRotation(q, Quaternion.FromMatrix(Float3x3.FromQuaternion(q)));
            AssertSameRotation(q, Quaternion.FromMatrix(Float4x4.CreateFromQuaternion(q)));
        }
    }

    [Fact]
    public void NormalizeSafeFallsBackForNothing()
    {
        TestUtil.AssertClose(1f, Quaternion.Length(Quaternion.NormalizeSafe(new Quaternion(1, 2, 3, 4))));
        Assert.Equal(Quaternion.Identity, Quaternion.NormalizeSafe(default));
        Assert.Equal(Quaternion.RotateX(1f), Quaternion.NormalizeSafe(default, Quaternion.RotateX(1f)));
        Assert.Equal(Quaternion.Identity, Quaternion.Normalize(default));
        Assert.Throws<IndexOutOfRangeException>(() => Quaternion.Identity[4]);
    }
}
