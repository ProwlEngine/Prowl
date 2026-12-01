// The first voxel of each column along the axis walks it, turning the crossing marks into whether each voxel is
// inside along that axis.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    void main()
    {
        int i = sdfThread();
        if (i >= push.count) return;
        Sdf_GridData g;
        ivec3 v;
        if (!sdfLocate(i, g, v) || v[push.axis] != 0) return;
        int stride = sdfStride(g, push.axis);
        uint bit = 1u << uint(push.axis);
        bool inside = false;
        for (int k = 0; k < g.size[push.axis]; k++)
        {
            int j = i + k * stride;
            uint f = flags[j];
            if ((f & bit) != 0u) inside = !inside;
            if (inside) flags[j] = f | (bit << 3);
        }
    }
}
