// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Vector.Spatial;

using Xunit;

namespace Prowl.Vector.Tests;

public class Transform3DTests
{
    private static readonly Transform3D s_transform = new(new Float3(1, 2, 3), Quaternion.FromEuler(20, 40, 60), new Float3(2, 3, 4));

    [Fact]
    public void WorldAndLocal()
    {
        var p = new Float3(5, -6, 7);

        TestUtil.AssertClose(Float4x4.TransformPoint(p, s_transform.ToMatrix()), s_transform.TransformPoint(p), 1e-3f);
        TestUtil.AssertClose(p, s_transform.InverseTransformPoint(s_transform.TransformPoint(p)), 1e-3f);
        TestUtil.AssertClose(s_transform.Rotation * p, s_transform.TransformDirection(p));
        TestUtil.AssertClose(p, s_transform.InverseTransformDirection(s_transform.TransformDirection(p)));
        TestUtil.AssertClose(s_transform.TransformPoint(p) - s_transform.Position, s_transform.TransformVector(p), 1e-3f);
        TestUtil.AssertClose(p, s_transform.InverseTransformVector(s_transform.TransformVector(p)), 1e-3f);
        TestUtil.AssertClose(Float3.Cross(s_transform.Up, s_transform.Forward), s_transform.Right);
    }

    [Fact]
    public void InverseMatrixUndoesTheMatrix()
        => Assert.All((s_transform.ToInverseMatrix() * s_transform.ToMatrix()).ToArray().Zip(Float4x4.Identity.ToArray()), p => TestUtil.AssertClose(p.Second, p.First));

    [Theory]
    [InlineData(2, 3, 4)]
    [InlineData(-2, 3, 4)]
    [InlineData(2, 0, 4)] // Flattened, which keeps no trace of that axis but the other two give it away
    [InlineData(0, 3, 4)]
    [InlineData(2, 3, 0)]
    public void FromMatrixGivesBackTheParts(float x, float y, float z)
    {
        Transform3D transform = s_transform;
        transform.Scale = new Float3(x, y, z);
        Transform3D back = Transform3D.FromMatrix(transform.ToMatrix());

        TestUtil.AssertClose(transform.Position, back.Position);
        TestUtil.AssertClose(transform.Scale, back.Scale);
        TestUtil.AssertClose(transform.Forward, back.Forward);
        TestUtil.AssertClose(transform.Up, back.Up);
    }

    [Theory]
    [InlineData(2, 0, 0)]
    [InlineData(0, 3, 0)]
    [InlineData(0, 0, 4)]
    [InlineData(0, 0, 0)]
    public void FromMatrixOfALineOrAPointIsStillARotation(float x, float y, float z)
    {
        Transform3D transform = s_transform;
        transform.Scale = new Float3(x, y, z);
        Transform3D back = Transform3D.FromMatrix(transform.ToMatrix());

        TestUtil.AssertClose(1f, Quaternion.Length(back.Rotation));
        TestUtil.AssertClose(transform.TransformPoint(Float3.One), back.TransformPoint(Float3.One));
    }

    [Fact]
    public void ChangesInPlace()
    {
        var t = new Transform3D(Float3.UnitX, Quaternion.RotateY(Maths.PI / 2), Float3.One);
        t.Translate(Float3.UnitZ);
        TestUtil.AssertClose(new Float3(2, 0, 0), t.Position);
        t.Translate(Float3.UnitZ, relativeToSelf: false);
        TestUtil.AssertClose(new Float3(2, 0, 1), t.Position);
        t.Rotate(new Float3(0, 90, 0));
        TestUtil.AssertClose(-Float3.UnitZ, t.Forward);
        t.Rotate(new Float3(90, 0, 0), relativeToSelf: false);
        TestUtil.AssertClose(Float3.UnitY, t.Forward);
        t.RotateAround(new Float3(2, 0, 0), new Float3(0, 5, 0), 90);
        TestUtil.AssertClose(new Float3(3, 0, 0), t.Position);
        t.LookAt(new Float3(3, 0, -9), Float3.UnitY);
        TestUtil.AssertClose(-Float3.UnitZ, t.Forward);
        t.EulerAngles = new Float3(0, 30, 0);
        TestUtil.AssertClose(new Float3(0, 30, 0), t.EulerAngles, 1e-3f);
    }

    [Fact]
    public void LerpBlendsEachPart()
    {
        Transform3D middle = Transform3D.Lerp(Transform3D.Identity, new Transform3D(new Float3(2, 4, 6), Quaternion.RotateY(1f), new Float3(3)), 0.5f);

        TestUtil.AssertClose(new Float3(1, 2, 3), middle.Position);
        TestUtil.AssertClose(new Float3(2), middle.Scale);
        TestUtil.AssertClose(Quaternion.RotateY(0.5f) * Float3.UnitX, middle.Right);
    }
}
