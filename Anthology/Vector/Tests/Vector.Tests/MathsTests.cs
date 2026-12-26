// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Xunit;

namespace Prowl.Vector.Tests;

public class MathsTests
{
    [Fact]
    public void Decompose_GivesBackTheTRSParts()
    {
        var rotation = Quaternion.Normalize(Quaternion.AxisAngle(Float3.Normalize(new Float3(1f, 2f, 3f)), 0.7f));
        Float4x4.CreateTRS(new Float3(1f, -2f, 3f), rotation, new Float3(-2f, 3f, 0.5f)).Decompose(out Float3 t, out Quaternion r, out Float3 s);

        Assert.True(Float3.Distance(t, new Float3(1f, -2f, 3f)) < 1e-4f);
        Assert.True(Float3.Distance(s, new Float3(-2f, 3f, 0.5f)) < 1e-4f);
        Assert.True(MathF.Abs(Quaternion.Dot(r, rotation)) > 0.9999f);
    }

    [Fact]
    public void MatrixFromQuaternion_RotatesLikeTheQuaternion()
    {
        var rotation = Quaternion.AxisAngle(Float3.Normalize(new Float3(1f, 2f, 3f)), 0.7f);
        var point = new Float3(1f, -2f, 0.5f);

        TestUtil.AssertClose(rotation * point, Float3x3.FromQuaternion(rotation) * point);
        TestUtil.AssertClose(rotation * point, (new Float4x4(rotation, Float3.Zero) * new Float4(point, 1f)).XYZ);
    }

    [Fact]
    public void MatrixFromQuaternion_RotatesLikeTheQuaternion()
    {
        var rotation = Quaternion.AxisAngle(Float3.Normalize(new Float3(1f, 2f, 3f)), 0.7f);
        var point = new Float3(1f, -2f, 0.5f);

        TestUtil.AssertClose(rotation * point, Float3x3.FromQuaternion(rotation) * point);
        TestUtil.AssertClose(rotation * point, (new Float4x4(rotation, Float3.Zero) * new Float4(point, 1f)).XYZ);
    }

    [Fact]
    public void SmoothDamp_GivesExpectedValues()
    {
        float currentVelocity = 0;
        Assert.Equal(4.129158f, Maths.SmoothDamp(current: 0, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(46.48283f, currentVelocity, precision: 4);
        Assert.Equal(57.46621f, Maths.SmoothDamp(current: 50, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(46.19836f, currentVelocity, precision: 4);
        Assert.Equal(7.207428f, Maths.SmoothDamp(current: 0, target: 100, ref currentVelocity, smoothTime: 10, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(43.93225f, currentVelocity, precision: 4);
        Assert.Equal(21.77090f, Maths.SmoothDamp(current: 0, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.33f), precision: 4);
        Assert.Equal(75.87174f, currentVelocity, precision: 4);
    }

    [Fact]
    public void SmoothDamp_WithMaxSpeedGivesExpectedValues()
    {
        float currentVelocity = 0;
        Assert.Equal(0.4129165f, Maths.SmoothDamp(current: 0, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: 10f, deltaTime: 0.16f), precision: 4);
        Assert.Equal(4.648283f, currentVelocity, precision: 4);
    }

    [Fact]
    public void SmoothDamp_DoesntOvershoot()
    {
        float currentVelocity = 50;
        Assert.Equal(100, Maths.SmoothDamp(current: 95, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(0, currentVelocity, precision: 4);
    }

    [Fact]
    public void SmoothDampAngle_GivesExpectedValues()
    {
        float currentVelocity = 0;
        Assert.Equal(357.5225f, Maths.SmoothDampDegrees(current: 0, target: 300, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(-27.889698f, currentVelocity, precision: 4);
        Assert.Equal(351.9063f, Maths.SmoothDampDegrees(current: 357.5225f, target: 300, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(-40.51225f, currentVelocity, precision: 4);
        Assert.Equal(345.0552f, Maths.SmoothDampDegrees(current: 351.9063f, target: 300, ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f), precision: 4);
        Assert.Equal(-44.13572f, currentVelocity, precision: 4);
    }

    [Fact]
    public void SmoothDampDouble_GivesExpectedValues()
    {
        double currentVelocity = 0;
        Assert.Equal(4.12916269, Maths.SmoothDamp(current: 0, target: 100, ref currentVelocity, smoothTime: 1, maxSpeed: double.PositiveInfinity, deltaTime: 0.16), precision: 8);
        Assert.Equal(46.48283021, currentVelocity, precision: 8);
    }

    [Fact]
    public void SmoothDampFloat3_GivesExpectedValues()
    {
        Float3 currentVelocity = Float3.Zero;
        Assert.Equal(new Float3(4.129158f, 0, 4.129158f), Maths.SmoothDamp(current: Float3.Zero, target: new Float3(100, 0, 100), ref currentVelocity, smoothTime: 1, maxSpeed: float.PositiveInfinity, deltaTime: 0.16f));
        Assert.Equal(new Float3(46.482834f, 0, 46.482834f), currentVelocity);

    }

    [Fact]
    public void Wrapping()
    {
        TestUtil.AssertClose(1f, Maths.Repeat(7f, 3f));
        TestUtil.AssertClose(2f, Maths.Repeat(-1f, 3f));
        TestUtil.AssertClose(1f, Maths.PingPong(5f, 3f));
        TestUtil.AssertClose(1f, Maths.PingPong(-1f, 3f));
        TestUtil.AssertClose(0.75f, Maths.Frac(-1.25f));
        TestUtil.AssertClose(-1f, Maths.FMod(-7f, 3f));
        TestUtil.AssertClose(0.75f, Maths.ModF(-1.25f, out float whole));
        Assert.Equal(-2f, whole);
    }

    [Fact]
    public void AnglesTakeTheShortWayRound()
    {
        const float Tenth = Maths.TwoPI / 10;

        TestUtil.AssertClose(-2 * Tenth, Maths.DeltaAngle(Tenth, 9 * Tenth));
        TestUtil.AssertClose(2 * Tenth, Maths.DeltaAngle(9 * Tenth, Tenth));
        TestUtil.AssertClose(0f, Maths.LerpAngle(Tenth, 9 * Tenth, 0.5f));
        TestUtil.AssertClose(MathF.PI, Maths.ToRadians(180f));
        TestUtil.AssertClose(180f, Maths.ToDegrees(MathF.PI));
        TestUtil.AssertClose(MathF.PI / 2, Maths.Atan2(1f, 0f));
    }

    [Fact]
    public void Interpolation()
    {
        Assert.Equal(15f, Maths.Lerp(10f, 20f, 0.5f));
        Assert.Equal(20f, Maths.Lerp(10f, 20f, 3f));
        Assert.Equal(40f, Maths.LerpUnclamped(10f, 20f, 3f));
        Assert.Equal(0.25f, Maths.InverseLerp(10f, 20f, 12.5f));
        Assert.Equal(0f, Maths.InverseLerp(10f, 10f, 12.5f));
        Assert.Equal(150f, Maths.Remap(0.5f, 0f, 1f, 100f, 200f));
        Assert.Equal(0.5f, Maths.Smoothstep(2f, 4f, 3f));
        Assert.Equal(0f, Maths.Smoothstep(2f, 4f, 1f));
        Assert.Equal(1f, Maths.Smoothstep(2f, 4f, 9f));
        TestUtil.AssertClose(10.4f, Maths.SmoothLerp(10f, 20f, 0.1202f), 0.01f);
    }

    [Fact]
    public void RoundingAndComparing()
    {
        Assert.Equal((-2, -1, -2), (Maths.FloorToInt(-1.5f), Maths.CeilToInt(-1.5f), Maths.RoundToInt(-1.6f)));
        Assert.Equal((-2f, -1f, 2f), (Maths.Floor(-1.5f), Maths.Ceiling(-1.5f), Maths.Round(1.6f)));
        Assert.Equal((0f, 1f, 1f), (Maths.Step(2f, 1f), Maths.Step(2f, 2f), Maths.Step(2f, 3f)));
        Assert.Equal((-1f, 0f, 1f), (Maths.Sign(-3f), Maths.Sign(0f), Maths.Sign(3f)));
        Assert.Equal((0f, 0.5f, 1f), (Maths.Saturate(-1f), Maths.Saturate(0.5f), Maths.Saturate(2f)));
        Assert.Equal((1, 2, 3), (Maths.Clamp(0, 1, 3), Maths.Clamp(2, 1, 3), Maths.Clamp(9, 1, 3)));
        Assert.True(Maths.Approximately(1000f, 1000.0005f));
        Assert.False(Maths.Approximately(1f, 1.0001f));
    }

    [Fact]
    public void PowersAndRoots()
    {
        TestUtil.AssertClose(8f, Maths.Pow(2f, 3f));
        TestUtil.AssertClose(8f, Maths.Exp2(3f));
        TestUtil.AssertClose(MathF.E, Maths.Exp(1f));
        TestUtil.AssertClose(1f, Maths.Log(MathF.E));
        TestUtil.AssertClose(3f, Maths.Sqrt(9f));
        TestUtil.AssertClose(0.5f, Maths.Rsqrt(4f));
    }

    [Fact]
    public void HalfLifeFactor_ClosesHalfTheGapEveryHalfLife()
    {
        TestUtil.AssertClose(0.5f, Maths.HalfLifeFactor(2f, 2f));
        TestUtil.AssertClose(0.75f, Maths.HalfLifeFactor(4f, 2f));
        Assert.Equal(1f, Maths.HalfLifeFactor(1f, 0f));
    }
}
