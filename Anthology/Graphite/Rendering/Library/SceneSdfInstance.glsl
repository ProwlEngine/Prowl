// A renderable as the scene SDF reads it: from the world, measured from the scene SDF's anchor, to its mesh, its
// mesh's distance field and which sub mesh is nearest, and its materials. Indexed by the renderable, which the scene
// SDF's voxels hold in the low 24 bits of their id, its sub mesh in the high 8.
#pragma once

struct SceneSdf_Instance
{
    vec4 row0, row1, row2;  // anchor to mesh, the rows of a 3x4 matrix
    vec4 boundsMin;         // the field's bounds in the mesh, then the least the mesh is scaled by
    vec4 boundsMax;         // the field's bounds in the mesh, then the distance a stored value of one stands for
    uvec4 slots;            // the field's 3D texture slot, its sub mesh field's slot or 0xFFFFFFFF, its first material, how many
    vec4 cell;              // the edge of the field's voxels in the world
};

layout(std430) readonly buffer SceneSdf_Instances { SceneSdf_Instance sceneSdf_Instances[]; };

vec3 SceneSdf_ToMesh(SceneSdf_Instance instance, vec3 p)
{
    vec4 h = vec4(p, 1.0);
    return vec3(dot(instance.row0, h), dot(instance.row1, h), dot(instance.row2, h));
}

#define SCENE_SDF_NONE 0xFFFFFFFFu
#define SCENE_SDF_BAND 4.0          // voxels out from a surface a cascade holds distances to, matching WorldSdf.Band
