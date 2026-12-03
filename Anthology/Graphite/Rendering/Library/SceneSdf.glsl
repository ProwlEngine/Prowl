// The world's scene SDF: signed distance in metres to the nearest renderable and which one it is, in cascades around
// the main camera, the finest first, each twice the reach of the last. Positions are measured from the scene SDF's
// anchor. Bound by a feature that called FeatureBuilder.ReadSceneSdf.
#pragma once

#include "Graphite/SceneSdfInstance.glsl"

struct SceneSdf_Material
{
    vec4 color;     // the base colour
    vec4 emission;  // the light it gives off
    uvec4 map;      // the base colour map's 2D slot or 0xFFFFFFFF, its sampler slot, then the same for the emission colour map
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

// The distance to the nearest surface, from the finest cascade holding the point whose band still reaches it, else as
// far as the coarsest cascade's band goes, or a long way past every cascade
float SceneSdf_Distance(vec3 p)
{
    float d = 1e9;
    for (int c = max(SceneSdf_CascadeOf(p), 0); c < SceneSdf_Shape.x; c++)
    {
        vec3 v = (p - sceneSdf_Cascades[c].xyz) / sceneSdf_Cascades[c].w;
        if (any(lessThan(v, vec3(1.0))) || any(greaterThan(v, vec3(float(SceneSdf_Shape.y) - 1.0))))
            continue;
        d = SceneSdf_Distance(p, c);
        if (abs(d) < sceneSdf_Cascades[c].w * (SCENE_SDF_BAND - 0.1))
            return d;
    }
    return d;
}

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

// Sphere traces from the anchor relative origin, cascade by cascade from the finest holding it. Each cascade's box,
// a voxel in from its faces, clips the ray, which marches it in up to SCENE_SDF_CASCADE_STEPS steps of at least a voxel
// and goes on in the next cascade a voxel before where it left. A surface is hit within half a voxel, that margin
// growing from nothing over the ray's first voxel so a ray from beside a surface does not stop at once, and the hit is
// put back by the margin. startBias skips that many voxels of each cascade's part of the ray. cone widens the margin
// with the distance travelled, so a ray that needs no fine hit far away stops sooner beside surfaces. A ray that
// leaves every cascade, or reaches maxDistance, misses.
#define SCENE_SDF_CASCADE_STEPS 100

SceneSdf_Hit SceneSdf_Trace(vec3 origin, vec3 direction, float minDistance, float maxDistance, float startBias, float cone)
{
    SceneSdf_Hit hit;
    hit.hit = false;
    hit.t = maxDistance;
    hit.cascade = -1;
    hit.steps = 0;
    float r = float(SceneSdf_Shape.y);
    float next = minDistance;
    vec3 inverse = 1.0 / (direction + vec3(equal(direction, vec3(0.0))) * 1e-9);
    for (int c = 0; c < SceneSdf_Shape.x && !hit.hit; c++)
    {
        float voxel = sceneSdf_Cascades[c].w;
        vec3 low = sceneSdf_Cascades[c].xyz + voxel, high = sceneSdf_Cascades[c].xyz + voxel * (r - 1.0);
        if (any(lessThan(origin, low)) || any(greaterThan(origin, high)))
            continue;
        vec3 t0 = (low - origin) * inverse, t1 = (high - origin) * inverse;
        vec3 far = max(t0, t1);
        float leave = min(min(far.x, far.y), min(far.z, maxDistance));
        float t = max(max(voxel * startBias, next), 0.0);
        if (t >= leave)
            continue;
        next = max(next, leave - voxel);
        int step = 0;
        for (; step < SCENE_SDF_CASCADE_STEPS && t < leave && !hit.hit; step++)
        {
            float d = SceneSdf_Distance(origin + direction * t, c);
            float thickness = max(voxel * 0.5 * clamp(t / voxel, 0.0, 1.0), t * cone);
            if (d < thickness)
            {
                hit.hit = true;
                hit.t = max(t + d - thickness, 0.0);
                hit.cascade = c;
            }
            t += max(d, voxel);
        }
        hit.steps += step;
    }
    hit.position = origin + direction * hit.t;
    return hit;
}

SceneSdf_Hit SceneSdf_Trace(vec3 origin, vec3 direction, float minDistance, float maxDistance, float startBias)
{
    return SceneSdf_Trace(origin, direction, minDistance, maxDistance, startBias, 0.0);
}

SceneSdf_Hit SceneSdf_Trace(vec3 origin, vec3 direction, float maxDistance, int maxSteps)
{
    return SceneSdf_Trace(origin, direction, 0.0, maxDistance, 0.0, 0.0);
}
