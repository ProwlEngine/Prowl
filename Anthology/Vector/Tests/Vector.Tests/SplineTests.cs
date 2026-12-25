// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;

using Xunit;

using SplineType = Prowl.Vector.Spline.SplineType;
using UpVectorMethod = Prowl.Vector.Spline.UpVectorMethod;

namespace Prowl.Vector.Tests;

public class SplineTests
{
    private static readonly Float3[] s_points = [new(0, 0, 0), new(2, 3, 1), new(5, 1, 2), new(6, -2, 0), new(4, -4, -3), new(1, -3, -2), new(-1, -1, 1)];

    public static TheoryData<SplineType, bool> Kinds()
    {
        var data = new TheoryData<SplineType, bool>();
        foreach (SplineType type in Enum.GetValues<SplineType>())
        {
            data.Add(type, false);
            if (type != SplineType.Bezier) data.Add(type, true);
        }

        return data;
    }

    private static Spline Create(SplineType type, bool closed = false) => new([.. s_points], type, closed);

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EndsAndSegments(SplineType type, bool closed)
    {
        Spline spline = Create(type, closed);
        int count = s_points.Length;

        Assert.Equal((type, closed) switch { (SplineType.Bezier, _) => 2, (SplineType.BSpline, false) => count - 3, (_, true) => count, _ => count - 1 }, spline.SegmentCount);
        if (type != SplineType.BSpline)
        {
            // Through the points, for a Bezier every third
            int step = type == SplineType.Bezier ? 3 : 1;
            for (int i = 0; i <= spline.SegmentCount; i++)
                TestUtil.AssertClose(s_points[i * step % count], spline.Evaluate(i / (float)spline.SegmentCount), 1e-3f);
        }

        if (closed) TestUtil.AssertClose(spline.Evaluate(0), spline.Evaluate(1), 1e-3f);
        Assert.Equal(spline.Evaluate(1), spline.Evaluate(2));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void DerivativeIsTheSlope(SplineType type, bool closed)
    {
        Spline spline = Create(type, closed);
        foreach (float t in (float[])[0.03f, 0.21f, 0.4f, 0.62f, 0.95f])
            TestUtil.AssertClose((spline.Evaluate(t + 0.005f) - spline.Evaluate(t - 0.005f)) / 0.01f, spline.EvaluateDerivative(t), 0.2f);

        // Up to the very end
        TestUtil.AssertClose((spline.Evaluate(1) - spline.Evaluate(0.999f)) / 0.001f, spline.EvaluateDerivative(1), 0.3f);
    }

    [Fact]
    public void CatmullRomTension()
    {
        // The slope at a point is that between its neighbours, which a tension of one takes away
        Float3 slope = (s_points[3] - s_points[1]) / 2 * 6;

        TestUtil.AssertClose(slope, Create(SplineType.CatmullRom).EvaluateDerivative(2 / 6f), 1e-3f);
        TestUtil.AssertClose(slope / 2, Spline.CreateCatmullRom(s_points, tension: 0.5f).EvaluateDerivative(2 / 6f), 1e-3f);
        TestUtil.AssertClose(Float3.Zero, Spline.CreateCatmullRom(s_points, tension: 1).EvaluateDerivative(2 / 6f), 1e-3f);
    }

    [Fact]
    public void HelixHasItsCurvatureAndTorsion()
    {
        // A radius of 2 and a pitch of 2π: 2 / (2² + 1²) and 1 / (2² + 1²)
        Float3 At(float a) => new(2 * MathF.Cos(a), 2 * MathF.Sin(a), a);
        Float3 Slope(float a) => new(-2 * MathF.Sin(a), 2 * MathF.Cos(a), 1);
        var spline = Spline.CreateHermiteWithTangents([At(0), At(0.5f), At(1)], [Slope(0) / 2, Slope(0.5f) / 2, Slope(1) / 2]);
        Spline.SplineFrame frame = spline.EvaluateFrame(0.25f, UpVectorMethod.FrenetFrame);

        TestUtil.AssertClose(0.4f, frame.Curvature, 0.02f);
        TestUtil.AssertClose(0.2f, frame.Torsion, 0.02f);
        TestUtil.AssertClose(new Float3(-MathF.Cos(0.25f), -MathF.Sin(0.25f), 0), frame.Up, 0.02f);
    }

    [Theory]
    [InlineData(UpVectorMethod.FixedWorldUp)]
    [InlineData(UpVectorMethod.FrenetFrame)]
    [InlineData(UpVectorMethod.Custom)]
    public void FramesAreRotations(UpVectorMethod method)
    {
        Spline curve = Create(SplineType.CatmullRom), up = Spline.CreateLinear([Float3.Zero, Float3.UnitY]), still = Spline.CreateLinear([Float3.One, Float3.One]);
        curve.SetCustomUpVectors([Float3.UnitX, Float3.UnitY]);
        up.SetCustomUpVectors([Float3.UnitY]);

        foreach (Spline.SplineFrame frame in curve.EvaluateFrames(5, method).Append(up.EvaluateFrame(0.5f, method)).Append(still.EvaluateFrame(0.5f, method)))
        {
            TestUtil.AssertClose(1f, Float3.Length(frame.Forward));
            TestUtil.AssertClose(1f, Float3.Length(frame.Up));
            TestUtil.AssertClose(0f, Float3.Dot(frame.Forward, frame.Up));
            TestUtil.AssertClose(Float3.Cross(frame.Up, frame.Forward), frame.Right);
            TestUtil.AssertClose(Float4x4.TransformPoint(new Float3(1, 2, 3), Spline.FrameToMatrix(frame)), Spline.TransformByFrame(frame, new Float3(1, 2, 3)));
        }
    }

    [Fact]
    public void UpVectors()
    {
        // Along +Z with +Y up is the way everything else faces
        var line = Spline.CreateLinear([Float3.Zero, Float3.UnitZ]);
        Assert.Equal((Float3.UnitX, Float3.UnitY), (line.EvaluateFrame(0.5f).Right, line.EvaluateFrame(0.5f).Up));
        line.SetWorldUpVector(Float3.UnitX);
        TestUtil.AssertClose(Float3.UnitX, line.EvaluateFrame(0.5f).Up);

        // More than a quarter turn apart
        line.SetCustomUpVectors([Float3.UnitX, new Float3(-1, 1, 0) / MathF.Sqrt(2)]);
        TestUtil.AssertClose(new Float3(-1, 1, 0) / MathF.Sqrt(2), line.EvaluateFrame(1, UpVectorMethod.Custom).Up);
        TestUtil.AssertClose(new Float3(MathF.Cos(Maths.PI * 3 / 8), MathF.Sin(Maths.PI * 3 / 8), 0), line.EvaluateFrame(0.5f, UpVectorMethod.Custom).Up);

        // Round a loop there is one for each point, back to the first
        var loop = Spline.CreateLinear([Float3.Zero, Float3.UnitX, Float3.UnitZ], closed: true);
        loop.SetCustomUpVectors([Float3.UnitY, -Float3.UnitY, Float3.UnitY]);
        TestUtil.AssertClose(-Float3.UnitY, loop.EvaluateFrame(1 / 3f, UpVectorMethod.Custom).Up, 1e-3f);
        TestUtil.AssertClose(Float3.UnitY, loop.EvaluateFrame(1, UpVectorMethod.Custom).Up);

        // Except for a Bezier, which ends on its last point
        var bezier = new Spline([Float3.Zero, Float3.UnitZ, Float3.UnitZ * 2, Float3.UnitZ * 3], SplineType.Bezier, closed: true);
        bezier.SetCustomUpVectors([Float3.UnitY, Float3.UnitY, Float3.UnitX, Float3.UnitX]);
        TestUtil.AssertClose(Float3.UnitX, bezier.EvaluateFrame(1, UpVectorMethod.Custom).Up);
    }

    [Fact]
    public void Lengths()
    {
        var line = Spline.CreateLinear([Float3.Zero, new Float3(1, 0, 0), new Float3(1, 3, 0)]);

        TestUtil.AssertClose(4f, line.GetLength(), 1e-3f);
        TestUtil.AssertClose(0.51f, line.GetLengthUpToParameter(0.255f), 1e-3f);
        TestUtil.AssertClose(0.255f, line.GetParameterAtLength(0.51f), 1e-3f);
        TestUtil.AssertClose(new Float3(1, 1, 0), line.SampleUniformLength(3)[1], 1e-3f);
        TestUtil.AssertClose(new Float3(1, 0, 0), line.SampleUniform(3)[1]);
        Assert.Equal((0f, 1f), (line.GetParameterAtLength(-1), line.GetParameterAtLength(9)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ClosestPointIsTheClosest(SplineType type, bool closed)
    {
        Spline spline = Create(type, closed);
        var random = new Random(1);
        for (int i = 0; i < 20; i++)
        {
            Float3 from = new Float3(random.NextSingle() - 0.4f, random.NextSingle() - 0.6f, random.NextSingle() - 0.5f) * 12;
            float best = spline.SampleUniform(2001).Min(p => Float3.Distance(p, from));
            (Float3 point, float t) = spline.GetClosestPoint(from);

            Assert.Equal(spline.Evaluate(t), point);
            Assert.True(Float3.Distance(point, from) <= best + 2e-3f, $"{Float3.Distance(point, from)} but {best} is possible");
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ReversedGoesTheOtherWay(SplineType type, bool closed)
    {
        Spline spline = Create(type, closed);
        spline.SetCustomUpVectors([Float3.UnitX, Float3.UnitY]);
        Spline reversed = spline.Reversed();

        Assert.Equal(s_points, spline.ControlPoints);
        Assert.Equal(s_points.Reverse(), reversed.ControlPoints);
        Assert.Equal(Float3.UnitY, reversed.CustomUpVectors![0]);
        Assert.Equal(Float3.UnitX, spline.CustomUpVectors![0]);
        if (closed) return;
        TestUtil.AssertClose(spline.Evaluate(0.3f), reversed.Evaluate(0.7f), 1e-3f);
        TestUtil.AssertClose(-spline.EvaluateDerivative(0.3f), reversed.EvaluateDerivative(0.7f), 1e-2f);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void SubdividingKeepsTheCurve(SplineType type, bool closed)
    {
        Spline spline = Create(type, closed), divided = spline;
        divided.Subdivide(2);

        Assert.Equal(spline.SegmentCount * 3, divided.SegmentCount);
        // A Catmull-Rom only goes through the same points
        float eps = type == SplineType.CatmullRom ? 0.2f : 1e-3f;
        for (int i = 0; i <= 50; i++)
            TestUtil.AssertClose(spline.Evaluate(i / 50f), divided.Evaluate(i / 50f), eps);
    }

    [Fact]
    public void ControlPointsCanBeChanged()
    {
        var spline = Spline.CreateHermite([Float3.Zero, Float3.UnitX]);
        spline.AddControlPoint(new Float3(4, 0, 0));
        spline.InsertControlPoint(2, new Float3(2, 2, 0));
        Assert.Equal([Float3.Zero, Float3.UnitX, new Float3(2, 2, 0), new Float3(4, 0, 0)], spline.ControlPoints);
        Assert.Equal(new Float3(1, 1, 0), spline.GetTangent(1));

        spline.RemoveControlPoint(2);
        Assert.Equal(new Float3(2, 0, 0), spline.GetTangent(1));
        spline.SetTangent(1, Float3.UnitY);
        Assert.Equal(Float3.UnitY, spline.GetTangent(1));
        TestUtil.AssertClose(Float3.UnitY * 2, spline.EvaluateDerivative(0.5f));
        Assert.Throws<ArgumentOutOfRangeException>(() => spline.RemoveControlPoint(3));

        Spline loop = Create(SplineType.CatmullRom, closed: true);
        TestUtil.AssertClose((s_points[3] - s_points[1]) / 2 * 7, loop.GetTangent(2), 1e-2f);
    }

    [Fact]
    public void SmoothAndBounds()
    {
        var spline = Spline.CreateLinear([Float3.Zero, new Float3(1, 3, 0), new Float3(2, 0, 0)]);
        Assert.Equal(new AABB(0, 0, 0, 2, 3, 0), spline.GetBounds());
        spline.Smooth(1, 1);
        TestUtil.AssertClose(new Float3(1, 1, 0), spline.ControlPoints[1]);
    }

    [Fact]
    public void ArcAndHelix()
    {
        var arc = Spline.CreateCircularArc(Float3.One, 2, 0, Maths.PI);
        Assert.All(arc.SampleUniform(33), p => TestUtil.AssertClose(2f, Float3.Distance(p, Float3.One), 0.01f));
        TestUtil.AssertClose(new Float3(-1, 1, 1), arc.Evaluate(1));
        TestUtil.AssertClose(new Float3(3, 1, 7), Spline.CreateHelix(Float3.One, 2, 3, 2).Evaluate(1), 1e-3f);
        Assert.Throws<ArgumentException>(() => Spline.CreateBezier([Float3.Zero, Float3.One]));
    }

    [Fact]
    public void Equality()
    {
        Spline a = Create(SplineType.Hermite), b = Create(SplineType.Hermite);
        Assert.True(a.Equals(b) && a.GetHashCode() == b.GetHashCode());
        Assert.False(a.Equals(a.Reversed()) || a.Equals(Create(SplineType.Linear)));
    }
}
