// Each voxel tries the closest triangles of the voxels a step away: along one axis when the axis is 0 to 2, or in all
// 26 directions when it is 3, keeping whichever is nearest.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    void tryVoxel(Sdf_GridData g, ivec3 q, vec3 p, inout uint best, inout float bestD)
    {
        if (any(lessThan(q, ivec3(0))) || any(greaterThanEqual(q, g.size))) return;
        uint candidate = closest[g.offset + (q.z * g.size.y + q.y) * g.size.x + q.x];
        if (candidate == SDF_NONE || candidate == best) return;
        float d = sdfDistanceTo(p, candidate);
        if (d < bestD) { bestD = d; best = candidate; }
    }

    void main()
    {
        int i = sdfThread();
        if (i >= push.count) return;
        Sdf_GridData g;
        ivec3 v;
        if (!sdfLocate(i, g, v)) return;
        vec3 p = sdfCentre(g, v);

        uint best = closest[i];
        float bestD = best == SDF_NONE ? SDF_INF : sdfDistanceTo(p, best);
        if (push.axis < 3)
        {
            ivec3 e = ivec3(0);
            e[push.axis] = push.step;
            tryVoxel(g, v - e, p, best, bestD);
            tryVoxel(g, v + e, p, best, bestD);
        }
        else
        {
            for (int z = -1; z <= 1; z++)
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                        if (x != 0 || y != 0 || z != 0) tryVoxel(g, v + ivec3(x, y, z) * push.step, p, best, bestD);
        }
        next[i] = best;
    }
}
