// Shared by the mesh SDF kernels. A batch holds many grids back to back, each starting on a 64 voxel thread group,
// and the triangles of every mesh in it. Each kernel reads its counts and step from the push constants.

struct Sdf_GridData { vec3 origin; float cell; ivec3 size; int offset; float scale; float pad0, pad1, pad2; };
struct Sdf_Triangle { vec3 a; int grid; vec3 b; int subMesh; vec3 c; float pad1; };
struct Sdf_SeedRun { int tri; int axis; int u0; int v0; int uCount; int first; int count; int w0w1; };

layout(std430) readonly buffer Sdf_Grids { Sdf_GridData grids[]; };
layout(std430) readonly buffer Sdf_Groups { int groups[]; };
layout(std430) readonly buffer Sdf_Triangles { Sdf_Triangle tris[]; };
layout(std430) readonly buffer Sdf_Seeds { Sdf_SeedRun seeds[]; };
layout(std430) buffer Sdf_Flags { uint flags[]; };
layout(std430) buffer Sdf_Closest { uint closest[]; };
layout(std430) buffer Sdf_Next { uint next[]; };

layout(push_constant) uniform Push { int count; int step; int axis; int mode; } push;

#define SDF_NONE 0xFFFFFFFFu
#define SDF_INF uintBitsToFloat(0x7F800000u)

int sdfThread() { return int((gl_WorkGroupID.y * gl_NumWorkGroups.x + gl_WorkGroupID.x) * 64u + gl_LocalInvocationIndex); }

void sdfCrossAxes(int along, out int ua, out int va) { ua = along == 0 ? 1 : 0; va = along == 2 ? 1 : 2; }

int sdfStride(Sdf_GridData g, int a) { return a == 0 ? 1 : a == 1 ? g.size.x : g.size.x * g.size.y; }

vec3 sdfCentre(Sdf_GridData g, ivec3 v) { return g.origin + (vec3(v) + 0.5) * g.cell; }

// A voxel's grid and place in it, false for the padding after a grid's last voxel
bool sdfLocate(int i, out Sdf_GridData g, out ivec3 v)
{
    g = grids[groups[i >> 6]];
    int local = i - g.offset;
    v = ivec3(local % g.size.x, (local / g.size.x) % g.size.y, local / (g.size.x * g.size.y));
    return v.z < g.size.z;
}

// Squared distance from p to the closest point of the triangle, by its Voronoi regions
float sdfDistanceSq(vec3 p, vec3 a, vec3 b, vec3 c)
{
    vec3 ab = b - a, ac = c - a, ap = p - a;
    float d1 = dot(ab, ap), d2 = dot(ac, ap);
    vec3 q;
    if (d1 <= 0.0 && d2 <= 0.0) q = a;
    else
    {
        vec3 bp = p - b;
        float d3 = dot(ab, bp), d4 = dot(ac, bp);
        if (d3 >= 0.0 && d4 <= d3) q = b;
        else
        {
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0.0 && d1 >= 0.0 && d3 <= 0.0) q = a + ab * (d1 / (d1 - d3));
            else
            {
                vec3 cp = p - c;
                float d5 = dot(ab, cp), d6 = dot(ac, cp);
                if (d6 >= 0.0 && d5 <= d6) q = c;
                else
                {
                    float vb = d5 * d2 - d1 * d6;
                    if (vb <= 0.0 && d2 >= 0.0 && d6 <= 0.0) q = a + ac * (d2 / (d2 - d6));
                    else
                    {
                        float va = d3 * d6 - d5 * d4;
                        if (va <= 0.0 && (d4 - d3) >= 0.0 && (d5 - d6) >= 0.0) q = b + (c - b) * ((d4 - d3) / ((d4 - d3) + (d5 - d6)));
                        else
                        {
                            float denom = 1.0 / (va + vb + vc);
                            q = a + ab * (vb * denom) + ac * (vc * denom);
                        }
                    }
                }
            }
        }
    }
    vec3 d = p - q;
    return dot(d, d);
}

float sdfDistanceTo(vec3 p, uint t) { return sdfDistanceSq(p, tris[t].a, tris[t].b, tris[t].c); }
