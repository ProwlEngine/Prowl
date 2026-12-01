// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// The single source of truth for the Quill canvas shader. Every backend's shader is generated from
// this file by Quill.ShaderGen on build; do not edit the generated copies in the samples.

module Canvas;

struct VertexInput
{
    float2 aPosition : POSITION0;
    float2 aTexCoord : TEXCOORD0;
    float4 aColor : COLOR0;
};

struct VertexOutput
{
    float4 position : SV_Position;
    float2 fragTexCoord : TEXCOORD0;
    float4 fragColor : COLOR0;
    float2 fragPos : TEXCOORD1;
};

uniform float4x4 projection;

// The three transforms below are 2D affines packed as (A, C, B, D) plus (E, F), with the
// framebuffer scale already folded into the linear part. Evaluating one is two dot products and an
// add, against the sixteen multiply-adds a float4x4 cost, and it removes the pixel-to-logical
// divide the fragment stage used to do three times per fragment.
uniform float4 scissorTransform;
uniform float2 scissorTranslation;
uniform float2 scissorExt;      // logical half-extent, half-pixel feather already added

uniform float4 brushTransform;
uniform float2 brushTranslation;
uniform int brushType;          // 0=none, 1=linear, 2=radial, 3=box
uniform float4 brushColor1;
uniform float4 brushColor2;
uniform float4 brushParams;
uniform float2 brushParams2;

uniform float4 textureTransform;
uniform float2 textureTranslation;

// 1 / font atlas size, so the text distance-field screen range is correct at any zoom.
uniform float2 atlasTexelSize;

// Width of the signed-distance range in atlas texels, supplied by Scribe rather than hardcoded.
uniform float sdfPxRange;

// Text outline and drop shadow: premultiplied colours, (outline width, shadow blur, shadow offset) in
// framebuffer pixels, and how many texels past a glyph the atlas leaves empty for them to sample.
uniform float4 textOutlineColor;
uniform float4 textShadowColor;
uniform float4 textEffect;
uniform float textEffectReach;

// Backdrop blur
uniform float2 viewportSize;      // framebuffer size in pixels, for screen->uv mapping
uniform float backdropBlurAmount; // > 0 when the current fill is frosted glass
uniform int backdropFlipY;        // 1 on bottom-left-origin backends, which store the scene flipped

uniform Sampler2D texture0;
uniform Sampler2D fontTexture;     // dedicated font-atlas unit, so text batches with shapes
uniform Sampler2D backdropTexture; // blurred copy of the framebuffer behind the shape


/// Applies a packed 2D affine to a pixel-space point.
float2 applyTransform(float4 transform, float2 translation, float2 p)
{
    return float2(dot(transform.xy, p), dot(transform.zw, p)) + translation;
}


[shader("vertex")]
VertexOutput Vertex(VertexInput input)
{
    VertexOutput output;
    output.fragTexCoord = input.aTexCoord;
    output.fragColor = input.aColor;
    output.fragPos = input.aPosition;
    output.position = mul(projection, float4(input.aPosition, 0.0, 1.0));
    return output;
}


float calculateBrushFactor(float2 fragPos)
{
    float2 transformedPoint = applyTransform(brushTransform, brushTranslation, fragPos);

    if (brushType == 1)
    {
        float2 startPoint = brushParams.xy;
        float2 endPoint = brushParams.zw;
        float2 line = endPoint - startPoint;
        float lineLength = length(line);
        if (lineLength < 0.001) return 0.0;
        return clamp(dot(transformedPoint - startPoint, line) / (lineLength * lineLength), 0.0, 1.0);
    }
    if (brushType == 2)
    {
        float2 center = brushParams.xy;
        return clamp(smoothstep(brushParams.z, brushParams.w, length(transformedPoint - center)), 0.0, 1.0);
    }
    if (brushType == 3)
    {
        float2 center = brushParams.xy;
        float2 halfSize = brushParams.zw;
        float radius = brushParams2.x;
        float feather = brushParams2.y;
        if (halfSize.x < 0.001 || halfSize.y < 0.001) return 0.0;

        float2 q = abs(transformedPoint - center) - (halfSize - float2(radius));
        float dist = min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - radius;
        return smoothstep(-feather * 0.5, feather * 0.5, dist);
    }
    return 0.0;
}


float scissorMask(float2 p)
{
    if (scissorExt.x < 0.0 || scissorExt.y < 0.0)
        return 1.0;

    // scissorExt already carries the half-pixel feather, so the edge distance is a plain subtract.
    float2 smoothEdges = scissorExt - abs(applyTransform(scissorTransform, scissorTranslation, p));

    return clamp(smoothEdges.x, 0.0, 1.0) * clamp(smoothEdges.y, 0.0, 1.0);
}


// Screen-space width (in pixels) that one distance-field unit spans at this fragment. Derived from
// texture-coordinate derivatives, so glyphs stay crisp at any canvas zoom or DPI automatically.
float sdfScreenPxRange(float2 uv)
{
    float2 unitRange = float2(sdfPxRange) * atlasTexelSize;
    float2 screenTexSize = float2(1.0) / fwidth(uv);

    // Per axis, then the smaller of the two. A glyph is scaled evenly so both agree and this is the
    // average either way. A quad stretched far along one axis and barely at all along the other, an
    // underline or a strikethrough, needs the range of the axis that carries the gradient: averaging
    // would hand an edge that needs a range of about one a range of about seventy, hardening it into
    // an aliased step.
    float2 range = unitRange * screenTexSize;
    return max(min(range.x, range.y), 1.0);
}


// Distance to the glyph edge in pixels, positive outside. A sample past the field's range does not know it.
float edgeDistance(float2 uv, float pixelsPerUnit)
{
    float sd = fontTexture.SampleLevel(uv, 0.0).r;
    return sd > 0.004 ? (0.5 - sd) * pixelsPerUnit : 1e5;
}

// Distance from uv to the glyph in pixels, measured out to radius from rings of samples around it. Each
// sample that sees the edge bounds the distance by its own plus how far it was taken from, so the field
// only has to be accurate close to the edge. uvX and uvY are the uv change per pixel.
float glyphDistance(float2 uv, float2 uvX, float2 uvY, float pixelsPerTexel, float radius)
{
    float pixelsPerUnit = sdfPxRange * pixelsPerTexel;
    float best = edgeDistance(uv, pixelsPerUnit);
    if (best <= 0.0 || radius <= 0.0) return best;

    float spacing = 0.6 * sdfPxRange * pixelsPerTexel;
    int rings = int(clamp(ceil(radius / spacing), 1.0, 6.0));
    for (int i = 1; i <= rings; i++)
    {
        float r = radius * float(i) / float(rings);
        if (best <= r - 0.5 * pixelsPerUnit) break;
        int count = int(clamp(ceil(6.2831853 * r / spacing), 6.0, 24.0));
        float step = 6.2831853 / float(count);
        for (int j = 0; j < count; j++)
        {
            float a = (float(j) + 0.5 * float(i & 1)) * step;
            float2 offset = float2(cos(a), sin(a)) * r;
            best = min(best, edgeDistance(uv + uvX * offset.x + uvY * offset.y, pixelsPerUnit) + r);
        }
    }
    return best;
}

// The outline (layer 1) or drop shadow (layer 2) of a glyph, premultiplied.
float4 textEffectLayer(float2 uv, float2 pos, float layer, float alpha)
{
    float2 jx = ddx(uv), jy = ddy(uv);
    float2 px = ddx(pos), py = ddy(pos);
    float det = px.x * py.y - py.x * px.y;
    if (abs(det) < 1e-12) return float4(0.0);
    float2 uvX = (jx * py.y - jy * px.y) / det;
    float2 uvY = (jy * px.x - jx * py.x) / det;
    float texelsPerPixel = max(length(uvX / atlasTexelSize), length(uvY / atlasTexelSize));
    float pixelsPerTexel = 1.0 / max(texelsPerPixel, 1e-6);
    float aa = max(max(length(px), length(py)), 1e-4);
    float maxReach = textEffectReach * pixelsPerTexel;
    float outline = min(textEffect.x, maxReach);

    if (layer < 1.5)
    {
        float d = glyphDistance(uv, uvX, uvY, pixelsPerTexel, min(outline + aa, maxReach));
        return textOutlineColor * (alpha * clamp((outline - d) / aa + 0.5, 0.0, 1.0));
    }

    float soft = max(textEffect.y, aa * 0.5);
    float radius = min(outline + soft, maxReach);
    float2 offset = textEffect.zw;
    float offsetLength = length(offset);
    if (offsetLength > 0.0)
        offset *= min(1.0, max(maxReach - radius, 0.0) / offsetLength);
    float d = glyphDistance(uv - uvX * offset.x - uvY * offset.y, uvX, uvY, pixelsPerTexel, radius);
    return textShadowColor * (alpha * (1.0 - smoothstep(outline - soft, outline + soft, d)));
}


[shader("fragment")]
float4 Fragment(VertexOutput input) : SV_Target
{
    float mask = scissorMask(input.fragPos);

    float4 color = input.fragColor;

    if (brushType > 0)
    {
        float factor = calculateBrushFactor(input.fragPos);
        color = lerp(brushColor1, brushColor2, factor);
    }

    // Text mode: UV >= 2.0. The glyph atlas holds a single-channel signed distance field (replicated
    // across RGB); reconstruct sharp coverage from it. From 6 up the UV flags the outline layer and from
    // 10 up the shadow layer, padded copies of the glyph quads.
    if (input.fragTexCoord.x >= 2.0)
    {
        float layer = floor((input.fragTexCoord.x - 1.0) / 4.0);
        float2 uv = input.fragTexCoord - float2(2.0 + 4.0 * layer);
        if (layer > 0.5)
            return textEffectLayer(uv, input.fragPos, layer, input.fragColor.a) * mask;
        float sd = fontTexture.Sample(uv).r;
        float screenPxDistance = sdfScreenPxRange(uv) * (sd - 0.5);
        float coverage = clamp(screenPxDistance + 0.5, 0.0, 1.0);
        return color * coverage * mask;
    }

    // Edge anti-aliasing: coverage is baked into the geometry (fringe vertices) and carried in
    // fragTexCoord.x (1 = solid core, 0 = outer fringe edge).
    float edgeAlpha = clamp(input.fragTexCoord.x, 0.0, 1.0);

    float4 fill = color * texture0.Sample(applyTransform(textureTransform, textureTranslation, input.fragPos));

    // Backdrop blur: composite the fill over the blurred framebuffer behind the shape.
    if (backdropBlurAmount > 0.0)
    {
        float2 uv = input.fragPos / viewportSize;
        if (backdropFlipY == 1)
            uv.y = 1.0 - uv.y;
        float3 blurred = backdropTexture.Sample(uv).rgb;
        // fill is premultiplied; over-composite it onto the opaque blurred backdrop
        float3 outRgb = blurred * (1.0 - fill.a) + fill.rgb;
        return float4(outRgb, 1.0) * edgeAlpha * mask;
    }

    return fill * edgeAlpha * mask;
}
