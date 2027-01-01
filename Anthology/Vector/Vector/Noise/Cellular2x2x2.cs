// This file is part of the Prowl Game Engine
// Ported from webgl-noise (https://github.com/stegu/webgl-noise), src/cellular2x2x2.glsl.
// Copyright (c) Stefan Gustavson 2011-04-19. All rights reserved.
// Distributed under the MIT License. See THIRD-PARTY-NOTICES.md in the project root.

namespace Prowl.Vector;

public static partial class Noise
{
    // Cellular noise 2x2x2 search window
    // Returns F1 and F2 in a Float2
    // Faster than 3x3x3 but with some pattern artifacts
    public static Float2 Cellular2x2x2(Float3 position)
    {
        const float K = 0.142857142857f; // 1/7
        const float Ko = 0.428571428571f; // 1/2-K/2
        const float K2 = 0.020408163265306f; // 1/(7*7)
        const float Kz = 0.166666666667f; // 1/6
        const float Kzo = 0.416666666667f; // 1/2-1/6*2
        const float Jitter = 0.8f; // smaller jitter gives less errors in F2

        Float3 pi = Mod289(Maths.Floor(position));
        Float3 pf = Maths.Frac(position);
        Float4 pfx = pf.X + new Float4(0.0f, -1.0f, 0.0f, -1.0f);
        Float4 pfy = pf.Y + new Float4(0.0f, 0.0f, -1.0f, -1.0f);
        Float4 p = Permute(pi.X + new Float4(0.0f, 1.0f, 0.0f, 1.0f));
        p = Permute(p + pi.Y + new Float4(0.0f, 0.0f, 1.0f, 1.0f));
        Float4 p1 = Permute(p + pi.Z); // z+0
        Float4 p2 = Permute(p + pi.Z + new Float4(1.0f)); // z+1
        Float4 ox1 = Maths.Frac(p1 * K) - Ko;
        Float4 oy1 = Mod7(Maths.Floor(p1 * K)) * K - Ko;
        Float4 oz1 = Maths.Floor(p1 * K2) * Kz - Kzo; // p1 < 289 guaranteed
        Float4 ox2 = Maths.Frac(p2 * K) - Ko;
        Float4 oy2 = Mod7(Maths.Floor(p2 * K)) * K - Ko;
        Float4 oz2 = Maths.Floor(p2 * K2) * Kz - Kzo;
        Float4 dx1 = pfx + Jitter * ox1;
        Float4 dy1 = pfy + Jitter * oy1;
        Float4 dz1 = pf.Z + Jitter * oz1;
        Float4 dx2 = pfx + Jitter * ox2;
        Float4 dy2 = pfy + Jitter * oy2;
        Float4 dz2 = pf.Z - 1.0f + Jitter * oz2;
        Float4 d1 = dx1 * dx1 + dy1 * dy1 + dz1 * dz1; // z+0
        Float4 d2 = dx2 * dx2 + dy2 * dy2 + dz2 * dz2; // z+1

        // Sort out the two smallest distances (F1, F2)
        // Do it right and sort out both F1 and F2
        Float4 d = Maths.Min(d1, d2); // F1 is now in d
        d2 = Maths.Max(d1, d2); // Make sure we keep all candidates for F2
        d.XY = (d.X < d.Y) ? d.XY : d.YX; // Swap smallest to d.x
        d.XZ = (d.X < d.Z) ? d.XZ : d.ZX;
        d.XW = (d.X < d.W) ? d.XW : d.WX; // F1 is now in d.x
        d.YZW = Maths.Min(d.YZW, d2.YZW); // F2 now not in d2.yzw
        d.Y = Maths.Min(d.Y, d.Z); // nor in d.z
        d.Y = Maths.Min(d.Y, d.W); // nor in d.w
        d.Y = Maths.Min(d.Y, d2.X); // F2 is now in d.y
        return Maths.Sqrt(d.XY); // F1 and F2
    }
}
