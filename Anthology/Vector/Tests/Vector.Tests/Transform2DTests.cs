// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector.Spatial;

using Xunit;

namespace Prowl.Vector.Tests;

public class Transform2DTests
{
    private static readonly Transform2D s_transform =
        Transform2D.CreateTranslation(10, 20) * Transform2D.CreateRotation(90) * Transform2D.CreateScale(2, 3);

    private static void AssertClose(Transform2D expected, Transform2D actual)
    {
        TestUtil.AssertClose(new Float3(expected.A, expected.B, expected.C), new Float3(actual.A, actual.B, actual.C), 1e-3f);
        TestUtil.AssertClose(new Float3(expected.D, expected.E, expected.F), new Float3(actual.D, actual.E, actual.F), 1e-3f);
    }

    [Fact]
    public void TheRightHandSideIsAppliedFirst()
    {
        TestUtil.AssertClose(new Float2(7, 22), s_transform.TransformPoint(new Float2(1, 1)));
        TestUtil.AssertClose(new Float2(7, 22), s_transform * new Float2(1, 1));
        TestUtil.AssertClose(new Float2(-3, 2), s_transform.TransformDirection(new Float2(1, 1)));
        TestUtil.AssertClose(new Float3(7, 22, 5), Float4x4.TransformPoint(new Float3(1, 1, 5), s_transform.ToMatrix()));
    }

    [Fact]
    public void InverseGoesBack()
    {
        TestUtil.AssertClose(new Float2(1, 1), s_transform.InverseTransformPoint(new Float2(7, 22)));
        TestUtil.AssertClose(new Float2(1, 1), s_transform.InverseTransformDirection(new Float2(-3, 2)));
        AssertClose(Transform2D.Identity, s_transform * s_transform.Inverse());
        Assert.Equal(Transform2D.CreateTranslation(-1, -2), Transform2D.CreateTranslation(1, 2).Inverse());
        Assert.False(Transform2D.CreateScale(1, 0).IsInvertible);
        Assert.Equal(Transform2D.Identity, Transform2D.CreateScale(1, 0).Inverse());
    }

    [Fact]
    public void PartsCanBeReadAndChanged()
    {
        Assert.Equal(new Float2(10, 20), s_transform.Position);
        TestUtil.AssertClose(90f, s_transform.Rotation);
        TestUtil.AssertClose(new Float2(2, 3), s_transform.Scale);
        TestUtil.AssertClose(new Float2(0, 1), s_transform.Right);
        TestUtil.AssertClose(new Float2(-1, 0), s_transform.Up);

        Transform2D changed = s_transform;
        changed.Rotation = 0;
        AssertClose(Transform2D.CreateTranslation(10, 20) * Transform2D.CreateScale(2, 3), changed);
        changed.Scale = new Float2(5, 6);
        changed.Position = Float2.Zero;
        AssertClose(Transform2D.CreateScale(5, 6), changed);
    }

    [Theory]
    [InlineData(-2, 3)]
    [InlineData(2, -3)]
    public void AMirroredTransformStaysMirrored(float x, float y)
    {
        Transform2D mirrored = Transform2D.CreateRotation(30) * Transform2D.CreateScale(x, y), same = mirrored;
        same.Rotation = mirrored.Rotation;
        same.Scale = mirrored.Scale;

        AssertClose(mirrored, same);
    }

    [Fact]
    public void ChangesInPlace()
    {
        Transform2D t = Transform2D.CreateTranslation(1, 0);
        t.Rotate(90);
        t.Translate(new Float2(2, 0)); // Along its own X
        TestUtil.AssertClose(new Float2(1, 2), t.Position);
        t.AddScale(new Float2(2, 2));
        TestUtil.AssertClose(new Float2(2, 2), t.Scale);
        t.RotateAround(new Float2(1, 0), 90);
        TestUtil.AssertClose(new Float2(-1, 0), t.Position);
        t.ScaleAround(new Float2(1, 0), new Float2(2, 2));
        TestUtil.AssertClose(new Float2(-3, 0), t.Position);
        t.LookAt(new Float2(-3, 9));
        TestUtil.AssertClose(90f, t.Rotation);
        TestUtil.AssertClose(180f, t.GetAngleTo(new Float2(-9, 0)));
    }

    [Fact]
    public void SkewAndLerp()
    {
        TestUtil.AssertClose(new Float2(3, 2), Transform2D.CreateSkewX(45) * new Float2(1, 2));
        TestUtil.AssertClose(new Float2(1, 3), Transform2D.CreateSkewY(45) * new Float2(1, 2));
        TestUtil.AssertClose(new Float2(2, 2), Transform2D.CreateSkewX(45, new Float2(0, 1)) * new Float2(1, 2));
        TestUtil.AssertClose(new Float2(2, 3), Transform2D.CreateSkewY(45, new Float2(1, 0)) * new Float2(2, 2));
        Assert.Equal(Transform2D.CreateTranslation(1, 2), Transform2D.Lerp(Transform2D.Identity, Transform2D.CreateTranslation(2, 4), 0.5f));
        Assert.True(Transform2D.Identity.IsIdentity && Transform2D.CreateTranslation(1, 2).IsIdentityOrTranslation && !s_transform.IsIdentityOrTranslation);
    }
}
