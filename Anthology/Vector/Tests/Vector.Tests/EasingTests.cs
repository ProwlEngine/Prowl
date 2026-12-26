// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Xunit;

namespace Prowl.Vector.Tests;

public class EasingTests
{
    public static IEnumerable<object[]> Eases()
    {
        foreach (Ease ease in Enum.GetValues<Ease>()) yield return [ease];
    }

    [Theory]
    [MemberData(nameof(Eases))]
    public void EveryCurveJoinsUp(Ease ease)
    {
        float In(float t) => Easing.Evaluate(ease, EaseDirection.In, t);
        float Out(float t) => Easing.Evaluate(ease, EaseDirection.Out, t);
        float InOut(float t) => Easing.Evaluate(ease, EaseDirection.InOut, t);

        TestUtil.AssertClose(new Float3(0, 0, 0), new Float3(In(0), Out(0), InOut(0)));
        TestUtil.AssertClose(new Float3(1, 1, 1), new Float3(In(1), Out(1), InOut(1)));
        TestUtil.AssertClose(0.5f, InOut(0.5f), 1e-3f);
        TestUtil.AssertClose(InOut(0.4999f), InOut(0.5001f), 0.03f); // Circ is upright there

        foreach (float t in (float[])[0.1f, 0.3f, 0.45f, 0.8f])
        {
            // Out is in turned round, and in-out is one then the other. Back and elastic use a different overshoot for that.
            TestUtil.AssertClose(1 - In(1 - t), Out(t), 1e-3f);
            TestUtil.AssertClose(1 - InOut(1 - t), InOut(t), 1e-3f);
            if (t < 0.5f && ease is not (Ease.Back or Ease.Elastic)) TestUtil.AssertClose(In(2 * t) / 2, InOut(t), 1e-3f);
        }
    }

    [Fact]
    public void KnownValues()
    {
        Assert.Equal((0.0625f, 0.015625f), (Easing.EaseIn(0.25f), Easing.CubicIn(0.25f)));
        TestUtil.AssertClose(1 - MathF.Sqrt(0.5f), Easing.SineIn(0.5f));
        TestUtil.AssertClose(1 - MathF.Sqrt(0.75f), Easing.CircIn(0.5f));
        Assert.True(Easing.BackIn(0.3f) < 0 && Easing.BackOut(0.7f) > 1);
        Assert.Equal((0f, 1f), (Easing.Step(0.4f), Easing.Step(0.6f)));
        foreach (Func<float, float> smooth in (Func<float, float>[])[Easing.SmoothStep, Easing.SmootherStep])
            Assert.Equal((0f, 0.5f, 1f), (smooth(-1), smooth(0.5f), smooth(2)));
        Assert.Equal((0f, 1f), (Easing.Spring(0), Easing.Spring(1)));
        Assert.True(Easing.Spring(0.17f) > 1);
        Assert.InRange(Easing.Spring(0.17f, 1), 0.5f, 1f);
    }
}
