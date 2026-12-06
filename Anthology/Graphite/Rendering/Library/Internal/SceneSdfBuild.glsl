// Rebuilds one brick of 8x8x8 voxels of a scene SDF cascade a thread group: each voxel takes the least distance over
// the renderables reaching the brick, read from their mesh fields in the frame's texture table, kept within _Band
// voxels, and which renderable and sub mesh it was. A voxel outside a field's box is at least as far as the box.
// Filtered between voxel centres either side of it, a thin surface reads up to half a voxel away, once in its mesh's
// field and again in the cascade, so every field is pulled in by half its voxel and a thin surface still comes within
// the half cascade voxel a trace stops at.
Compute
{
    #pragma resource_set 3
    #extension GL_EXT_nonuniform_qualifier : require

    layout(local_size_x = 64) in;
    #include "Graphite/SceneSdfInstance.glsl"

    layout(set = 0, binding = 2) uniform texture3D Graphite_Textures3D[16384];

    struct SceneSdf_Work { ivec4 cascadeBrick; vec4 origin; uvec4 range; };
    layout(std430) readonly buffer SceneSdf_Works { SceneSdf_Work works[]; };
    layout(std430) readonly buffer SceneSdf_Candidates { uint candidates[]; };
    layout(r32f) uniform writeonly image3D SceneSdf_Distance;
    layout(r32ui) uniform writeonly uimage3D SceneSdf_Ids;
    uniform sampler SceneSdf_Sampler;

    uniform int _Resolution;
    uniform float _Band;

    // The sub mesh nearest the point, from the texel holding it
    uint subMeshAt(SceneSdf_Instance instance, vec3 local)
    {
        if (instance.slots.y == SCENE_SDF_NONE)
            return 0u;
        vec3 bmin = instance.boundsMin.xyz, bmax = instance.boundsMax.xyz;
        ivec3 size = textureSize(sampler3D(Graphite_Textures3D[nonuniformEXT(instance.slots.y)], SceneSdf_Sampler), 0);
        ivec3 texel = clamp(ivec3((clamp(local, bmin, bmax) - bmin) / (bmax - bmin) * vec3(size)), ivec3(0), size - 1);
        float stored = texelFetch(sampler3D(Graphite_Textures3D[nonuniformEXT(instance.slots.y)], SceneSdf_Sampler), texel, 0).r;
        return uint(stored * 255.0 + 0.5);
    }

    float fieldDistance(SceneSdf_Instance instance, vec3 local)
    {
        vec3 bmin = instance.boundsMin.xyz, bmax = instance.boundsMax.xyz;
        vec3 inside = clamp(local, bmin, bmax);
        float outside = length(local - inside);
        vec3 uvw = (inside - bmin) / (bmax - bmin);
        float stored = textureLod(sampler3D(Graphite_Textures3D[nonuniformEXT(instance.slots.x)], SceneSdf_Sampler), uvw, 0.0).r * instance.boundsMax.w;
        if (outside <= 0.0)
            return stored;
        // Outside the field's box the distance is never less than the way to the box, so a surface cut by the box
        // reads as nothing beyond it
        return max(outside, sqrt(max(stored, 0.0) * max(stored, 0.0) + outside * outside));
    }

    void main()
    {
        SceneSdf_Work work = works[gl_WorkGroupID.y * gl_NumWorkGroups.x + gl_WorkGroupID.x];
        int cascade = work.cascadeBrick.x;
        ivec3 brick = work.cascadeBrick.yzw;
        float size = work.origin.w;
        float band = _Band * size;
        uint lane = gl_LocalInvocationIndex;
        ivec2 xy = ivec2(lane % 8u, lane / 8u);

        for (int z = 0; z < 8; z++)
        {
            ivec3 voxel = brick * 8 + ivec3(xy, z);
            vec3 p = work.origin.xyz + (vec3(voxel) + 0.5) * size;
            float best = band;
            uint id = SCENE_SDF_NONE;
            vec3 bestLocal = vec3(0.0);
            for (uint c = 0u; c < work.range.y; c++)
            {
                uint index = candidates[work.range.x + c];
                SceneSdf_Instance instance = sceneSdf_Instances[index];
                vec3 local = SceneSdf_ToMesh(instance, p);
                float scale = instance.boundsMin.w;
                vec3 nearest = clamp(local, instance.boundsMin.xyz, instance.boundsMax.xyz);
                if (length(local - nearest) * scale >= best)
                    continue;
                float d = fieldDistance(instance, local) * scale - 0.5 * instance.cell.x;
                if (d < best)
                {
                    best = d;
                    id = index;
                    bestLocal = local;
                }
            }
            if (id != SCENE_SDF_NONE)
                id = (id & 0xFFFFFFu) | (subMeshAt(sceneSdf_Instances[id], bestLocal) << 24);
            ivec3 at = ivec3(voxel.xy, voxel.z + cascade * _Resolution);
            imageStore(SceneSdf_Distance, at, vec4(clamp(best, -band, band)));
            imageStore(SceneSdf_Ids, at, uvec4(id));
        }
    }
}
