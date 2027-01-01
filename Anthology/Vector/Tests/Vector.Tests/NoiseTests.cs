// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Xunit;

namespace Prowl.Vector.Tests;

public class NoiseTests
{
    /// <summary>Checks that noise stays in range, uses most of it, and has no jumps.</summary>
    private static void Check(Func<Float4, float> noise, float limit = 1.05f)
    {
        var random = new Random(1);
        float min = float.MaxValue, max = float.MinValue;
        for (int i = 0; i < 2000; i++)
        {
            Float4 p = new Float4(random.NextSingle(), random.NextSingle(), random.NextSingle(), random.NextSingle()) * 40 - new Float4(20);
            float value = noise(p);
            min = Math.Min(min, value);
            max = Math.Max(max, value);
            TestUtil.AssertClose(value, noise(p + new Float4(1e-3f)), 0.05f);
        }

        Assert.InRange(min, -limit, -0.4f);
        Assert.InRange(max, 0.4f, limit);
    }

    [Fact]
    public void GradientNoiseIsSmoothAndInRange()
    {
        Check(p => Noise.CNoise(p.XY));
        Check(p => Noise.CNoise(p.XYZ));
        Check(p => Noise.CNoise(p));
        Check(p => Noise.SNoise(p.XY));
        Check(p => Noise.SNoise(p.XYZ));
        Check(p => Noise.SNoise(p));
        Check(p => Noise.SRNoise(p.XY, 0.5f));
        Check(p => Noise.Psrd_SNoise(p.XY));
    }

    [Fact]
    public void PeriodicNoiseRepeats()
    {
        Float4 p = new(1.3f, 2.6f, 0.4f, 3.7f), period = new(4, 6, 8, 10);

        Check(q => Noise.PNoise(q.XY, period.XY));
        Check(q => Noise.PNoise(q.XYZ, period.XYZ));
        Check(q => Noise.PNoise(q, period));
        Check(q => Noise.Psrd_PSNoise(q.XY, period.XY));
        for (int axis = 0; axis < 4; axis++)
        {
            Float4 next = p;
            next[axis] += period[axis];
            TestUtil.AssertClose(Noise.PNoise(p, period), Noise.PNoise(next, period), 1e-3f);
            if (axis < 3) TestUtil.AssertClose(Noise.PNoise(p.XYZ, period.XYZ), Noise.PNoise(next.XYZ, period.XYZ), 1e-3f);
            if (axis > 1) continue;
            TestUtil.AssertClose(Noise.PNoise(p.XY, period.XY), Noise.PNoise(next.XY, period.XY), 1e-3f);
            TestUtil.AssertClose(Noise.Psrd_PSRNoise(p.XY, period.XY, 0.5f), Noise.Psrd_PSRNoise(next.XY, period.XY, 0.5f), 1e-3f);
        }
    }

    [Fact]
    public void GradientsAreTheSlope()
    {
        const float H = 0.01f;
        Float2 x = new(H, 0), y = new(0, H);
        void CheckSlope(Func<Float2, float> noise, Func<Float2, Float3> withGradient)
        {
            foreach (Float2 p in (Float2[])[new(1.3f, 2.6f), new(-4.1f, 0.2f), new(7.7f, 3.4f)])
            {
                Float3 result = withGradient(p);
                TestUtil.AssertClose(noise(p), result.X, 1e-3f);
                TestUtil.AssertClose(new Float2(noise(p + x) - noise(p - x), noise(p + y) - noise(p - y)) / (2 * H), result.YZ, 0.03f);
            }
        }

        var period = new Float2(4, 6);
        CheckSlope(p => Noise.Psrd_PSRNoise(p, period, 0.5f), p => Noise.Psrd_PSRDNoise(p, period, 0.5f));
        CheckSlope(p => Noise.Psrd_PSNoise(p, period), p => Noise.Psrd_PSDNoise(p, period));
        CheckSlope(p => Noise.SRNoise(p, 0.5f), p => Noise.Psrd_SRDNoise(p, 0.5f));
        CheckSlope(p => Noise.Psrd_SNoise(p), p => Noise.Psrd_SDNoise(p));

        var at = new Float3(1.3f, 2.6f, -0.4f);
        TestUtil.AssertClose(Noise.SNoise(at), Noise.SNoise(at, out Float3 gradient));
        for (int axis = 0; axis < 3; axis++)
        {
            Float3 step = Float3.Zero;
            step[axis] = H;
            TestUtil.AssertClose((Noise.SNoise(at + step) - Noise.SNoise(at - step)) / (2 * H), gradient[axis], 0.03f);
        }
    }

    [Fact]
    public void CellularGivesTheTwoNearestDistances()
    {
        var random = new Random(1);
        foreach (Func<Float3, Float2> cellular in (Func<Float3, Float2>[])[p => Noise.Cellular2D(p.XY), p => Noise.Cellular2x2(p.XY), p => Noise.Cellular2x2x2(p), p => Noise.Cellular3D(p)])
        {
            float max = 0;
            for (int i = 0; i < 1000; i++)
            {
                Float3 p = new Float3(random.NextSingle(), random.NextSingle(), random.NextSingle()) * 40;
                Float2 f = cellular(p);
                Assert.True(f.X >= 0 && f.X <= f.Y && f.X < 1.5f, $"{f} at {p}");
                max = Math.Max(max, f.X);
            }

            Assert.True(max > 0.5f);
        }
    }
}
