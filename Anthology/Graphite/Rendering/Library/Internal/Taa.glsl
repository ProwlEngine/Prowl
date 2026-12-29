#pragma variant TAA_SHARPEN
#pragma variant TAA_REACTIVE
#pragma variant TAA_UPSCALE
#include "Graphite/Math.glsl"
// Temporal anti aliasing resolve and sharpen, on a fullscreen pass. The resolve blends the jittered frame with the
// history reprojected by the nearest surface's motion, clipped to the neighbourhood's colour spread, in tonemapped YCoCg.
// Sky pixels carry no motion, so they reproject their direction through last frame's view instead. Pixels showing what
// transmissive surfaces refract keep less history, by the reactive mask, with TAA_REACTIVE on frames the view has one.
// With TAA_UPSCALE the history is at the output resolution and gathers the jittered samples of a smaller frame, each
// weighing by how close it fell to the pixel. The history's alpha keeps how many pixels its surface moved that frame, which
// tells uncovered pixels. Layered views resolve each layer against its own history and view.

float Taa_MaxChannel(vec3 c) { return max(c.r, max(c.g, c.b)); }

// Dividing by the largest channel keeps every channel below 1, so bright HDR pixels can't dominate the blend
vec3 Taa_Tonemap(vec3 c) { return c / (1.0 + Taa_MaxChannel(c)); }
vec3 Taa_InverseTonemap(vec3 c) { return c / max(1.0 - Taa_MaxChannel(c), 1e-4); }

#ifdef TAA_SHARPEN
uniform GRAPHITE_SCREEN_TEXTURE _Resolved;
uniform vec2 _Resolution;
uniform float _Sharpness;

// Sharpens brightness only, in tonemapped space, after the resolve was stored as history
void main()
{
    vec2 texel = 1.0 / _Resolution;
    vec3 center = Taa_Tonemap(Graphite_Sample(_Resolved, vUV).rgb);
    float blur = (Graphite_Luma601(Taa_Tonemap(Graphite_Sample(_Resolved, vUV + vec2(-texel.x, 0.0)).rgb))
        + Graphite_Luma601(Taa_Tonemap(Graphite_Sample(_Resolved, vUV + vec2(texel.x, 0.0)).rgb))
        + Graphite_Luma601(Taa_Tonemap(Graphite_Sample(_Resolved, vUV + vec2(0.0, -texel.y)).rgb))
        + Graphite_Luma601(Taa_Tonemap(Graphite_Sample(_Resolved, vUV + vec2(0.0, texel.y)).rgb))) * 0.25;
    float luma = Graphite_Luma601(center);
    float sharpened = max(luma + (luma - blur) * _Sharpness, 0.0);
    vec3 result = luma > 1e-5 ? center * (sharpened / luma) : center;
    outColor = vec4(Taa_InverseTonemap(min(result, vec3(0.999))), Graphite_SampleSource(vUV).a);
}
#else
#include "Graphite/PostView.glsl"

uniform GRAPHITE_SCREEN_TEXTURE _History;
uniform GRAPHITE_SCREEN_TEXTURE _Motion;
#ifdef TAA_REACTIVE
uniform GRAPHITE_SCREEN_TEXTURE _Reactive;
#endif
uniform GRAPHITE_SCREEN_TEXTURE _Depth;
// The history's resolution, and the frame's
uniform vec2 _Resolution;
uniform vec2 _SourceResolution;
uniform float _HistoryValid;
uniform float _BlendFactor;
uniform float _MotionBlendFactor;
uniform float _ReactiveBlendFactor;
uniform GRAPHITE_SCREEN_TEXTURE _Drift;
// How far what sky pixels show is, in units of the scale, which is 0 without one
uniform GRAPHITE_SCREEN_TEXTURE _SkyDistance;
uniform float _SkyDistanceScale;

// How far the brightness of last frames' samples lay from the history on average, with its sign and without. Samples of
// what stays scatter around the history as the jitter moves, those of what changed all lie on one side of it.
// Then the last sample, and how far samples lately went that came right back.
layout(location = 1) out vec4 outDrift;

// Catmull Rom history without its corners, in five bilinear taps, sharper than bilinear
vec4 Taa_SampleHistory(vec2 uv, vec2 texelSize)
{
    vec2 position = uv * _Resolution;
    vec2 center = floor(position - 0.5) + 0.5;
    vec2 f = position - center;
    vec2 f2 = f * f;
    vec2 f3 = f2 * f;
    vec2 w0 = f2 - 0.5 * (f3 + f);
    vec2 w1 = 1.5 * f3 - 2.5 * f2 + 1.0;
    vec2 w2 = -1.5 * f3 + 2.0 * f2 + 0.5 * f;
    vec2 w3 = 0.5 * (f3 - f2);
    vec2 w12 = w1 + w2;
    vec2 tc12 = (center + w2 / w12) * texelSize;
    vec2 tc0 = (center - 1.0) * texelSize;
    vec2 tc3 = (center + 2.0) * texelSize;
    vec4 result =
        Graphite_Sample(_History, vec2(tc12.x, tc0.y)) * (w12.x * w0.y) +
        Graphite_Sample(_History, vec2(tc0.x, tc12.y)) * (w0.x * w12.y) +
        Graphite_Sample(_History, tc12) * (w12.x * w12.y) +
        Graphite_Sample(_History, vec2(tc3.x, tc12.y)) * (w3.x * w12.y) +
        Graphite_Sample(_History, vec2(tc12.x, tc3.y)) * (w12.x * w3.y);
    return max(result / (w12.x + w12.y - w12.x * w12.y), vec4(0.0));
}

// NaN or infinite input would otherwise live forever in the history
vec3 Taa_Sanitize(vec3 c) { return any(isnan(c)) || any(isinf(c)) ? vec3(0.0) : max(c, vec3(0.0)); }

vec3 Taa_Current(vec2 uv) { return Graphite_ToYCoCg(Taa_Tonemap(Taa_Sanitize(Graphite_SampleSource(uv).rgb))); }

// The motion of the nearest surface at the pixel and its corners, reversed Z so the nearest is the largest depth; the sky's from its direction
vec2 Taa_Motion(vec2 uv, vec2 texelSize)
{
    float nearest = -1.0;
    vec2 nearestUV = uv;
    for (int i = 0; i < 5; i++)
    {
        vec2 at = uv + (i == 4 ? vec2(0.0) : vec2(float(i & 1), float(i >> 1)) * 2.0 - 1.0) * texelSize;
        float depth = Graphite_Sample(_Depth, at).r;
        if (depth > nearest)
        {
            nearest = depth;
            nearestUV = at;
        }
    }
    if (nearest > 0.0)
        return Graphite_Sample(_Motion, nearestUV).rg;
    Graphite_ViewData view = Graphite_PostView();
    // Last frame's view projection has no jitter, so this frame's comes off
    vec2 still = uv - view.jitter.xy * vec2(0.5, -0.5);
    if (_SkyDistanceScale > 0.0)
    {
        vec3 near = Graphite_RelativeFromDepth(view, uv, 1.0), along = normalize(Graphite_RelativeFromDepth(view, uv, 0.5) - near);
        return still - Graphite_PreviousUV(view, near + along * (Graphite_Sample(_SkyDistance, uv).r * _SkyDistanceScale));
    }
    vec4 previous = view.previousViewProjection * view.inverseViewProjection * vec4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    if (abs(previous.w) < 1e-8)
        return vec2(0.0);
    vec2 previousUV = Graphite_ClipToUV(previous);
    return still - previousUV;
}

void main()
{
    vec2 texelSize = 1.0 / _SourceResolution;
    vec3 m1 = vec3(0.0), m2 = vec3(0.0);
    vec3 boxMin = vec3(1e9), boxMax = vec3(-1e9);
    vec3 current = vec3(0.0);
#ifdef TAA_UPSCALE
    // The sample of a frame pixel lies where its centre does without the jitter
    vec2 position = (vUV + Graphite_PostView().jitter.xy * vec2(0.5, -0.5)) * _SourceResolution;
    vec2 nearestCentre = floor(position) + 0.5;
    vec2 centreUV = nearestCentre * texelSize, scale = _Resolution * texelSize;
    float weights = 0.0;
#else
    vec2 centreUV = vUV;
#endif
    for (int y = -1; y <= 1; y++)
    {
        for (int x = -1; x <= 1; x++)
        {
            vec2 offset = vec2(float(x), float(y));
            vec3 s = Taa_Current(centreUV + offset * texelSize);
#ifdef TAA_UPSCALE
            vec2 away = nearestCentre + offset - position;
            float weight = exp(-2.29 * dot(away * scale, away * scale)) + 1e-6;
            current += s * weight;
            weights += weight;
#else
            if (x == 0 && y == 0)
                current = s;
#endif
            m1 += s;
            m2 += s * s;
            boxMin = min(boxMin, s);
            boxMax = max(boxMax, s);
        }
    }

#ifdef TAA_UPSCALE
    current /= weights;
    vec2 closest = max(1.0 - abs(nearestCentre - position) * scale, vec2(0.0));
    float confidence = closest.x * closest.y;
#endif

    vec2 motion = Taa_Motion(centreUV, texelSize);
    // Surfaces that stay seem to move by less than this as they rasterize, and following that would blur the history
    motion *= step(0.008, length(motion * _Resolution));
    vec2 historyUV = vUV - motion;
    float motionLength = length(motion * _Resolution);
    if (_HistoryValid < 0.5 || any(lessThan(historyUV, vec2(0.0))) || any(greaterThan(historyUV, vec2(1.0))))
    {
        outColor = vec4(Taa_InverseTonemap(max(Graphite_FromYCoCg(current), vec3(0.0))), motionLength);
        outDrift = vec4(0.0, 0.0, current.x, 0.0);
        return;
    }

    vec4 kept = Taa_SampleHistory(historyUV, 1.0 / _Resolution);
    vec3 history = Graphite_ToYCoCg(Taa_Tonemap(Taa_Sanitize(kept.rgb * Graphite_PostExposureRatio(Graphite_PostView()))));
    m1 /= 9.0;
    m2 /= 9.0;
    vec3 sigma = sqrt(max(m2 - m1 * m1, vec3(0.0)));
    // A lone sample lies outside its neighbours, and must not be clipped for it
    vec3 clampMin = min(m1 - 1.25 * sigma, current);
    vec3 clampMax = max(m1 + 1.25 * sigma, current);
    clampMin.yz = max(clampMin.yz, boxMin.yz);
    clampMax.yz = min(clampMax.yz, boxMax.yz);
    vec3 clamped = clamp(history, clampMin, clampMax);
    float still = 1.0 - clamp(motionLength * 8.0 - 0.2, 0.0, 1.0);
    float off = current.x - history.x, share = 0.18;
    vec4 before = Graphite_Sample(_Drift, (floor(historyUV * _Resolution) + 0.5) / _Resolution);
    // History that moved another way last frame belongs to something else, so it counts as changed until samples agree with it
    if (abs(motionLength - kept.a) > 0.02 + 0.5 * motionLength)
        before = vec4(off < 0.0 ? -0.25 : 0.25, 0.25, current.x, 0.0);
#ifdef TAA_UPSCALE
    share = 0.4 * confidence;
    // Near half the resolution samples of thin detail are rare, and it must wait longer for them
    float patience = smoothstep(1.5, 2.0, scale.x);
#else
    float patience = 1.0;
#endif
    outDrift.xy = mix(before.xy, vec2(off, abs(off)), share);
    float oneSided = abs(outDrift.x) / (outDrift.y + 0.01);
    float changed = smoothstep(0.5, 0.67, oneSided);
    // Thin detail that the jitter keeps losing and finding holds its history past the clip, bounded by how far samples
    // went that came right back. What changed does not come back, and fine grain only goes a little way.
    vec2 back = before.z - vec2(history.x, current.x);
    float swing = max(abs(before.w) * 0.96, back.x * back.y > 0.0 ? min(abs(back.x), abs(back.y)) : 0.0);
    // Negative until the clip once lost some of the history, as plain edges stay inside it and need no hold
    outDrift.zw = vec2(current.x, before.w > 0.0 || abs(history.x - clamped.x) > 0.01 ? swing : -swing);
    // Samples that all lie as far to one side as any that came back tell that it is gone
    float gone = smoothstep(mix(0.3, 0.5, patience), mix(0.6, 0.9, patience), abs(outDrift.x) / (swing + 0.01));
    float held = still * (1.0 - gone) * 40.0 * max(before.w > 0.0 ? swing - 0.02 : 0.0, 0.0);
    history = mix(clamped, history, min(held / (distance(history, clamped) + 1e-5), 1.0));

    // Toward the motion weight as the pixel moves faster, never without history, or a fast pan shows the raw jitter
    float blendFactor = mix(_BlendFactor, _MotionBlendFactor, clamp(motionLength * 0.5, 0.0, 1.0));
    blendFactor = mix(blendFactor, max(blendFactor, 0.98), still);
    blendFactor = mix(blendFactor, min(blendFactor, mix(0.5, 0.7, patience)), changed);
#ifdef TAA_REACTIVE
    blendFactor = mix(blendFactor, min(blendFactor, _ReactiveBlendFactor), Graphite_Sample(_Reactive, vUV).r);
#endif
#ifdef TAA_UPSCALE
    // Only samples that fell close to the pixel say much about it, more so the fewer of them there are
    blendFactor = 1.0 - min((1.0 - blendFactor) * confidence * mix(scale.x * scale.y, sqrt(scale.x * scale.y), still), 0.5);
#endif
    vec3 result = Graphite_FromYCoCg(mix(current, history, blendFactor));
    outColor = vec4(Taa_InverseTonemap(max(result, vec3(0.0))), motionLength);
}
#endif
