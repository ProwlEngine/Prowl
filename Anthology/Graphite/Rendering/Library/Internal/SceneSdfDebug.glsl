// The world's scene SDF traced from the camera for each pixel: the normal at the hit, the albedo of the renderable hit
// shaded by its face, a colour per renderable, the steps the trace took, the distance it went, or the cascade it hit
// in. Pixels whose ray misses show the scene darkened.
#include "Graphite/Internal/PostView.glsl"
#include "Graphite/Textures.glsl"
#include "Graphite/SceneSdf.glsl"

uniform vec4 _ViewToAnchor;  // from the first layer's camera to the anchor, in metres
uniform int _Mode;

vec3 hashColor(uint id)
{
    uint h = id * 747796405u + 2891336453u;
    h = ((h >> ((h >> 28u) + 4u)) ^ h) * 277803737u;
    return vec3(h & 255u, (h >> 8u) & 255u, (h >> 16u) & 255u) / 255.0;
}

vec3 albedoOf(uint id)
{
    if (id == SCENE_SDF_NONE)
        return vec3(1.0, 0.0, 1.0);
    SceneSdf_Material material = SceneSdf_MaterialOf(id);
    vec3 color = material.color.rgb;
    if (material.map.x != SCENE_SDF_NONE)
        color *= GRAPHITE_SAMPLE_2D_LOD(material.map.x, material.map.y, vec2(0.5), 16.0).rgb;
    return color;
}

void main()
{
    Graphite_ViewData view = Graphite_PostView();
    vec3 near = Graphite_RelativeFromDepth(view, vUV, 1.0);
    vec3 direction = normalize(Graphite_RelativeFromDepth(view, vUV, 0.5) - near);
    vec3 origin = near + view.treeOffset.xyz + _ViewToAnchor.xyz;

    SceneSdf_Hit hit = SceneSdf_Trace(origin, direction, 4096.0, 512);
    if (_Mode == 3)
    {
        float heat = float(hit.steps) / 128.0;
        outColor = vec4(heat, heat * heat, hit.hit ? 0.25 : 0.0, 1.0);
        return;
    }
    if (!hit.hit)
    {
        outColor = vec4(Graphite_SampleSource(vUV).rgb * 0.25, 1.0);
        return;
    }

    vec3 normal = SceneSdf_Normal(hit.position, hit.cascade);
    uint id = SceneSdf_Id(hit.position, hit.cascade);
    vec3 color;
    if (_Mode == 0)
        color = normal * 0.5 + 0.5;
    else if (_Mode == 1)
        color = albedoOf(id) * (0.3 + 0.7 * max(dot(normal, -direction), 0.0));
    else if (_Mode == 2)
        color = (id == SCENE_SDF_NONE ? vec3(1.0, 0.0, 1.0) : hashColor(id)) * (0.4 + 0.6 * max(dot(normal, -direction), 0.0));
    else if (_Mode == 4)
    {
        float far = fract(log2(1.0 + hit.t) * 0.5);
        color = vec3(far, 1.0 - far, 0.5);
    }
    else
        color = hashColor(uint(hit.cascade) + 7u) * (0.4 + 0.6 * max(dot(normal, -direction), 0.0));
    outColor = vec4(color, 1.0);
}
