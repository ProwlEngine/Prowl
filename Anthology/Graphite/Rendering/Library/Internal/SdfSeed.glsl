// Measures the voxels near each triangle exactly: those of its bounds grown by a cell that lie within a cell of its
// plane, a run of columns along the axis its normal leans on most per thread. Mode 0 keeps the smallest squared
// distance per voxel in the flags, mode 1 writes the triangle that reached it.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    void main()
    {
        int s = sdfThread();
        if (s >= push.count) return;
        Sdf_SeedRun run = seeds[s];
        int t = run.tri;
        vec3 a = tris[t].a, b = tris[t].b, c = tris[t].c;
        Sdf_GridData g = grids[tris[t].grid];
        int w = run.axis, ua, va;
        sdfCrossAxes(w, ua, va);
        vec3 n = cross(b - a, c - a);

        // Along a column the plane distance changes by |n.w| / |n| a unit, so the band reaches this far either side
        float reach = sqrt(3.0) * g.cell * length(n) / abs(n[w]) * 1.0001;
        int w0 = run.w0w1 & 0xFFFF, w1 = run.w0w1 >> 16;
        int sw = sdfStride(g, w), su = sdfStride(g, ua), sv = sdfStride(g, va);
        for (int col = run.first; col < run.first + run.count; col++)
        {
            int u = run.u0 + col % run.uCount, v = run.v0 + col / run.uCount;
            float pu = g.origin[ua] + (float(u) + 0.5) * g.cell, pv = g.origin[va] + (float(v) + 0.5) * g.cell;
            float plane = a[w] - (n[ua] * (pu - a[ua]) + n[va] * (pv - a[va])) / n[w];
            int k0 = max(w0, int(ceil((plane - reach - g.origin[w]) / g.cell - 0.5)));
            int k1 = min(w1, int(floor((plane + reach - g.origin[w]) / g.cell - 0.5)));
            for (int k = k0; k <= k1; k++)
            {
                vec3 p;
                p[ua] = pu; p[va] = pv; p[w] = g.origin[w] + (float(k) + 0.5) * g.cell;
                uint d = floatBitsToUint(sdfDistanceSq(p, a, b, c));
                int i = g.offset + u * su + v * sv + k * sw;
                if (push.mode == 0) atomicMin(flags[i], d);
                else if (d <= flags[i]) closest[i] = uint(t);
            }
        }
    }
}
