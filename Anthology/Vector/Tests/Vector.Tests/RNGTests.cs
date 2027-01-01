// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;
using System.Threading;

using Xunit;

namespace Prowl.Vector.Tests;

public class RNGTests
{
    [Fact]
    public void Shared_IsTheSameGeneratorWithinAThread()
    {
        Assert.Same(RNG.Shared, RNG.Shared);
    }

    [Fact]
    public void Shared_IsADifferentlySeededGeneratorOnEachThread()
    {
        // Verify that each thread gets a differently seeded generator.
        RNG? first = null, second = null;
        double firstValue = 0, secondValue = 0;
        using Barrier start = new(2);
        Thread a = new(() => { start.SignalAndWait(); first = RNG.Shared; firstValue = first.NextDouble(); });
        Thread b = new(() => { start.SignalAndWait(); second = RNG.Shared; secondValue = second.NextDouble(); });
        a.Start();
        b.Start();
        a.Join();
        b.Join();

        Assert.NotNull(first);
        Assert.NotSame(first, second);
        Assert.NotSame(first, RNG.Shared);
        Assert.NotEqual(firstValue, secondValue);
    }

    [Fact]
    public void ASeedAlwaysGivesTheSameSequence()
    {
        var rng = new RNG(5);
        (float, float) first = (rng.NextGaussian(), rng.NextFloat());
        rng.SetSeed(5);

        Assert.Equal(first, (rng.NextGaussian(), rng.NextFloat()));
        Assert.NotEqual(new RNG(5).NextLong(), new RNG(6).NextLong());
    }

    [Fact]
    public void WholeNumberRangesReachBothEnds()
    {
        var rng = new RNG(1);
        int[] counts = new int[4];
        for (int i = 0; i < 1000; i++)
        {
            counts[rng.Range(-1, 2) + 1]++;
            counts[(int)rng.Range(1u, 4u) - 1]++;
            counts[(int)rng.Range(5_000_000_000_000_000_001L, 5_000_000_000_000_000_004L) % 10 % 4]++;
        }

        Assert.All(counts, count => Assert.InRange(count, 650, 850));
        Assert.Equal((7, 7u, 7L), (rng.Range(7, 7), rng.Range(7u, 7u), rng.Range(7L, 7L)));
        Assert.Throws<ArgumentException>(() => rng.Range(2, 1));
    }

    [Fact]
    public void WideRangesStayInRange()
    {
        var rng = new RNG(1);
        int negative = 0;
        for (int i = 0; i < 200; i++)
        {
            Assert.InRange(rng.Range(-2_000_000_000, 2_000_000_000), -2_000_000_000, 2_000_000_000);
            Assert.InRange(rng.Range(long.MinValue + 1, long.MaxValue - 1), long.MinValue + 1, long.MaxValue - 1);
            if (rng.Range(int.MinValue, int.MaxValue) < 0) negative++;
            if (rng.Range(long.MinValue, long.MaxValue) < 0) negative++;
            if (rng.Range(uint.MinValue, uint.MaxValue) < 1u << 31) negative++;
        }

        Assert.InRange(negative, 230, 370);
    }

    [Fact]
    public void FractionsStayInRange()
    {
        var rng = new RNG(1);
        for (int i = 0; i < 500; i++)
        {
            Assert.InRange(rng.NextFloat(), 0f, 1f);
            Assert.InRange(rng.NextDouble(), 0.0, 1.0);
            Assert.InRange(rng.Range(-3f, 2f), -3f, 2f);
            Assert.InRange(rng.Range(-3.0, 2.0), -3.0, 2.0);
            Assert.InRange(rng.NextAngle(), 0f, 2 * Maths.PI);
            Assert.InRange(rng.NextAngleDegrees(), 0f, 360f);
            Assert.True(rng.NextInt() >= 0 && rng.NextLong() >= 0);
            Assert.True(rng.NextExponential() >= 0);
            Float4 v = rng.Range(new Float4(1, 2, 3, 4), new Float4(2, 3, 4, 5));
            Assert.Equal(new Float4(1, 2, 3, 4), Maths.Floor(v));
        }
    }

    [Fact]
    public void ChancesOfNeverAndAlways()
    {
        var rng = new RNG(1);
        int yes = 0;
        for (int i = 0; i < 2000; i++)
        {
            Assert.True(rng.Chance(1f) && rng.Chance(1.0) && !rng.Chance(0f) && !rng.Chance(0.0));
            if (rng.Chance(0.25f)) yes++;
        }

        Assert.InRange(yes, 420, 580);
    }

    [Fact]
    public void WeightedChoiceFollowsTheWeights()
    {
        var rng = new RNG(1);
        int[] counts = new int[4];
        for (int i = 0; i < 1000; i++) counts[rng.WeightedChoice([0, 1, 3, 0])]++;

        Assert.Equal((0, 0), (counts[0], counts[3]));
        Assert.InRange(counts[2], 700, 800);
        Assert.Throws<ArgumentException>(() => rng.WeightedChoice([0, 0]));
        Assert.Throws<ArgumentException>(() => rng.WeightedChoice([1, -1]));
    }

    [Fact]
    public void PointsOnAndInCirclesAndSpheres()
    {
        var rng = new RNG(1);
        Float3 sum = Float3.Zero;
        int inner = 0;
        for (int i = 0; i < 2000; i++)
        {
            TestUtil.AssertClose(1f, Float2.Length(rng.OnUnitCircle()));
            Float3 on = rng.OnUnitSphere();
            TestUtil.AssertClose(1f, Float3.Length(on));
            sum += on;
            Assert.True(Float2.Length(rng.InsideUnitCircle()) <= 1.0001f);
            float radius = Float3.Length(rng.InsideUnitSphere());
            Assert.True(radius <= 1.0001f);
            if (radius < 0.5f) inner++;
        }

        Assert.True(Float3.Length(sum) / 2000 < 0.05f);
        Assert.InRange(inner, 200, 300); // An eighth of the volume
    }

    [Fact]
    public void GaussianHasTheMeanAndDeviation()
    {
        var rng = new RNG(1);
        float[] values = Enumerable.Range(0, 5000).Select(_ => rng.NextGaussian(3, 2)).ToArray();
        float mean = values.Average();

        TestUtil.AssertClose(3f, mean, 0.1f);
        TestUtil.AssertClose(2f, MathF.Sqrt(values.Average(v => (v - mean) * (v - mean))), 0.1f);
    }

    [Fact]
    public void ArraysAndText()
    {
        var rng = new RNG(1);
        int[] array = Enumerable.Range(0, 20).ToArray(), shuffled = rng.Shuffled(array);
        byte[] bytes = new byte[13];
        rng.NextBytes(bytes);

        Assert.Equal(Enumerable.Range(0, 20), array);
        Assert.NotEqual(array, shuffled);
        Assert.Equal(array, shuffled.Order());
        Assert.Contains(rng.Choice(array), array);
        Assert.True(bytes.Count(b => b != 0) > 8);
        Assert.Matches("^[ab]{9}$", rng.NextString(9, "ab"));
    }

    [Fact]
    public void ColorsInHSV()
    {
        var rng = new RNG(1);
        for (int i = 0; i < 100; i++)
        {
            Float4 hsv = Color.RGBToHSV(rng.NextColorHSV(new Float2(0.2f, 0.4f), new Float2(0.5f, 0.6f), new Float2(0.7f, 0.8f)));
            Assert.InRange(hsv.X, 71.9f, 144.1f);
            Assert.InRange(hsv.Y, 0.499f, 0.601f);
            Assert.InRange(hsv.Z, 0.699f, 0.801f);
        }
    }
}
