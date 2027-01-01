// Fragment helpers shared by Paper's screen canvas and its scene surfaces. Define PAPER_TEXT_ATLAS as the glyph atlas
// sampler before including.
#pragma once

vec2 Paper_Affine(vec4 xf, vec2 t, vec2 p) { return vec2(dot(xf.xy, p), dot(xf.zw, p)) + t; }

vec3 Paper_DecodeSrgb(vec3 c)
{
    return mix(c / 12.92, pow((c + 0.055) / 1.055, vec3(2.4)), step(vec3(0.04045), c));
}

// Linear light as display values, clipped to what a display shows
vec3 Paper_EncodeSrgb(vec3 c)
{
    c = clamp(c, 0.0, 1.0);
    return mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
}

// How far q in brush space is from colour 1 to colour 2. params holds the two brush points, params2 corner radius and feather
float Paper_BrushFactor(int type, vec2 q, vec4 params, vec2 params2)
{
    if (type == 1)
    {
        vec2 line = params.zw - params.xy;
        float lengthSq = dot(line, line);
        if (lengthSq < 1e-6) return 0.0;
        return clamp(dot(q - params.xy, line) / lengthSq, 0.0, 1.0);
    }
    if (type == 2)
        return clamp(smoothstep(params.z, params.w, length(q - params.xy)), 0.0, 1.0);
    if (type == 3)
    {
        vec2 halfSize = params.zw;
        float radius = params2.x;
        float feather = params2.y;
        if (halfSize.x < 0.001 || halfSize.y < 0.001) return 0.0;
        vec2 d = abs(q - params.xy) - (halfSize - vec2(radius));
        float dist = min(max(d.x, d.y), 0.0) + length(max(d, 0.0)) - radius;
        return smoothstep(-feather * 0.5, feather * 0.5, dist);
    }
    return 0.0;
}

// Coverage inside the scissor rectangle, 1 everywhere when its extent is negative
float Paper_ScissorMask(vec4 xf, vec2 t, vec2 extent, vec2 p)
{
    if (extent.x < 0.0 || extent.y < 0.0) return 1.0;
    vec2 edges = extent - abs(Paper_Affine(xf, t, p));
    return clamp(edges.x, 0.0, 1.0) * clamp(edges.y, 0.0, 1.0);
}

// Text from Paper's glyph atlas, a single channel distance field. Quill flags text by its UV: from 2 up the glyph
// fill, from 6 up its outline and from 10 up its drop shadow, each layer a padded copy of the glyph quads. The
// outline and shadow need distances well past the few texels the field holds, and the field is only accurate close
// to the edge, so they are measured from rings of samples around the fragment: each sample that sees the edge gives
// an upper bound of its own distance plus how far it was taken from, and the smallest bound is the distance.

// Distance to the glyph edge in canvas pixels, positive outside. A sample past the field's range does not know it.
float Paper_EdgeDistance(vec2 uv, float pixelsPerUnit)
{
    float sd = textureLod(PAPER_TEXT_ATLAS, uv, 0.0).r;
    return sd > 0.004 ? (0.5 - sd) * pixelsPerUnit : 1e5;
}

// Distance from uv to the glyph in canvas pixels, measured out to radius. uvX and uvY are the uv change per canvas pixel.
float Paper_GlyphDistance(vec2 uv, vec2 uvX, vec2 uvY, float pixelsPerTexel, float sdfRange, float radius)
{
    float pixelsPerUnit = sdfRange * pixelsPerTexel;
    float best = Paper_EdgeDistance(uv, pixelsPerUnit);
    if (best <= 0.0 || radius <= 0.0) return best;

    // Rings closer than the field's range always have a sample that sees an edge lying between them
    float spacing = 0.6 * sdfRange * pixelsPerTexel;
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
            vec2 offset = vec2(cos(a), sin(a)) * r;
            best = min(best, Paper_EdgeDistance(uv + uvX * offset.x + uvY * offset.y, pixelsPerUnit) + r);
        }
    }
    return best;
}

// A text fragment, premultiplied. fill is the glyph colour, alpha the text alpha the outline and shadow fade with.
// effect is (outline width, shadow blur, shadow offset) in canvas pixels and reach how many texels past a glyph the
// atlas leaves empty, which bounds how far the effect may sample.
vec4 Paper_Text(vec2 texCoord, vec2 canvasPos, vec4 fill, float alpha, float sdfRange,
                vec4 outlineColor, vec4 shadowColor, vec4 effect, float reach)
{
    float layer = floor((texCoord.x - 1.0) / 4.0);
    vec2 uv = texCoord - vec2(2.0 + 4.0 * layer);
    vec2 atlasSize = vec2(textureSize(PAPER_TEXT_ATLAS, 0));

    if (layer < 0.5)
    {
        vec2 range = vec2(sdfRange) / atlasSize / max(fwidth(uv), vec2(1e-8));
        float screenRange = max(min(range.x, range.y), 1.0);
        return fill * clamp((texture(PAPER_TEXT_ATLAS, uv).r - 0.5) * screenRange + 0.5, 0.0, 1.0);
    }

    // Canvas pixels to uv, from how both change across the screen, so this holds for a canvas seen at an angle too
    vec2 jx = dFdx(uv), jy = dFdy(uv);
    vec2 px = dFdx(canvasPos), py = dFdy(canvasPos);
    float det = px.x * py.y - py.x * px.y;
    if (abs(det) < 1e-12) return vec4(0.0);
    vec2 uvX = (jx * py.y - jy * px.y) / det;
    vec2 uvY = (jy * px.x - jx * py.x) / det;
    float texelsPerPixel = max(length(uvX * atlasSize), length(uvY * atlasSize));
    float pixelsPerTexel = 1.0 / max(texelsPerPixel, 1e-6);
    float aa = max(max(length(px), length(py)), 1e-4);
    float maxReach = reach * pixelsPerTexel;
    float outline = min(effect.x, maxReach);

    if (layer < 1.5)
    {
        float d = Paper_GlyphDistance(uv, uvX, uvY, pixelsPerTexel, sdfRange, min(outline + aa, maxReach));
        return outlineColor * (alpha * clamp((outline - d) / aa + 0.5, 0.0, 1.0));
    }

    float soft = max(effect.y, aa * 0.5);
    float radius = min(outline + soft, maxReach);
    vec2 offset = effect.zw;
    float offsetLength = length(offset);
    if (offsetLength > 0.0)
        offset *= min(1.0, max(maxReach - radius, 0.0) / offsetLength);
    float d = Paper_GlyphDistance(uv - uvX * offset.x - uvY * offset.y, uvX, uvY, pixelsPerTexel, sdfRange, radius);
    return shadowColor * (alpha * (1.0 - smoothstep(outline - soft, outline + soft, d)));
}
