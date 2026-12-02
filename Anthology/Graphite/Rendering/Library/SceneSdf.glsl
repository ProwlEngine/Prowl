// The world's scene SDF: signed distance in metres to the nearest renderable and which one it is, in cascades around
// the main camera, the finest first, each twice the reach of the last. Positions are measured from the scene SDF's
// anchor. Bound by a feature that called FeatureBuilder.ReadSceneSdf.
#pragma once

#include "Graphite/SceneSdfInstance.glsl"

struct SceneSdf_Material
{
    vec4 color;     // the base colour
    vec4 emission;  // the light it gives off
    uvec4 map;      // the base colour map's 2D slot or 0xFFFFFFFF, its sampler slot
};

layout(std430) readonly buffer SceneSdf_Cascades { vec4 sceneSdf_Cascades[]; };  // first corner from the anchor, voxel size
layout(std430) readonly buffer SceneSdf_Materials { SceneSdf_Material sceneSdf_Materials[]; };

uniform sampler3D SceneSdf_DistanceTexture;
uniform usampler3D SceneSdf_IdTexture;
uniform ivec4 SceneSdf_Shape;  // cascades, voxels along each axis of one

struct SceneSdf_Hit
{
    bool hit;
    float t;            // along the ray, in metres
    vec3 position;      // from the anchor
    int cascade;
    int steps;
};

// The finest cascade holding the point a voxel in from its faces, or -1
int SceneSdf_CascadeOf(vec3 p)
{
    float r = float(SceneSdf_Shape.y);
    for (int c = 0; c < SceneSdf_Shape.x; c++)
    {
        vec3 v = (p - sceneSdf_Cascades[c].xyz) / sceneSdf_Cascades[c].w;
        if (all(greaterThanEqual(v, vec3(1.0))) && all(lessThanEqual(v, vec3(r - 1.0))))
            return c;
    }
    return -1;
}

// The cascade's voxels as texture coordinates, kept off the cascades stacked either side of it
vec3 SceneSdf_Uvw(vec3 p, int c)
{
    float r = float(SceneSdf_Shape.y);
    vec3 v = (p - sceneSdf_Cascades[c].xyz) / sceneSdf_Cascades[c].w;
    v.z = clamp(v.z, 0.5, r - 0.5) + float(c) * r;
    return v / vec3(r, r, r * float(SceneSdf_Shape.x));
}

float SceneSdf_Distance(vec3 p, int c) { return textureLod(SceneSdf_DistanceTexture, SceneSdf_Uvw(p, c), 0.0).r; }

vec3 SceneSdf_Normal(vec3 p, int c)
{
    float h = sceneSdf_Cascades[c].w;
    vec2 e = vec2(h, 0.0);
    return normalize(vec3(
        SceneSdf_Distance(p + e.xyy, c) - SceneSdf_Distance(p - e.xyy, c),
        SceneSdf_Distance(p + e.yxy, c) - SceneSdf_Distance(p - e.yxy, c),
        SceneSdf_Distance(p + e.yyx, c) - SceneSdf_Distance(p - e.yyx, c)) + 1e-9);
}

// The renderable and sub mesh of whichever of the eight voxels round the point is nearest a surface, as the scene
// SDF's ids hold them, or SCENE_SDF_NONE
uint SceneSdf_Id(vec3 p, int c)
{
    int r = SceneSdf_Shape.y;
    ivec3 base = ivec3(floor((p - sceneSdf_Cascades[c].xyz) / sceneSdf_Cascades[c].w - 0.5));
    uint id = SCENE_SDF_NONE;
    float nearest = 1e30;
    for (int k = 0; k < 8; k++)
    {
        ivec3 v = clamp(base + ivec3(k & 1, (k >> 1) & 1, k >> 2), ivec3(0), ivec3(r - 1));
        ivec3 at = ivec3(v.xy, v.z + c * r);
        uint candidate = texelFetch(SceneSdf_IdTexture, at, 0).r;
        float d = abs(texelFetch(SceneSdf_DistanceTexture, at, 0).r);
        if (candidate != SCENE_SDF_NONE && d < nearest)
        {
            nearest = d;
            id = candidate;
        }
    }
    return id;
}

uint SceneSdf_Renderable(uint id) { return id & 0xFFFFFFu; }

// The material of the sub mesh an id names
SceneSdf_Material SceneSdf_MaterialOf(uint id)
{
    SceneSdf_Instance instance = sceneSdf_Instances[SceneSdf_Renderable(id)];
    uint subMesh = min(id >> 24, max(instance.slots.w, 1u) - 1u);
    return sceneSdf_Materials[instance.slots.z + subMesh];
}

// Sphere traces from the anchor relative origin, stepping by the distance in whichever cascade holds the point. A
// thin surface between two voxel centres filters to half a voxel away, so the march stops within that, then steps on
// by the distance until it stops shrinking, which lands on the surface rather than wherever the last step fell
SceneSdf_Hit SceneSdf_Trace(vec3 origin, vec3 direction, float maxDistance, int maxSteps)
{
    SceneSdf_Hit hit;
    hit.hit = false;
    hit.t = 0.0;
    hit.cascade = -1;
    hit.steps = 0;
    for (; hit.steps < maxSteps && hit.t < maxDistance; hit.steps++)
    {
        vec3 p = origin + direction * hit.t;
        int c = SceneSdf_CascadeOf(p);
        if (c < 0)
            break;
        float size = sceneSdf_Cascades[c].w;
        float d = SceneSdf_Distance(p, c);
        if (d < size * 0.55)
        {
            for (int k = 0; k < 8 && d > size * 0.02; k++)
            {
                float further = SceneSdf_Distance(origin + direction * (hit.t + d), c);
                if (further >= d)
                    break;
                hit.t += d;
                d = further;
            }
            hit.hit = true;
            hit.position = origin + direction * hit.t;
            hit.cascade = c;
            return hit;
        }
        hit.t += max(d, size * 0.25);
    }
    hit.position = origin + direction * hit.t;
    return hit;
}
