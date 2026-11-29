// Paper canvases placed in the scene: Quill's canvas geometry through the object transform, and its fragment stage in
// linear light, white emitting _Luminance nits so the canvas follows the view's exposure like any lit surface. UV0 is
// Quill's texture coordinate (text from 2.0 up), UV1 the canvas position the scissor, brush and image transforms work
// on. The scissor is the object's custom data: custom0 its transform, custom1 its translation and extent. With
// PAPER_SURFACE_BLUR a fill is frosted glass: the opaque scene behind it, blurred through the scene colour's mips by
// _BackdropBlur canvas pixels, under the fill.
#pragma once

#ifdef GRAPHITE_VERTEX
#include "Graphite/Vertex.glsl"
#else
#include "Graphite/Fog.glsl"
#ifdef PAPER_SURFACE_BLUR
#include "Graphite/SceneColor.glsl"
#endif
#endif

uniform sampler2D _MainTex;
uniform sampler2D _FontTex;
uniform vec4 _BrushTransform;
uniform vec4 _BrushTranslation;
uniform float _BrushType;
uniform vec4 _BrushColor1;
uniform vec4 _BrushColor2;
uniform vec4 _BrushParams;
uniform vec4 _BrushParams2;
uniform vec4 _TextureTransform;
uniform vec4 _TextureTranslation;
uniform float _SdfRange;
uniform float _Luminance;
uniform float _DoubleSided;
uniform float _BackdropBlur;

#ifdef GRAPHITE_VERTEX
out vec2 vTexCoord;
out vec4 vColor;
out vec2 vCanvasPos;
out vec3 vRelativePos;
flat out vec4 vScissorTransform;
flat out vec4 vScissorRest;

void main()
{
    vec3 relative = Graphite_ObjectToRelative(vertexPosition);
    vec3 front = Graphite_ObjectToWorldDirection(vec3(0.0, 0.0, -1.0));
    bool backFacing = dot(front, -relative) < 0.0;
    gl_Position = backFacing && _DoubleSided < 0.5 ? vec4(0.0, 0.0, 2.0, 0.0) : Graphite_RelativeToClip(relative);

    vTexCoord = vertexUV0;
    vColor = vertexColor;
    vCanvasPos = vertexUV1;
    vRelativePos = relative;
    Graphite_ObjectData object = Graphite_Object();
    vScissorTransform = object.custom0;
    vScissorRest = object.custom1;
}
#else
in vec2 vTexCoord;
in vec4 vColor;
in vec2 vCanvasPos;
in vec3 vRelativePos;
flat in vec4 vScissorTransform;
flat in vec4 vScissorRest;
layout(location = 0) out vec4 finalColor;

vec2 Prowl_ApplyAffine(vec4 xf, vec2 t, vec2 p) { return vec2(dot(xf.xy, p), dot(xf.zw, p)) + t; }

vec3 Prowl_DecodeSrgb(vec3 c)
{
    return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c));
}

// A premultiplied display value as a premultiplied linear one
vec4 Prowl_PremultipliedToLinear(vec4 c)
{
    if (c.a <= 0.0) return vec4(0.0);
    return vec4(Prowl_DecodeSrgb(c.rgb / c.a) * c.a, c.a);
}

float Prowl_BrushFactor(vec2 p)
{
    vec2 q = Prowl_ApplyAffine(_BrushTransform, _BrushTranslation.xy, p);
    int type = int(_BrushType + 0.5);
    if (type == 1)
    {
        vec2 line = _BrushParams.zw - _BrushParams.xy;
        float lengthSq = dot(line, line);
        if (lengthSq < 1e-6) return 0.0;
        return clamp(dot(q - _BrushParams.xy, line) / lengthSq, 0.0, 1.0);
    }
    if (type == 2)
        return clamp(smoothstep(_BrushParams.z, _BrushParams.w, length(q - _BrushParams.xy)), 0.0, 1.0);
    if (type == 3)
    {
        vec2 halfSize = _BrushParams.zw;
        float radius = _BrushParams2.x;
        float feather = _BrushParams2.y;
        if (halfSize.x < 0.001 || halfSize.y < 0.001) return 0.0;
        vec2 d = abs(q - _BrushParams.xy) - (halfSize - vec2(radius));
        float dist = min(max(d.x, d.y), 0.0) + length(max(d, 0.0)) - radius;
        return smoothstep(-feather * 0.5, feather * 0.5, dist);
    }
    return 0.0;
}

float Prowl_ScissorMask(vec2 p)
{
    vec2 extent = vScissorRest.zw;
    if (extent.x < 0.0 || extent.y < 0.0) return 1.0;
    vec2 edges = extent - abs(Prowl_ApplyAffine(vScissorTransform, vScissorRest.xy, p));
    return clamp(edges.x, 0.0, 1.0) * clamp(edges.y, 0.0, 1.0);
}

// The screen span of one distance unit of the glyph atlas, the smaller axis so oblique text keeps a soft edge
float Prowl_SdfScreenRange(vec2 uv)
{
    vec2 range = vec2(_SdfRange) / vec2(textureSize(_FontTex, 0)) / max(fwidth(uv), vec2(1e-8));
    return max(min(range.x, range.y), 1.0);
}

// A premultiplied canvas colour as emitted light, through the scene's fog, which works on straight colour
vec3 Prowl_Lit(vec4 color)
{
    vec3 lit = color.rgb * (_Luminance * Graphite_Exposure());
    return color.a > 0.0 ? Graphite_ApplyFog(lit / color.a, vRelativePos) * color.a : lit;
}

#ifdef PAPER_SURFACE_BLUR
// The opaque scene behind the fragment, blurred by _BackdropBlur canvas pixels turned into screen pixels at this distance
vec3 Prowl_Backdrop()
{
    vec2 canvasPerPixel = max(fwidth(vCanvasPos), vec2(1e-5));
    float radius = _BackdropBlur / max(canvasPerPixel.x, canvasPerPixel.y);
    float lod = clamp(log2(max(radius * 0.5, 1.0)), 0.0, Graphite_SceneColorMips() - 1.0);
    return Graphite_SampleSceneColor(Graphite_ScreenUV(), lod);
}
#endif

void main()
{
    float mask = Prowl_ScissorMask(vCanvasPos);
    vec4 color = Prowl_PremultipliedToLinear(vColor);

    if (_BrushType > 0.5)
    {
        vec4 a = vec4(Prowl_DecodeSrgb(_BrushColor1.rgb) * _BrushColor1.a, _BrushColor1.a);
        vec4 b = vec4(Prowl_DecodeSrgb(_BrushColor2.rgb) * _BrushColor2.a, _BrushColor2.a);
        color = mix(a, b, Prowl_BrushFactor(vCanvasPos));
    }

    if (vTexCoord.x >= 2.0)
    {
        vec2 uv = vTexCoord - vec2(2.0);
        float coverage = clamp(Prowl_SdfScreenRange(uv) * (texture(_FontTex, uv).r - 0.5) + 0.5, 0.0, 1.0);
        color *= coverage;
    }
    else
    {
        float edge = clamp(vTexCoord.x, 0.0, 1.0);
        color *= texture(_MainTex, Prowl_ApplyAffine(_TextureTransform, _TextureTranslation.xy, vCanvasPos));
#ifdef PAPER_SURFACE_BLUR
        finalColor = vec4(Prowl_Backdrop() * (1.0 - color.a) + Prowl_Lit(color), 1.0) * (edge * mask);
        return;
#endif
        color *= edge;
    }

    color *= mask;
    finalColor = vec4(Prowl_Lit(color), color.a);
}
#endif
