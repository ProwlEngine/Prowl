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
uniform float _TexturePremultiplied;
uniform float _SdfRange;
uniform float _Luminance;
uniform float _DoubleSided;
uniform float _BackdropBlur;
uniform vec4 _TextOutlineColor;
uniform vec4 _TextShadowColor;
uniform vec4 _TextEffect;
uniform float _TextEffectReach;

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

#define PAPER_TEXT_ATLAS _FontTex
#include "Prowl/Paper.glsl"

// A premultiplied display value as a premultiplied linear one
vec4 Prowl_PremultipliedToLinear(vec4 c)
{
    if (c.a <= 0.0) return vec4(0.0);
    return vec4(Paper_DecodeSrgb(c.rgb / c.a) * c.a, c.a);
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
    float mask = Paper_ScissorMask(vScissorTransform, vScissorRest.xy, vScissorRest.zw, vCanvasPos);
    vec4 color = Prowl_PremultipliedToLinear(vColor);

    if (_BrushType > 0.5)
    {
        vec2 q = Paper_Affine(_BrushTransform, _BrushTranslation.xy, vCanvasPos);
        color = mix(_BrushColor1, _BrushColor2, Paper_BrushFactor(int(_BrushType + 0.5), q, _BrushParams, _BrushParams2.xy));
    }

    if (vTexCoord.x >= 2.0)
    {
        color = Paper_Text(vTexCoord, vCanvasPos, color, vColor.a, _SdfRange, _TextOutlineColor, _TextShadowColor, _TextEffect, _TextEffectReach);
    }
    else
    {
        float edge = clamp(vTexCoord.x, 0.0, 1.0);

        // The blend expects premultiplied colour, which canvas colours are but straight images are not.
        vec4 texel = texture(_MainTex, Paper_Affine(_TextureTransform, _TextureTranslation.xy, vCanvasPos));
        if (_TexturePremultiplied == 0) texel.rgb *= texel.a;
        color *= texel;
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
