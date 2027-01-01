// Writes the sub mesh of the triangle nearest each voxel into the flags, one byte a voxel and four a thread, once the
// signs no longer need them.
Compute
{
    layout(local_size_x = 64) in;
    #include "Graphite/Internal/SdfCommon.glsl"

    void main()
    {
        int quad = sdfThread();
        if (quad * 4 >= push.count) return;
        uint packed = 0u;
        for (int k = 0; k < 4; k++)
        {
            uint t = closest[quad * 4 + k];
            uint subMesh = t == SDF_NONE ? 0u : uint(min(tris[t].subMesh, 255));
            packed |= subMesh << uint(8 * k);
        }
        flags[quad] = packed;
    }
}
