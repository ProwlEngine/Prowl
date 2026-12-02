// Each triangle counts a crossing, in the axis's byte of the flags, on the first voxel past where it crosses each column
// along the axis. Columns sit a hair off the voxel centres, by a different amount across each axis, so a ray never runs
// along a shared edge.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    const float JITTER_U = 1.234e-3;
    const float JITTER_V = 3.917e-3;

    void main()
    {
        int t = sdfThread();
        if (t >= push.count) return;
        vec3 a = tris[t].a, b = tris[t].b, c = tris[t].c;
        Sdf_GridData g = grids[tris[t].grid];
        int axis = push.axis, ua, va;
        sdfCrossAxes(axis, ua, va);
        int nu = g.size[ua], nv = g.size[va], na = g.size[axis];
        float ou = g.origin[ua], ov = g.origin[va], oa = g.origin[axis];
        int su = sdfStride(g, ua), sv = sdfStride(g, va), sa = sdfStride(g, axis);

        float au = a[ua], av = a[va], aa = a[axis], bu = b[ua], bv = b[va], ba = b[axis], cu = c[ua], cv = c[va], ca = c[axis];
        float area = (bu - au) * (cv - av) - (bv - av) * (cu - au);
        if (abs(area) < 1e-20) return;
        int u0 = max(0, int(ceil((min(au, min(bu, cu)) - ou) / g.cell - 0.5 - JITTER_U)));
        int u1 = min(nu - 1, int(floor((max(au, max(bu, cu)) - ou) / g.cell - 0.5 - JITTER_U)));
        int v0 = max(0, int(ceil((min(av, min(bv, cv)) - ov) / g.cell - 0.5 - JITTER_V)));
        int v1 = min(nv - 1, int(floor((max(av, max(bv, cv)) - ov) / g.cell - 0.5 - JITTER_V)));
        uint one = 1u << uint(8 * axis);
        for (int vv = v0; vv <= v1; vv++)
        {
            float pv = ov + (float(vv) + 0.5 + JITTER_V) * g.cell;
            for (int uu = u0; uu <= u1; uu++)
            {
                float pu = ou + (float(uu) + 0.5 + JITTER_U) * g.cell;
                float w0 = ((bu - pu) * (cv - pv) - (bv - pv) * (cu - pu)) / area;
                float w1 = ((cu - pu) * (av - pv) - (cv - pv) * (au - pu)) / area;
                float w2 = 1.0 - w0 - w1;
                if (w0 < 0.0 || w1 < 0.0 || w2 < 0.0) continue;
                float hit = w0 * aa + w1 * ba + w2 * ca;
                int k = max(0, int(floor((hit - oa) / g.cell - 0.5)) + 1);
                if (k < na) atomicAdd(flags[g.offset + uu * su + vv * sv + k * sa], one);
            }
        }
    }
}
