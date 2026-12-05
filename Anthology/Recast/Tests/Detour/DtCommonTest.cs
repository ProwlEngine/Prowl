/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j Copyright (c) 2015-2026 Piotr Piastucki piotr@jtilia.org
Prowl.Recast Copyright (c) 2023-2026 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using Prowl.Recast.Core.Numerics;

namespace Prowl.Recast.Detour.Tests;

public class DtCommonTest
{
    [Fact]
    public void TestVAdd()
    {
        RcVec3f v1 = new RcVec3f(1, 2, 3);
        RcVec3f v2 = new RcVec3f(4, 5, 6);

        RcVec3f result = RcVec3f.Add(v1, v2);

        Assert.Equal(5f, result.X, 0.001f);
        Assert.Equal(7f, result.Y, 0.001f);
        Assert.Equal(9f, result.Z, 0.001f);
    }

    [Fact]
    public void TestVSub()
    {
        RcVec3f v1 = new RcVec3f(5, 6, 7);
        RcVec3f v2 = new RcVec3f(1, 2, 3);

        RcVec3f result = RcVec3f.Subtract(v1, v2);

        Assert.Equal(4f, result.X, 0.001f);
        Assert.Equal(4f, result.Y, 0.001f);
        Assert.Equal(4f, result.Z, 0.001f);
    }

    [Fact]
    public void TestVCopy()
    {
        RcVec3f v = new RcVec3f(1, 2, 3);
        float[] result = new float[3];

        v.CopyTo(result);

        Assert.Equal(1f, result[0], 0.001f);
        Assert.Equal(2f, result[1], 0.001f);
        Assert.Equal(3f, result[2], 0.001f);
    }

    [Fact]
    public void TestVMad()
    {
        RcVec3f v1 = new RcVec3f(1, 2, 3);
        RcVec3f v2 = new RcVec3f(2, 3, 4);

        RcVec3f result = RcVec.Mad(v1, v2, 2.0f);

        Assert.Equal(5f, result.X, 0.001f);
        Assert.Equal(8f, result.Y, 0.001f);
        Assert.Equal(11f, result.Z, 0.001f);
    }

    [Fact]
    public void TestVDot2D()
    {
        RcVec3f v1 = new RcVec3f(1, 0, 0);
        RcVec3f v2 = new RcVec3f(1, 0, 0);

        float result = RcVec.Dot2(v1, v2);

        Assert.Equal(1f, result, 0.001f);
    }

    [Fact]
    public void TestVDot2DZeroVector()
    {
        RcVec3f v1 = new RcVec3f(1, 2, 3);

        float result = RcVec.Dot2(v1, RcVec3f.Zero);

        Assert.Equal(0f, result, 0.001f);
    }

    [Fact]
    public void TestVLen()
    {
        RcVec3f v = new RcVec3f(3, 4, 0);

        float result = v.Length();

        Assert.Equal(5f, result, 0.001f);
    }

    [Fact]
    public void TestVLenSqr()
    {
        RcVec3f v = new RcVec3f(3, 4, 0);

        float result = v.LengthSquared();

        Assert.Equal(25f, result, 0.001f);
    }

    [Fact]
    public void TestVDist()
    {
        RcVec3f v1 = RcVec3f.Zero;
        RcVec3f v2 = new RcVec3f(3, 4, 0);

        float result = RcVec3f.Distance(v1, v2);

        Assert.Equal(5f, result, 0.001f);
    }

    [Fact]
    public void TestVDist2DSqr()
    {
        RcVec3f v1 = RcVec3f.Zero;
        RcVec3f v2 = new RcVec3f(3, 0, 4);

        float result = RcVec.Dist2DSqr(v1, v2);

        Assert.Equal(25f, result, 0.001f);
    }

    [Fact]
    public void TestVNormalize()
    {
        RcVec3f v = new RcVec3f(3, 4, 0);

        v = RcVec3f.Normalize(v);

        Assert.Equal(0.6f, v.X, 0.001f);
        Assert.Equal(0.8f, v.Y, 0.001f);
        Assert.Equal(0f, v.Z, 0.001f);
    }

    [Fact]
    public void TestVLerp()
    {
        RcVec3f v1 = RcVec3f.Zero;
        RcVec3f v2 = new RcVec3f(10, 10, 10);

        RcVec3f result = RcVec3f.Lerp(v1, v2, 0.5f);

        Assert.Equal(5f, result.X, 0.001f);
        Assert.Equal(5f, result.Y, 0.001f);
        Assert.Equal(5f, result.Z, 0.001f);
    }

    [Fact]
    public void TestVLerpStart()
    {
        RcVec3f v1 = RcVec3f.Zero;
        RcVec3f v2 = new RcVec3f(10, 10, 10);

        RcVec3f result = RcVec3f.Lerp(v1, v2, 0.0f);

        Assert.Equal(0f, result.X, 0.001f);
        Assert.Equal(0f, result.Y, 0.001f);
        Assert.Equal(0f, result.Z, 0.001f);
    }

    [Fact]
    public void TestVLerpEnd()
    {
        RcVec3f v1 = RcVec3f.Zero;
        RcVec3f v2 = new RcVec3f(10, 10, 10);

        RcVec3f result = RcVec3f.Lerp(v1, v2, 1.0f);

        Assert.Equal(10f, result.X, 0.001f);
        Assert.Equal(10f, result.Y, 0.001f);
        Assert.Equal(10f, result.Z, 0.001f);
    }
}
