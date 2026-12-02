// The first voxel of each column along the axis walks it, turning the crossings counted into whether each voxel is
// reached after an odd count of them, bit 24 up, and whether a ray reaches it from either end crossing nothing, bit 27 up.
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
        int stride = sdfStride(g, push.axis), n = g.size[push.axis];
        uint shift = uint(8 * push.axis);
        uint total = 0u;
        for (int k = 0; k < n; k++)
            total += (flags[i + k * stride] >> shift) & 0xFFu;

        uint before = 0u;
        for (int k = 0; k < n; k++)
        {
            int j = i + k * stride;
            uint f = flags[j];
            before += (f >> shift) & 0xFFu;
            uint odd = (before & 1u) << uint(24 + push.axis);
            uint open = before == 0u || before == total ? 1u << uint(27 + push.axis) : 0u;
            flags[j] = f | odd | open;
        }
    }
}
