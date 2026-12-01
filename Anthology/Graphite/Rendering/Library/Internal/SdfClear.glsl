// Resets every voxel of a mesh SDF batch. Mode 0 readies seeding: no distance and no closest triangle. Mode 1 clears
// the flags again for the crossing marks of the sign.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    void main()
    {
        int i = sdfThread();
        if (i >= push.count) return;
        if (push.mode == 0)
        {
            flags[i] = floatBitsToUint(SDF_INF);
            closest[i] = SDF_NONE;
        }
        else flags[i] = 0u;
    }
}
