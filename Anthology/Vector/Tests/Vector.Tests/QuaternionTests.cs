// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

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
}
