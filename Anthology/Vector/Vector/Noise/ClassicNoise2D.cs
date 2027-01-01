// This file is part of the Prowl Game Engine
// Ported from webgl-noise (https://github.com/stegu/webgl-noise), src/classicnoise2D.glsl.
// Copyright (c) 2011 Stefan Gustavson. All rights reserved.
// Distributed under the MIT License. See THIRD-PARTY-NOTICES.md in the project root.

namespace Prowl.Vector;

public static partial class Noise
{
    // Classic Perlin noise 2D
    public static float CNoise(Float2 position)
    {
        Float4 pi = Maths.Floor(position.XYXY) + new Float4(0.0f, 0.0f, 1.0f, 1.0f);
        Float4 pf = Maths.Frac(position.XYXY) - new Float4(0.0f, 0.0f, 1.0f, 1.0f);
        pi = Mod289(pi); // To avoid truncation effects in permutation
        Float4 ix = pi.XZXZ;
        Float4 iy = pi.YYWW;
        Float4 fx = pf.XZXZ;
        Float4 fy = pf.YYWW;

        Float4 i = Permute(Permute(ix) + iy);

        Float4 gx = Maths.Frac(i * (1.0f / 41.0f)) * 2.0f - 1.0f;
        Float4 gy = Maths.Abs(gx) - 0.5f;
        Float4 tx = Maths.Floor(gx + 0.5f);
        gx = gx - tx;

        Float2 g00 = new Float2(gx.X, gy.X);
        Float2 g10 = new Float2(gx.Y, gy.Y);
        Float2 g01 = new Float2(gx.Z, gy.Z);
        Float2 g11 = new Float2(gx.W, gy.W);

        Float4 norm = TaylorInvSqrt(new Float4(
            Float2.Dot(g00, g00),
            Float2.Dot(g01, g01),
            Float2.Dot(g10, g10),
            Float2.Dot(g11, g11)
        ));

        float n00 = norm.X * Float2.Dot(g00, new Float2(fx.X, fy.X));
        float n01 = norm.Y * Float2.Dot(g01, new Float2(fx.Z, fy.Z));
        float n10 = norm.Z * Float2.Dot(g10, new Float2(fx.Y, fy.Y));
        float n11 = norm.W * Float2.Dot(g11, new Float2(fx.W, fy.W));

        Float2 fade_xy = Fade(pf.XY);
        Float2 n_x = Maths.Lerp(new Float2(n00, n01), new Float2(n10, n11), fade_xy.X);
        float n_xy = Maths.Lerp(n_x.X, n_x.Y, fade_xy.Y);
        return 2.3f * n_xy;
    }

    // Classic Perlin noise 2D, periodic variant
    public static float PNoise(Float2 position, Float2 period)
    {
        Float4 pi = Maths.Floor(position.XYXY) + new Float4(0.0f, 0.0f, 1.0f, 1.0f);
        Float4 pf = Maths.Frac(position.XYXY) - new Float4(0.0f, 0.0f, 1.0f, 1.0f);
        pi = Mod(pi, period.XYXY); // To create noise with explicit period
        pi = Mod289(pi);        // To avoid truncation effects in permutation
        Float4 ix = pi.XZXZ;
        Float4 iy = pi.YYWW;
        Float4 fx = pf.XZXZ;
        Float4 fy = pf.YYWW;

        Float4 i = Permute(Permute(ix) + iy);

        Float4 gx = Maths.Frac(i * (1.0f / 41.0f)) * 2.0f - 1.0f;
        Float4 gy = Maths.Abs(gx) - 0.5f;
        Float4 tx = Maths.Floor(gx + 0.5f);
        gx = gx - tx;

        Float2 g00 = new Float2(gx.X, gy.X);
        Float2 g10 = new Float2(gx.Y, gy.Y);
        Float2 g01 = new Float2(gx.Z, gy.Z);
        Float2 g11 = new Float2(gx.W, gy.W);

        Float4 norm = TaylorInvSqrt(new Float4(
            Float2.Dot(g00, g00),
            Float2.Dot(g01, g01),
            Float2.Dot(g10, g10),
            Float2.Dot(g11, g11)
        ));

        float n00 = norm.X * Float2.Dot(g00, new Float2(fx.X, fy.X));
        float n01 = norm.Y * Float2.Dot(g01, new Float2(fx.Z, fy.Z));
        float n10 = norm.Z * Float2.Dot(g10, new Float2(fx.Y, fy.Y));
        float n11 = norm.W * Float2.Dot(g11, new Float2(fx.W, fy.W));

        Float2 fade_xy = Fade(pf.XY);
        Float2 n_x = Maths.Lerp(new Float2(n00, n01), new Float2(n10, n11), fade_xy.X);
        float n_xy = Maths.Lerp(n_x.X, n_x.Y, fade_xy.Y);
        return 2.3f * n_xy;
    }
}
