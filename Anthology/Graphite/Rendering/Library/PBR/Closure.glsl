// The PBR model's closure: PBR_Prepare does everything that depends only on the view once per pixel, PBR_EvaluateLight
// then shades a light from it. Base lobes: EON diffuse under a GGX dielectric with exact Fresnel, beside an F82 metal
// sharing its D and G. Layers combine by albedo scaling with grey throughput, the substrate under the dielectric taking
// 1 - E_spec of the view, with E_spec from the dielectric table at the IOR specular_weight leaves and Turquin's multiple
// scattering compensation on every specular lobe, direct light included. Over the base: the coat with its absorption,
// darkening and roughening of the base, then the fuzz. Emission sits under the coat.
// subsurface_weight mixes the diffuse lobe toward subsurface. In bulk that is subsurface_color as diffuse albedo, light
// wrapping past the terminator by an amount from subsurface_radius and subsurface_radius_scale, an approximation of
// volumetric diffusion. Thin walled it is a sheet reflecting 0.5 S (1 - g) and transmitting 0.5 S (1 + g) of the light
// from its far side, both shaped as a white EON lobe of base_diffuse_roughness. Light from the far side passes the coat
// and fuzz on the view's side only.
// transmission_weight mixes the dielectric base under the specular between the opaque base and a translucent one, the
// latter passing 1 - E_spec of what is behind. Thin walled transmission goes straight through,
// transmission_color the sheet's transmittance at normal incidence, so color^(1 / mu_t) at the view's refracted cosine.
// A volume with transmission_depth 0 tints by transmission_color, a deeper one absorbs and scatters along its path,
// see Graphite/PBR/Transmission.glsl. The translucent base takes its share only with PBR_TRANSMISSION.
//
// PBR_LIGHT_WRAPS: an expression saying whether the lights behind the surface light it too, for a Graphite_BRDF that
// wraps light past the terminator as Graphite/PBR/Lobes.glsl's subsurface does. A ShadingModel document marked
// LightWraps sets it.
//
// A Lighting block may replace how lights and ambient light are shaded:
//   vec3 Graphite_BRDF(PBR_Closure c, Graphite_LightContribution l), defining GRAPHITE_CUSTOM_BRDF, default PBR_EvaluateLight
//   vec3 Graphite_AmbientBRDF(PBR_Closure c, PBR_Indirect i), defining GRAPHITE_CUSTOM_AMBIENT_BRDF, default PBR_EvaluateAmbient
//
// Material axes, each on while its weight is not zero: PBR_COAT, PBR_FUZZ, PBR_SUBSURFACE,
// PBR_TRANSMISSION, and PBR_ANISOTROPY while either roughness anisotropy is. PBR_THIN_WALLED follows geometry_thin_walled.
// Axis PBR_TIER, global, FULL, LITE or MAX, the tier a view draws at. MAX adds to FULL the energy compensated lobes
// with their directional albedo tables, exact dielectric Fresnel and the metal's F82 edge tint toward lights, rough
// diffuse with its multiple scattering, and the sun lit as a disk. FULL lights with Schlick's Fresnel, split sum
// albedos, Lambert diffuse and the sun as a point. LITE also drops specular antialiasing from the normal's change
// across the pixel, blends at most one probe with the sky, has no anisotropy, and lights the coat and
// fuzz lobes from the surroundings only. It keeps thin walled and subsurface whole, the sheet's back lighting included.
#pragma once

#include "Graphite/PBR/Axes.glsl"

#define GRAPHITE_LIGHT_BACK PBR_SHEET
#define GRAPHITE_LIGHT_COAT PBR_DIRECT_COAT

#ifdef PBR_TIER_LITE
#define GRAPHITE_MAX_BLENDED_PROBES 1
#endif

#ifdef PBR_TIER_MAX
#define PBR_ENERGY_COMPENSATION
#define PBR_EXACT_FRESNEL
#define PBR_ROUGH_DIFFUSE
#define GRAPHITE_SUN_DISK
#endif

#ifdef PBR_TIER_LITE
#define PBR_NO_SPECULAR_AA
#endif

// Every lobe lit here needs the light in front of the base normal
#ifdef GRAPHITE_CUSTOM_BRDF
#define GRAPHITE_LIGHT_FRONT false
#else
#define GRAPHITE_LIGHT_FRONT (!PBR_SHEET && !PBR_WRAP && !PBR_DIRECT_COAT && !PBR_DIRECT_FUZZ)
#endif

#include "Graphite/Lighting.glsl"
#include "Graphite/PBR/Params.glsl"
#include "Graphite/PBR/Microfacet.glsl"
#include "Graphite/PBR/Fresnel.glsl"
#include "Graphite/PBR/Diffuse.glsl"
#include "Graphite/PBR/Energy.glsl"
#include "Graphite/PBR/Fuzz.glsl"

struct PBR_Closure
{
    vec3  position;          // camera relative
    vec3  view;              // to the camera
    vec3  geomNormal;        // before normal mapping
    vec3  normal;            // the base lobes' shading normal
    float NdotV;
    float roughness;         // the base specular lobe's, roughened by the coat and after specular antialiasing
    float alpha2;            // its GGX alpha squared
    vec3  tangent;           // with anisotropy
    vec3  bitangent;
    vec2  alpha;             // GGX alphas along the tangent and bitangent, filtered

    float metalness;
    float dielectricEta;     // the relative IOR specular_weight leaves, at least 1, for the Fresnel and energy tables
    float refractionEta;     // specular_ior from outside, at least 1, which light refracts into the base by through any coat
    vec3  specularColor;
    float dielectricScale;   // (1 - metalness) times the dielectric lobe's Turquin factor
    vec3  metalF0;
    vec3  metalTint;         // the F82 tint of specular_color
    vec3  metalScale;        // metalness times specular_weight times the metal lobe's Turquin factor
    vec3  dielectricTransmission;  // 1 - E of the dielectric reflection, what passes into the base

    float diffuseRoughness;
    float diffuseWeight;     // the grey throughput reaching the diffuse lobe, (1 - metalness) (1 - E_spec)
    vec3  diffuseSingle;     // EON's single scattering rho A / pi, times the throughput
    vec3  diffuseMultiple;   // EON's multiple scattering lobe on the view's side, times the throughput
    vec3  subsurfaceAlbedo;  // in bulk, subsurface_weight times subsurface_color times the throughput
    vec3  subsurfaceWrap;    // how far past the terminator light wraps, per channel
    float sheetSingle;       // thin walled, a white EON lobe's terms at the view, the sheet's shape
    float sheetMultiple;
    vec3  sheetReflection;   // 0.5 S (1 - g) times subsurface_weight and the throughput
    vec3  sheetTransmission; // 0.5 S (1 + g) the same way, lit from the far side
    vec3  transmission;      // the translucent base's share of what is behind, tinted unless a volume absorbs, below the coat and fuzz

    vec3  specularAlbedo;    // the compensated directional albedo of the base specular lobes, tinted
    vec3  diffuseAlbedo;     // the diffuse lobe's directional albedo times its throughput

    float coatWeight;
    vec3  coatNormal;
    float coatNdotV;
    float coatRoughness;     // after specular antialiasing
    float coatAlpha2;
    vec3  coatTangent;
    vec3  coatBitangent;
    vec2  coatAlpha;
    float coatEta;
    float coatScale;         // coat_weight times the coat's Turquin factor
    float coatAlbedo;        // coat_weight times the coat's compensated directional albedo E_coat
    float coatThroughput;    // 1 - E_coat
    vec3  coatLogColor;      // log2 of coat_color, the absorption over both refracted paths at normal incidence
    float coatInvMuO;        // 1 over the view's cosine refracted into the coat
    vec3  darkening;         // the modulated darkening factor lerp(1, Delta, C coat_darkening)
    vec3  coatedBase;        // what reaches the base and back toward the view, absorption at the view's angle on both paths

    vec3  fuzzNormal;
    vec3  fuzzAxis;          // the LTC frame's X
    vec2  fuzzLtc;           // the inverse LTC matrix's a and b
    vec3  fuzzAlbedo;        // fuzz_weight times fuzz_color times E_fuzz
    float fuzzThroughput;    // 1 - fuzz_weight E_fuzz, untinted

    vec3  emission;          // nits, before the exposure, under the coat
    float opacity;
    float occlusion;         // ambient_occlusion
};

// The light reaching a surface from its surroundings, occlusion applied
struct PBR_Indirect
{
    vec3 irradiance;         // diffuse light over pi from the lightmap, probes or sky, so a white Lambert surface reflects it as is
    vec3 irradianceBack;     // thin walled subsurface, the same on the far side, the normal flipped
    vec3 specular;          // the base specular lobe's probe radiance, its specular and horizon occlusion applied
    vec3 coat;               // the coat lobe's, the same way
};


// The closure of a surface seen from view. mapVariance is the normal map's own variance, Toksvig's, for specular antialiasing.
PBR_Closure PBR_Prepare(PBR_Params p, vec3 relativePos, vec3 view, vec3 geomNormal, float mapVariance)
{
    PBR_Closure c;
    c.position = relativePos;
    c.view = view;
    c.geomNormal = geomNormal;
    c.normal = normalize(p.geometryNormal);
    c.NdotV = max(dot(c.normal, view), 1e-4);

    float C = 0.0;
    float rb = clamp(p.specularRoughness, 0.0, 1.0);
    float specularRoughness = rb;
    float baseEta = max(p.specularIor, 1e-4);
    float eta = baseEta;
    float rc = 0.0, nc = 1.5;
    if (PBR_COAT)
    {
        C = clamp(p.coatWeight, 0.0, 1.0);
        rc = clamp(p.coatRoughness, 0.0, 1.0);
        nc = max(p.coatIor, 1e-4);
        rb = mix(rb, pow(min(1.0, rb * rb * rb * rb + 2.0 * rc * rc * rc * rc), 0.25), C);
        eta = mix(baseEta, nc > baseEta ? nc / baseEta : baseEta / nc, C);
    }

    float alpha = PBR_Alpha(rb);
#ifdef GRAPHITE_FRAGMENT
    float variance = PBR_FilterVariance(c.normal, mapVariance);
#else
    float variance = 0.0;
#endif
    c.alpha2 = clamp(alpha * alpha + variance, PBR_MIN_ALPHA * PBR_MIN_ALPHA, 1.0);
    c.roughness = sqrt(sqrt(c.alpha2));
    c.tangent = vec3(0.0);
    c.bitangent = vec3(0.0);
    c.alpha = vec2(alpha);
    if (PBR_ANISOTROPIC)
    {
        c.tangent = PBR_TangentFor(c.normal, p.geometryTangent);
        c.bitangent = cross(c.normal, c.tangent);
        vec2 anisotropic = PBR_AnisotropicAlpha(rb, p.specularRoughnessAnisotropy);
        c.alpha = sqrt(clamp(anisotropic * anisotropic + variance, PBR_MIN_ALPHA * PBR_MIN_ALPHA, 1.0));
    }

    float M = clamp(p.baseMetalness, 0.0, 1.0);
    float weight = max(p.specularWeight, 0.0);
    vec3 dfg = PBR_Dfg(c.NdotV, c.roughness);
    vec3 isotropicDfg = dfg;
    if (PBR_ANISOTROPIC)
        dfg = PBR_AnisotropicDfg(c.NdotV, c.roughness, p.specularRoughnessAnisotropy, PBR_Azimuth(c.tangent, c.bitangent, view));
    float E1 = PBR_DfgE1(dfg);

    float unmodulatedF0 = (eta - 1.0) / (eta + 1.0);
    unmodulatedF0 *= unmodulatedF0;
    eta = PBR_ModulatedEta(eta, weight);
    eta = eta < 1.0 ? 1.0 / eta : eta;
#ifdef PBR_ENERGY_COMPENSATION
    float dielectricTurquin = PBR_TurquinFactor(E1, PBR_DielectricFavg(eta));
    float dielectricE = PBR_DielectricE(c.NdotV, c.roughness, eta) * dielectricTurquin;
#else
    float dielectricTurquin = 1.0;
    float dielectricF0 = (eta - 1.0) / (eta + 1.0);
    float dielectricE = dielectricF0 * dielectricF0 * dfg.x + dfg.y;
#endif
    if (PBR_ANISOTROPIC)
        dielectricE *= PBR_AnisotropicScale(dfg, isotropicDfg, eta);
    c.metalness = M;
    c.dielectricEta = eta;
    c.refractionEta = baseEta < 1.0 ? 1.0 / baseEta : baseEta;
    c.specularColor = p.specularColor;
    c.dielectricScale = (1.0 - M) * dielectricTurquin;

    vec3 rho = clamp(p.baseWeight * p.baseColor, 0.0, 1.0);
    c.metalF0 = rho;
#ifdef PBR_EXACT_FRESNEL
    c.metalTint = PBR_F82Tint(rho, p.specularColor);
#else
    c.metalTint = vec3(0.0);
#endif
#ifdef PBR_ENERGY_COMPENSATION
    c.metalScale = M * weight * PBR_TurquinFactor(E1, PBR_MetalFavg(rho, p.specularColor) * weight);
    vec3 metalE = PBR_TurquinMetal(dfg, rho, p.specularColor, weight);
#else
    c.metalScale = vec3(M * weight);
    vec3 metalE = (rho * dfg.x + dfg.y - c.metalTint * dfg.z) * weight;
#endif
    vec3 dielectricE3 = vec3(dielectricE);

    c.dielectricTransmission = 1.0 - dielectricE3;
    c.specularAlbedo = (1.0 - M) * dielectricE3 * p.specularColor + M * metalE;

    float rd = clamp(p.baseDiffuseRoughness, 0.0, 1.0);
    float average = PBR_FonAverage(rd);
    c.diffuseRoughness = rd;
    c.diffuseWeight = (1.0 - M) * (1.0 - Graphite_Luminance(dielectricE3));
    float opaque = c.diffuseWeight;
    c.transmission = vec3(0.0);
    if (PBR_TRANSMITS)
    {
        float T = clamp(p.transmissionWeight, 0.0, 1.0);
        vec3 tint = clamp(p.transmissionColor, 0.0, 1.0);
        if (PBR_THIN_WALLED)
            tint = pow(tint, vec3(1.0 / max(PBR_RefractedCosine(c.NdotV, c.refractionEta), 1e-4)));
        else
            tint = p.transmissionDepth > 0.0 ? vec3(1.0) : tint;
        c.transmission = (1.0 - M) * T * tint * c.dielectricTransmission;
        if (PBR_TRANSMISSION)
            opaque *= 1.0 - T;
    }
    float S = 0.0;
    vec3 subsurface = vec3(0.0);
    if (PBR_SUBSURFACE)
    {
        S = clamp(p.subsurfaceWeight, 0.0, 1.0);
        subsurface = S * opaque * clamp(p.subsurfaceColor, 0.0, 1.0);
    }
    float diffuse = (1.0 - S) * opaque;
#ifdef PBR_ROUGH_DIFFUSE
    float singleShape = 1.0 / ((1.0 + PBR_FON_C1 * rd) * GRAPHITE_PI);
    float multipleShape = max(1e-7, 1.0 - PBR_FonAlbedo(c.NdotV, rd)) / (max(1e-7, 1.0 - average) * GRAPHITE_PI);
    c.diffuseMultiple = PBR_EonMultipleAlbedo(rho, average) * (diffuse * multipleShape);
    c.diffuseAlbedo = PBR_EonAlbedo(rho, rd, c.NdotV) * diffuse;
#else
    float singleShape = 1.0 / GRAPHITE_PI;
    float multipleShape = 0.0;
    c.diffuseMultiple = vec3(0.0);
    c.diffuseAlbedo = rho * diffuse;
#endif
    c.diffuseSingle = rho * (diffuse * singleShape);
    c.sheetSingle = 0.0;
    c.sheetMultiple = 0.0;
    c.sheetReflection = vec3(0.0);
    c.sheetTransmission = vec3(0.0);
    c.subsurfaceAlbedo = vec3(0.0);
    c.subsurfaceWrap = vec3(0.0);
    if (PBR_SHEET)
    {
        float g = clamp(p.subsurfaceScatterAnisotropy, -1.0, 1.0);
        c.sheetSingle = singleShape;
        c.sheetMultiple = multipleShape;
        c.sheetReflection = subsurface * (0.5 * (1.0 - g));
        c.sheetTransmission = subsurface * (0.5 * (1.0 + g));
        c.diffuseAlbedo += c.sheetReflection;
    }
    else if (PBR_WRAP)
    {
        vec3 reach = max(p.subsurfaceRadius, 0.0) * max(p.subsurfaceRadiusScale, 0.0);
        c.subsurfaceAlbedo = subsurface;
        c.subsurfaceWrap = reach / (1.0 + reach);
        c.diffuseAlbedo += subsurface;
    }

    c.emission = p.emissionColor * p.emissionLuminance;

    c.coatWeight = 0.0;
    c.coatNormal = c.normal;
    c.coatNdotV = c.NdotV;
    c.coatRoughness = c.roughness;
    c.coatAlpha2 = c.alpha2;
    c.coatTangent = c.tangent;
    c.coatBitangent = c.bitangent;
    c.coatAlpha = c.alpha;
    c.coatEta = 1.5;
    c.coatScale = 0.0;
    c.coatAlbedo = 0.0;
    c.coatThroughput = 1.0;
    c.coatLogColor = vec3(0.0);
    c.coatInvMuO = 1.0;
    c.darkening = vec3(1.0);
    c.coatedBase = vec3(1.0);
    if (PBR_COAT)
    {
        c.coatWeight = C;
        c.coatNormal = normalize(p.geometryCoatNormal);
        c.coatNdotV = max(dot(c.coatNormal, view), 1e-4);
        float coatAlpha = PBR_Alpha(rc);
#ifdef GRAPHITE_FRAGMENT
        float coatVariance = PBR_FilterVariance(c.coatNormal, 0.0);
#else
        float coatVariance = 0.0;
#endif
        c.coatAlpha2 = clamp(coatAlpha * coatAlpha + coatVariance, PBR_MIN_ALPHA * PBR_MIN_ALPHA, 1.0);
        c.coatRoughness = sqrt(sqrt(c.coatAlpha2));
        if (PBR_ANISOTROPIC)
        {
            c.coatTangent = PBR_TangentFor(c.coatNormal, p.geometryCoatTangent);
            c.coatBitangent = cross(c.coatNormal, c.coatTangent);
            vec2 coatAnisotropic = PBR_AnisotropicAlpha(rc, p.coatRoughnessAnisotropy);
            c.coatAlpha = sqrt(clamp(coatAnisotropic * coatAnisotropic + coatVariance, PBR_MIN_ALPHA * PBR_MIN_ALPHA, 1.0));
        }
        c.coatEta = nc < 1.0 ? 1.0 / nc : nc;
        vec3 coatDfg = PBR_Dfg(c.coatNdotV, c.coatRoughness);
        float coatScale = 1.0;
        if (PBR_ANISOTROPIC)
        {
            vec3 coatIsotropic = coatDfg;
            coatDfg = PBR_AnisotropicDfg(c.coatNdotV, c.coatRoughness, p.coatRoughnessAnisotropy, PBR_Azimuth(c.coatTangent, c.coatBitangent, view));
            coatScale = PBR_AnisotropicScale(coatDfg, coatIsotropic, c.coatEta);
        }
#ifdef PBR_ENERGY_COMPENSATION
        float coatTurquin = PBR_TurquinFactor(PBR_DfgE1(coatDfg), PBR_DielectricFavg(c.coatEta));
        float coatE = PBR_DielectricE(c.coatNdotV, c.coatRoughness, c.coatEta) * coatScale * coatTurquin;
#else
        float coatTurquin = 1.0;
        float coatF0 = (c.coatEta - 1.0) / (c.coatEta + 1.0);
        float coatE = (coatF0 * coatF0 * coatDfg.x + coatDfg.y) * coatScale;
#endif
        c.coatScale = C * coatTurquin;
        c.coatAlbedo = C * coatE;
        c.coatThroughput = 1.0 - coatE;
        c.coatLogColor = log2(clamp(p.coatColor, 1e-6, 1.0));
        c.coatInvMuO = 1.0 / max(PBR_RefractedCosine(c.coatNdotV, c.coatEta), 1e-4);

        float coatF = PBR_FresnelDielectric(c.coatNdotV, nc);
        float Kr = 1.0 - (1.0 - PBR_FresnelAverage(nc)) / (nc * nc);
        float rDielectric = mix(1.0, specularRoughness, clamp(weight * unmodulatedF0, 0.0, 1.0));
        float K = mix(coatF, Kr, mix(rDielectric, specularRoughness, M));
        vec3 Eb =mix(mix(rho, clamp(p.subsurfaceColor, 0.0, 1.0), S), weight * rho, M);
        vec3 delta = (1.0 - K) / max(1.0 - Eb * K, 1e-4);
        c.darkening = mix(vec3(1.0), delta, C * clamp(p.coatDarkening, 0.0, 1.0));

        vec3 viewAbsorption = exp2(c.coatLogColor * c.coatInvMuO);
        c.coatedBase = mix(vec3(1.0), c.coatThroughput * viewAbsorption, C) * c.darkening;
        c.emission *= mix(vec3(1.0), viewAbsorption * (1.0 - coatF), C);
    }

    c.fuzzNormal = c.normal;
    c.fuzzAxis = vec3(1.0, 0.0, 0.0);
    c.fuzzLtc = vec2(1.0, 0.0);
    c.fuzzAlbedo = vec3(0.0);
    c.fuzzThroughput = 1.0;
    if (PBR_FUZZ)
    {
        float fuzzWeight = clamp(p.fuzzWeight, 0.0, 1.0);
        float fuzzRoughness = clamp(p.fuzzRoughness, PBR_FUZZ_MIN_ROUGHNESS, 1.0);
        c.fuzzNormal = PBR_COAT ? normalize(mix(c.normal, c.coatNormal, C)) : c.normal;
        float fuzzNdotV = clamp(dot(c.fuzzNormal, view), 1e-4, 1.0);
        float fuzzE = PBR_FuzzAlbedo(fuzzNdotV, fuzzRoughness);
        c.fuzzAxis = PBR_FuzzAxis(c.fuzzNormal, view, fuzzNdotV);
        c.fuzzLtc = PBR_FuzzLtc(fuzzNdotV, fuzzRoughness);
        c.fuzzAlbedo = fuzzWeight * fuzzE * clamp(p.fuzzColor, 0.0, 1.0);
        c.fuzzThroughput = 1.0 - fuzzWeight * fuzzE;
    }

    c.opacity = clamp(p.geometryOpacity, 0.0, 1.0);
    c.occlusion = clamp(p.occlusion, 0.0, 1.0);
    return c;
}

// The frame Graphite's light loop lights, isotropic alphas for the representative points
Graphite_LightFrame PBR_LightFrame(PBR_Closure c)
{
    Graphite_LightFrame f;
    f.position = c.position;
    f.view = c.view;
    f.geomNormal = c.geomNormal;
    f.baseNormal = c.normal;
    f.baseAlpha = sqrt(c.alpha2);
    f.coatNormal = PBR_COAT ? c.coatNormal : c.normal;
    f.coatAlpha = PBR_COAT ? sqrt(c.coatAlpha2) : f.baseAlpha;
    return f;
}

// A dielectric's Fresnel reflectance toward a light: exact at the MAX tier, else Schlick's from the same IOR
float pbr_Fresnel(float cosTheta, float eta)
{
#ifdef PBR_EXACT_FRESNEL
    return PBR_FresnelDielectric(cosTheta, eta);
#else
    float f0 = (eta - 1.0) / (eta + 1.0);
    f0 *= f0;
    float m = 1.0 - clamp(cosTheta, 0.0, 1.0);
    float m2 = m * m;
    return f0 + (1.0 - f0) * m2 * m2 * m;
#endif
}

// A diffuse lobe toward L from its single and multiple scattering terms at the view, without the cosine: EON at the
// MAX tier, else Lambert
vec3 pbr_EonLobe(PBR_Closure c, vec3 single, vec3 multiple, vec3 L)
{
#ifdef PBR_ROUGH_DIFFUSE
    float muI = clamp(dot(c.normal, L), 0.0, 1.0);
    float s = dot(L, c.view) - muI * c.NdotV;
    float sOverT = s > 0.0 ? s / max(max(muI, c.NdotV), 1e-6) : s;
    return single * (1.0 + c.diffuseRoughness * sOverT) + multiple * max(1e-7, 1.0 - PBR_FonAlbedo(muI, c.diffuseRoughness));
#else
    return single;
#endif
}

// The base lobes' diffuse BRDF toward the light along L, its throughput applied, without the cosine
vec3 PBR_EvaluateDiffuse(PBR_Closure c, vec3 L)
{
    vec3 color = pbr_EonLobe(c, c.diffuseSingle, c.diffuseMultiple, L);
    if (PBR_SHEET)
        color += c.sheetReflection * pbr_EonLobe(c, vec3(c.sheetSingle), vec3(c.sheetMultiple), L);
    return color;
}

// The sheet's transmission toward the view of light from the far side along L, mirrored through the sheet, without the cosine
vec3 PBR_EvaluateSheetTransmission(PBR_Closure c, vec3 L)
{
    return c.sheetTransmission * pbr_EonLobe(c, vec3(c.sheetSingle), vec3(c.sheetMultiple), reflect(L, c.normal));
}

// Bulk subsurface lit by a light along L: Lambert with the light wrapping past the terminator, normalized so it keeps
// its energy. irradiance and attenuation are the light's facing and full irradiance per unit radiance.
vec3 PBR_EvaluateWrap(PBR_Closure c, vec3 L, float irradiance, float attenuation)
{
    float behind = min(dot(c.normal, L), 0.0);
    vec3 w = c.subsurfaceWrap;
    return c.subsurfaceAlbedo / GRAPHITE_PI * max(irradiance + attenuation * (w + behind), 0.0) / ((1.0 + w) * (1.0 + w));
}

// The base lobes' specular BRDF toward the light along L, Turquin compensated, without the cosine
vec3 PBR_EvaluateSpecular(PBR_Closure c, vec3 L)
{
    vec3 H = normalize(L + c.view);
    float NdotL = clamp(dot(c.normal, L), 0.0, 1.0);
    float NdotH = clamp(dot(c.normal, H), 0.0, 1.0);
    float LdotH = clamp(dot(L, H), 0.0, 1.0);
    float dv = PBR_ANISOTROPIC
        ? PBR_DistributionAnisotropic(dot(c.tangent, H), dot(c.bitangent, H), NdotH, c.alpha)
            * PBR_VisibilityAnisotropic(vec3(dot(c.tangent, c.view), dot(c.bitangent, c.view), c.NdotV), vec3(dot(c.tangent, L), dot(c.bitangent, L), NdotL), c.alpha)
        : PBR_DistributionGGX(NdotH, c.alpha2) * PBR_VisibilitySmithGGX(c.NdotV, NdotL, c.alpha2);
    vec3 dielectric = vec3(c.dielectricScale * pbr_Fresnel(LdotH, c.dielectricEta));
    vec3 metal = c.metalScale * PBR_FresnelF82(LdotH, c.metalF0, c.metalTint);
    return (c.specularColor * dielectric + metal) * dv;
}

// The coat lobe's BRDF toward the light along L, coat_weight and Turquin applied, without the cosine
float PBR_EvaluateCoat(PBR_Closure c, vec3 L)
{
    vec3 N = c.coatNormal;
    vec3 H = normalize(L + c.view);
    float NdotL = clamp(dot(N, L), 0.0, 1.0);
    float NdotH = clamp(dot(N, H), 0.0, 1.0);
    float LdotH = clamp(dot(L, H), 0.0, 1.0);
    float dv = PBR_ANISOTROPIC
        ? PBR_DistributionAnisotropic(dot(c.coatTangent, H), dot(c.coatBitangent, H), NdotH, c.coatAlpha)
            * PBR_VisibilityAnisotropic(vec3(dot(c.coatTangent, c.view), dot(c.coatBitangent, c.view), c.coatNdotV), vec3(dot(c.coatTangent, L), dot(c.coatBitangent, L), NdotL), c.coatAlpha)
        : PBR_DistributionGGX(NdotH, c.coatAlpha2) * PBR_VisibilitySmithGGX(c.coatNdotV, NdotL, c.coatAlpha2);
    return c.coatScale * pbr_Fresnel(LdotH, c.coatEta) * dv;
}

// What of the base reaches a light along L and the view through the coat: albedo scaling, absorption over both
// refracted paths, darkening
vec3 PBR_CoatedBase(PBR_Closure c, vec3 L)
{
    if (!PBR_DIRECT_COAT)
        return c.coatedBase;
    float invMuI = 1.0 / max(PBR_RefractedCosine(clamp(dot(c.coatNormal, L), 0.0, 1.0), c.coatEta), 1e-4);
    vec3 absorption = exp2(c.coatLogColor * (0.5 * (invMuI + c.coatInvMuO)));
    return mix(vec3(1.0), c.coatThroughput * absorption, c.coatWeight) * c.darkening;
}

// What a light gives the closure, each lobe from its own direction
vec3 PBR_EvaluateLight(PBR_Closure c, Graphite_LightContribution l)
{
    vec3 specular = l.shareSpecular ? c.specularAlbedo : PBR_EvaluateSpecular(c, l.specularL);
    vec3 color = PBR_EvaluateDiffuse(c, l.diffuseL) * l.diffuse + specular * l.specular;
    if (PBR_WRAP)
        color += PBR_EvaluateWrap(c, l.diffuseL, l.diffuse, l.attenuation);
    vec3 back = vec3(0.0);
    if (PBR_SHEET)
        back = PBR_EvaluateSheetTransmission(c, l.diffuseL) * l.diffuseBack;
    if (PBR_COAT)
    {
        color *= PBR_CoatedBase(c, l.diffuseL);
        back *= c.coatedBase;
        if (PBR_DIRECT_COAT)
            color += (l.shareSpecular ? c.coatAlbedo : PBR_EvaluateCoat(c, l.coatL)) * l.coat;
    }
    color += back;
    if (PBR_FUZZ)
    {
        color *= c.fuzzThroughput;
        if (PBR_DIRECT_FUZZ)
            color += c.fuzzAlbedo * (PBR_FuzzLobe(l.diffuseL, c.fuzzNormal, c.fuzzAxis, c.fuzzLtc) * l.attenuation);
    }
    return color * l.radiance;
}

// What the surroundings give the closure
vec3 PBR_EvaluateAmbient(PBR_Closure c, PBR_Indirect i)
{
    vec3 color = c.diffuseAlbedo * i.irradiance + c.specularAlbedo * i.specular;
    if (PBR_SHEET)
        color += c.sheetTransmission * i.irradianceBack;
    if (PBR_COAT)
        color = color * c.coatedBase + c.coatAlbedo * i.coat;
    if (PBR_FUZZ)
        color = color * c.fuzzThroughput + c.fuzzAlbedo * i.irradiance;
    return color;
}

// What of the light from behind reaches the view through the translucent base, the coat and fuzz on the view's side
vec3 PBR_Transmittance(PBR_Closure c)
{
    vec3 transmittance = c.transmission;
    if (PBR_COAT)
        transmittance *= c.coatedBase;
    if (PBR_FUZZ)
        transmittance *= c.fuzzThroughput;
    return transmittance;
}

vec3 Graphite_BRDF(PBR_Closure c, Graphite_LightContribution l);

#ifndef GRAPHITE_CUSTOM_BRDF
vec3 Graphite_BRDF(PBR_Closure c, Graphite_LightContribution l) { return PBR_EvaluateLight(c, l); }
#endif

vec3 Graphite_AmbientBRDF(PBR_Closure c, PBR_Indirect i);

#ifndef GRAPHITE_CUSTOM_AMBIENT_BRDF
vec3 Graphite_AmbientBRDF(PBR_Closure c, PBR_Indirect i) { return PBR_EvaluateAmbient(c, i); }
#endif

// Every directional light and the local lights of it, their shadows from Graphite_ShadowLights, through Graphite_BRDF
vec3 PBR_ShadeLights(PBR_Closure c, Graphite_LightIterator it)
{
    Graphite_LightFrame f = PBR_LightFrame(c);
    vec3 total = vec3(0.0);
    Graphite_LightContribution l;

    // The sun apart from the loop, so its record and cascades are read at fixed places
    uint directionals = Graphite_DirectionalCount();
    if (directionals > 0u && Graphite_ContributeDirectional(Graphite_GetDirectional(0u), 0u, f, l))
        total += Graphite_BRDF(c, l);
    for (uint i = 1u; i < directionals; i++)
    {
        if (Graphite_ContributeDirectional(Graphite_GetDirectional(i), i, f, l))
            total += Graphite_BRDF(c, l);
    }

#ifdef PBR_LIGHT_WRAPS
    bool wraps = PBR_LIGHT_WRAPS;
#else
    bool wraps = PBR_WRAP;
#endif
    Graphite_LightSample L;
    while (Graphite_NextLight(it, L))
    {
        if (Graphite_ContributeLocal(it, L, f, wraps, l))
            total += Graphite_BRDF(c, l);
    }
    return total;
}

// Every directional and local light through Graphite_BRDF
vec3 PBR_ShadeLights(PBR_Closure c)
{
    Graphite_LightFrame f = PBR_LightFrame(c);
    vec3 total = vec3(0.0);
    Graphite_LightContribution l;
    for (uint i = 0u; i < Graphite_DirectionalCount(); i++)
    {
        if (Graphite_ContributeDirectional(Graphite_GetDirectional(i), i, f, l))
            total += Graphite_BRDF(c, l);
    }

#ifdef PBR_LIGHT_WRAPS
    bool wraps = PBR_LIGHT_WRAPS;
#else
    bool wraps = PBR_WRAP;
#endif
    Graphite_LightIterator it = Graphite_BeginLights(c.position);
    Graphite_LightSample L;
    while (Graphite_NextLight(it, L))
    {
        if (Graphite_ContributeLocal(L, f, wraps, l))
            total += Graphite_BRDF(c, l);
    }
    return total;
}

#ifdef GRAPHITE_FRAGMENT
// How much of the base specular lobe's reflection reaches the surface: specular occlusion from its own occlusion, and
// horizon occlusion against the geometric normal. The view's screen occlusion dims only the sky, see PBR_ProbeLight.
float PBR_BaseSpecularOcclusion(PBR_Closure c)
{
    return Graphite_SpecularOcclusion(c.NdotV, c.occlusion, sqrt(c.alpha2)) * Graphite_HorizonOcclusion(reflect(-c.view, c.normal), c.geomNormal);
}

// What the probes reflect into a lobe. The view's screen occlusion dims the sky's share, and what it blocks is filled
// with the light the screen lighting found at the pixel, as far as it is trusted and by the part of the hemisphere
// that is covered, since what covers the sky is lit too.
vec3 PBR_ProbeLight(Graphite_ProbeSet probes, vec4 screen, float visibility, vec3 N, vec3 V, float NdotV, float occlusion, float alpha)
{
    float open = Graphite_SkyReflectionOcclusion(NdotV, occlusion, visibility, alpha);
    float blocked = probes.sky * (1.0 - open) * (1.0 - visibility) * screen.a;
    probes.sky *= open;
    return Graphite_ProbeRadiance(probes, N, V, alpha) + screen.rgb * blocked;
}

float PBR_CoatSpecularOcclusion(PBR_Closure c)
{
    return Graphite_SpecularOcclusion(c.coatNdotV, c.occlusion, sqrt(c.coatAlpha2)) * Graphite_HorizonOcclusion(reflect(-c.view, c.coatNormal), c.geomNormal);
}

// The probes around the closure, found once per pixel for every lobe sampling them, none before the sky is captured
Graphite_ProbeSet PBR_FindProbes(PBR_Closure c)
{
    if (!Graphite_ReflectionProbesReady())
        return Graphite_SkyProbeSet(c.position, 0.0);
    return Graphite_FindProbes(c.position);
}

// What the probes reflect into the closure's lobes, added to an indirect whose diffuse light is already found
PBR_Indirect graphite_FinishIndirect(PBR_Indirect i, PBR_Closure c, Graphite_ProbeSet probes, vec4 screen, float visibility)
{
    i.specular = vec3(0.0);
    i.coat = vec3(0.0);
    if (Graphite_ReflectionProbesReady())
    {
        float alpha = sqrt(c.alpha2);
        i.specular = PBR_ProbeLight(probes, screen, visibility, c.normal, c.view, c.NdotV, c.occlusion, alpha) * PBR_BaseSpecularOcclusion(c);
        if (PBR_COAT)
        {
            float coatAlpha = sqrt(c.coatAlpha2);
            i.coat = PBR_ProbeLight(probes, screen, visibility, c.coatNormal, c.view, c.coatNdotV, c.occlusion, coatAlpha) * PBR_CoatSpecularOcclusion(c);
        }
    }
    return i;
}

#ifndef GRAPHITE_NO_OBJECT
// The surroundings' light on the closure, diffuse from Graphite_IndirectDiffuse. With
// objectAmbient the front's diffuse light without a lightmap is the one found per vertex.
PBR_Indirect graphite_GatherIndirect(PBR_Closure c, vec2 lightmapUV, Graphite_ProbeSet probes, bool perVertex, vec3 objectAmbient)
{
    PBR_Indirect i;
    i.irradiance = (perVertex ? Graphite_IndirectDiffuse(lightmapUV, objectAmbient) : Graphite_IndirectDiffuse(c.normal, lightmapUV)) * c.occlusion;
    i.irradianceBack = PBR_SHEET ? Graphite_IndirectDiffuse(-c.normal, lightmapUV) * c.occlusion : vec3(0.0);
    return graphite_FinishIndirect(i, c, probes, vec4(0.0), 1.0);
}

PBR_Indirect PBR_GatherIndirect(PBR_Closure c, vec2 lightmapUV, Graphite_ProbeSet probes)
{
    return graphite_GatherIndirect(c, lightmapUV, probes, false, vec3(0.0));
}

PBR_Indirect PBR_GatherIndirect(PBR_Closure c, vec2 lightmapUV, Graphite_ProbeSet probes, vec3 objectAmbient)
{
    return graphite_GatherIndirect(c, lightmapUV, probes, true, objectAmbient);
}
#endif

// The same from baked diffuse light found earlier, as a deferred view's GBuffer keeps it, with the view's screen
// lighting: its occlusion dims the baked light, its confidence takes that much of it away, and the irradiance it found
// adds on
PBR_Indirect PBR_GatherIndirectBaked(PBR_Closure c, vec3 baked, Graphite_ProbeSet probes)
{
    PBR_Indirect i;
    vec4 screen;
    float visibility;
    Graphite_ScreenLighting(screen, visibility);
    i.irradiance = (baked * visibility * (1.0 - screen.a) + screen.rgb) * c.occlusion;
    i.irradianceBack = i.irradiance;
    return graphite_FinishIndirect(i, c, probes, screen, visibility);
}

// The top specular lobe the G-buffer holds for screen space reflections, the one reflecting most: its normal, its
// reflectance as the ambient light weighs it, occlusion included, and its roughness
vec3 PBR_TopReflectance(PBR_Closure c, out vec3 normal, out float roughness)
{
    vec3 reflectance = c.specularAlbedo * PBR_BaseSpecularOcclusion(c);
    normal = c.normal;
    roughness = c.roughness;
    if (PBR_COAT)
    {
        reflectance *= c.coatedBase;
        float coat = c.coatAlbedo * PBR_CoatSpecularOcclusion(c);
        if (coat > Graphite_Luminance(reflectance))
        {
            reflectance = vec3(coat);
            normal = c.coatNormal;
            roughness = c.coatRoughness;
        }
    }
    if (PBR_FUZZ)
        reflectance *= c.fuzzThroughput;
    return reflectance;
}
#endif
