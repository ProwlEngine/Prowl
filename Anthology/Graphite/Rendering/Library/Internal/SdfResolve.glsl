// Turns each voxel's closest triangle and inside votes into its signed distance over the grid's max distance, two
// voxels a thread packed as signed shorts. Inside when two of the three axes agree.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    float signedValue(int i)
    {
        Sdf_GridData g;
        ivec3 v;
        if (!sdfLocate(i, g, v)) return 0.0;
        uint t = closest[i];
        float d = t == SDF_NONE ? SDF_INF : sqrt(sdfDistanceTo(sdfCentre(g, v), t));
        if (bitCount(flags[i] >> 3) >= 2) d = -d;
        return roundEven(clamp(d * g.scale, -32767.0, 32767.0));
    }

    void main()
    {
        int pair = sdfThread();
        if (pair * 2 >= push.count) return;
        int lo = int(signedValue(pair * 2)), hi = int(signedValue(pair * 2 + 1));
        next[pair] = (uint(lo) & 0xFFFFu) | (uint(hi) << 16);
    }
}
