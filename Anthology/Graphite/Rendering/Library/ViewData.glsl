// One layer of a view as shaders read it, matching ViewBlock.
#pragma once

struct Graphite_ViewData
{
    mat4 view;                      // rotation only, the camera translation is applied by the camera relative positions
    mat4 projection;
    mat4 viewProjection;
    mat4 inverseViewProjection;
    mat4 previousViewProjection;    // relative to the previous camera position
    vec4 cameraHigh;
    vec4 cameraLow;
    vec4 previousCameraHigh;
    vec4 previousCameraLow;
    vec4 screen;                    // width, height, 1 / width, 1 / height
    vec4 jitter;                    // this frame's jitter in xy, the previous frame's in zw
    vec4 time;                      // time, delta time, frame index, the part of time the first lost
    vec4 depth;                     // near plane, logical far distance
    vec4 treeOffset;                // this layer's camera minus the first layer's, which the view's trees are built around
    vec4 exposure;                  // the exposure light is pre-exposed by, last frame's, 1 in a capture, 1 with screen lighting
};

// The relative position of a screen uv, running down the image as texture rows do, and a reversed Z depth in a view
vec3 Graphite_RelativeFromDepth(Graphite_ViewData view, vec2 uv, float depth)
{
    vec4 p = view.inverseViewProjection * vec4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, depth, 1.0);
    return p.xyz / p.w;
}

// The screen uv of a normalized device position, running down the image as texture rows do
vec2 Graphite_NdcToUV(vec2 ndc) { return vec2(ndc.x * 0.5 + 0.5, 0.5 - ndc.y * 0.5); }

// The screen uv of a clip space position
vec2 Graphite_ClipToUV(vec4 clip) { return Graphite_NdcToUV(clip.xy / clip.w); }

// The distance along a view of a reversed Z depth, under either kind of projection
float Graphite_ViewLinearDepth(Graphite_ViewData view, float depth)
{
    mat4 p = view.projection;
    depth = max(depth, 1e-7);
    return abs((p[3][2] - depth * p[3][3]) / (depth * p[2][3] - p[2][2]));
}

// How far the camera moved since last frame, added to a camera relative position to make it relative to last frame's
vec3 Graphite_CameraMoved(Graphite_ViewData view)
{
    return (view.cameraHigh.xyz - view.previousCameraHigh.xyz) + (view.cameraLow.xyz - view.previousCameraLow.xyz);
}

// Where a camera relative position was on screen last frame, in uv, off screen where it was behind the camera
vec2 Graphite_PreviousUV(Graphite_ViewData view, vec3 relative)
{
    vec4 clip = view.previousViewProjection * vec4(relative + Graphite_CameraMoved(view), 1.0);
    return clip.w <= 0.0 ? vec2(-1.0) : Graphite_ClipToUV(clip);
}
