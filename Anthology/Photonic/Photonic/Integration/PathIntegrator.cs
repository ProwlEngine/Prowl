// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Photonic.Raytracing;
using Prowl.Photonic.Sampling;
using Prowl.Photonic.Scene.Lights;
using Prowl.Vector;

namespace Prowl.Photonic.Integration;

/// <summary>
/// CPU path tracer. Given a surface point with a normal and a material, returns the radiance
/// arriving on that point from all lights (direct) plus indirect diffuse bounces.
/// </summary>
/// <remarks>
/// Direct: next-event estimation. For every light, sample one shadow ray; multiply by the
/// material's diffuse albedo x dot(n, l).
///
/// Indirect: a small number of cosine-weighted bounces. With cosine sampling, the PDF is
/// <c>cos / π</c> and the integrand <c>brdf * cos / pdf = albedo</c>. So each bounce just
/// multiplies the carried throughput by the surface's diffuse albedo. Cheap and converges fast
/// on diffuse scenes.
///
/// Material lookups are precomputed: callers pass <c>resolvedMats[blasIndex][groupIndex]</c> so
/// the inner loop avoids the per-bounce <c>FindMaterial</c> dictionary hit.
/// </remarks>
internal sealed class PathIntegrator
{
    private readonly BakeScene _scene;
    private readonly Blas _blas;            // single merged world-space BLAS
    private readonly BakeMaterial?[] _mats; // resolved material per merged group
    private readonly BakeOptions _options;
    private readonly bool _cullEnabled;
    private readonly float _bias;
    private readonly float _maxDistance;
    private readonly bool _useLUT;
    private readonly bool _ignoreAlbedo;

    // Prowl draws the side of a triangle that cross(v1 - v0, v2 - v0) points to and culls the other. A ray that meets
    // that side has a positive determinant in the Blas, so keeping those matches Prowl's rasterizer.
    private const bool ProwlKeepPositiveDet = true;

    public PathIntegrator(BakeScene scene, Blas blas, BakeMaterial?[] mats, BakeOptions options)
    {
        _scene = scene; _blas = blas; _mats = mats; _options = options;
        _cullEnabled = options.DoBackfaceCull;
        _bias = options.EffectiveRayBias;
        _maxDistance = options.EffectiveMaxRayDistance;
        _useLUT = !options.Diagnostics.DisableHemisphereLUT;
        _ignoreAlbedo = options.Diagnostics.IgnoreAlbedo;
    }

    /// <summary>
    /// Direct + indirect irradiance at a surface point. The lightmap stores <i>incoming</i> light;
    /// the runtime shader multiplies by the surface's own diffuse texture at draw time. The
    /// texel's own <paramref name="albedo"/> parameter is therefore <b>not</b> applied here: only
    /// hit-surface albedos (one per bounce) are applied inside <see cref="TracePath"/>. This avoids
    /// double-modulation (<c>albedo^2 x light</c> at runtime) and keeps the lightmap free of the
    /// texel's diffuse-texture noise.
    /// </summary>
    /// <remarks>
    /// <para><b>Direct</b>: <see cref="SampleAllLights"/> is deterministic with the current set of
    /// light types (point / directional / spot: no area lights yet, so no soft shadows), so the
    /// answer is the same regardless of <paramref name="directSamples"/>.</para>
    /// <para><b>Indirect</b>: cosine-weighted hemisphere sampling via the precomputed
    /// <see cref="CosineHemisphereLUT"/>; throughput starts at <c>1</c> and picks up hit albedos
    /// only at bounce points.</para>
    /// </remarks>
    public Float3 Integrate(Float3 position, Float3 normal, Float3 albedo, Float3 emissive,
                            int directSamples, int indirectSamples, int bounces, ref Sampler rng)
    {
        _ = directSamples;
        _ = albedo; // not applied at the texel level; the runtime shader does that.
        Float3 result = emissive;

        // Direct lighting at the texel itself: gated by IncludeDirectLighting. When disabled we
        // still propagate direct light through bounces (NEE in TracePath), so the result is
        // indirect-only at the texel but full at bounce hits.
        if (_scene.Lights.Count > 0 && _options.IncludeDirectLighting)
        {
            result += SampleAllLights(position, normal, bakedDirectOnly: true);
        }

        if (bounces > 0 && indirectSamples > 0)
        {
            Float3 indirectSum = Float3.Zero;
            for (int s = 0; s < indirectSamples; s++)
                indirectSum += TracePath(position, normal, Float3.One, bounces, ref rng);
            result += indirectSum * (1f / indirectSamples);
        }

        return result;
    }

    private Float3 TracePath(Float3 position, Float3 normal, Float3 throughput, int bouncesLeft, ref Sampler rng)
    {
        Float3 radiance = Float3.Zero;
        Float3 ro = position;
        Float3 n = normal;
        Float3 t = throughput;

        const float ThroughputEpsilon = 1e-4f;
        bool useLUT = _useLUT;
        for (int bounce = 0; bounce < bouncesLeft; bounce++)
        {
            Float3 rd;
            if (useLUT)
            {
                Float3 tsd = CosineHemisphereLUT.Get(rng.NextU32());
                Hemisphere.BuildOrthonormalBasis(n, out Float3 tn, out Float3 b);
                rd = Float3.Normalize(tn * tsd.X + b * tsd.Y + n * tsd.Z);
            }
            else
            {
                float u1 = rng.NextFloat(), u2 = rng.NextFloat();
                rd = Hemisphere.SampleCosine(n, u1, u2);
            }
            HitInfo hit = ClosestHitWorld(RayMath.OffsetOrigin(ro, n, _bias), rd, _maxDistance);
            if (!hit.Hit)
            {
                radiance += t * SampleEnvironment(rd);
                break;
            }

            ResolveHitSurface(hit, out Float3 hitAlbedo, out Float3 hitEmissive);

            if (_scene.Lights.Count > 0)
                radiance += t * hitAlbedo * SampleAllLights(hit.Position, hit.Normal);
            radiance += t * hitEmissive;

            t = t * hitAlbedo;

            // throughput cutoff: stop when continuing can't materially add more energy
            if (t.X + t.Y + t.Z < ThroughputEpsilon) break;

            ro = hit.Position;
            n = hit.Normal;
        }
        return radiance;
    }

    /// <summary>
    /// Resolve the diffuse albedo and emissive of a ray hit (material colour x diffuse texel, or
    /// white when <see cref="BakeDiagnostics.IgnoreAlbedo"/> is set). Reads straight off the merged mesh.
    /// </summary>
    private void ResolveHitSurface(HitInfo hit, out Float3 albedo, out Float3 emissive)
    {
        Blas.TriRef triRef = _blas.Triangles[hit.TriangleIndex];
        BakeMaterial? mat = _mats[triRef.MaterialGroupIndex];
        emissive = mat is not null ? mat.Emissive : Float3.Zero;
        if (mat?.EmissiveTexture is not null && TryGetUV(hit, triRef, "UV0", out Float2 emissiveUV))
            emissive = emissive * mat.EmissiveTexture.SampleNearestRGB(emissiveUV.X, emissiveUV.Y);
        if (_ignoreAlbedo)
        {
            albedo = Float3.One;
            return;
        }
        albedo = mat is not null ? mat.DiffuseColor : new Float3(0.7f);
        if (mat?.DiffuseTexture is not null && TryGetUV(hit, triRef, mat.DiffuseUVLayer, out Float2 uv))
        {
            // Nearest sample on the bounce path: variance averages out across indirect samples.
            albedo = albedo * mat.DiffuseTexture.SampleNearestRGB(uv.X, uv.Y);
        }
    }

    private bool TryGetUV(HitInfo hit, Blas.TriRef triRef, string layer, out Float2 uv)
    {
        uv = default;
        if (!_blas.Mesh.UVLayers.TryGetValue(layer, out Float2[]? uvs)) return false;
        float w = 1f - (float)hit.U - (float)hit.V;
        uv = uvs[triRef.I0] * w + uvs[triRef.I1] * (float)hit.U + uvs[triRef.I2] * (float)hit.V;
        return true;
    }

    /// <summary>
    /// Deterministic direct lighting at a surface point: one shadow ray per light, no albedo
    /// applied. Caller multiplies by their own albedo. Used by continuous mode to cache the
    /// direct term once per texel.
    /// </summary>
    public Float3 ComputeDirectLighting(Float3 position, Float3 normal)
        => SampleAllLights(position, normal);

    /// <summary>
    /// Direct lighting from baked-direct lights only (<see cref="Scene.Lights.Light.BakeDirect"/>).
    /// This is what the lightmap stores at the texel; "mixed" lights are excluded here and applied
    /// in realtime at runtime. Bounced/indirect energy from all lights is still baked elsewhere.
    /// </summary>
    public Float3 ComputeBakedDirectLighting(Float3 position, Float3 normal)
        => SampleAllLights(position, normal, bakedDirectOnly: true);

    /// <summary>Environment radiance for a ray that hit nothing: the optional HDR environment
    /// callback if set, otherwise the flat <see cref="BakeOptions.SkyColor"/>.</summary>
    private Float3 SampleEnvironment(Float3 dir)
        => _options.Environment is not null ? _options.Environment(dir) : _options.SkyColor;

    /// <summary>
    /// Project the radiance arriving at a probe <paramref name="position"/> from every direction
    /// into 9-coefficient RGB spherical harmonics. <paramref name="samples"/> uniform-sphere rays
    /// are traced; each ray's radiance is the hit surface's outgoing radiance (emissive +
    /// albedo·(direct from every baked light + indirect bounces)), or the environment on a miss.
    /// Lights that bake their direct light add it as a delta from their direction, since the probes
    /// are all a dynamic object gets from them. Used by <see cref="LightmapBaker.BakeProbes"/>.
    /// </summary>
    public Sh9Rgb IntegrateProbe(Float3 position, int samples, int bounces, ref Sampler rng)
    {
        Sh9Rgb sh = default;
        if (samples <= 0) return sh;

        const float FourPi = 4f * (float)System.Math.PI;
        for (int s = 0; s < samples; s++)
        {
            // Uniform direction over the full sphere (pdf = 1/4π).
            float u1 = rng.NextFloat(), u2 = rng.NextFloat();
            float z = 1f - 2f * u1;
            float r = (float)System.Math.Sqrt(System.Math.Max(0f, 1f - z * z));
            float phi = 2f * (float)System.Math.PI * u2;
            Float3 dir = new Float3(r * (float)System.Math.Cos(phi), r * (float)System.Math.Sin(phi), z);

            Float3 li = ProbeIncomingRadiance(position, dir, bounces, ref rng);
            sh.Accumulate(dir, li, FourPi);
        }
        sh = sh.Scaled(1f / samples);
        AccumulateBakedDirect(position, ref sh);
        return sh;
    }

    // Each unshadowed light that bakes its direct light, as a delta from its direction. Li is irradiance over pi, so pi turns it back
    private void AccumulateBakedDirect(Float3 position, ref Sh9Rgb sh)
    {
        for (int i = 0; i < _scene.Lights.Count; i++)
        {
            Light l = _scene.Lights[i];
            if (!l.BakeDirect) continue;
            if (!l.Sample(position, out Float3 toLight, out Float3 li, out float maxDist, _scene.DefaultAttenuation)) continue;
            if (li.X + li.Y + li.Z <= 0) continue;
            if (l.CastsShadows && _blas.AnyHit(position, toLight, _bias, maxDist - 2 * _bias, _cullEnabled, ProwlKeepPositiveDet))
                continue;
            sh.Accumulate(toLight, li, (float)System.Math.PI);
        }
    }

    /// <summary>Radiance arriving at a probe along <paramref name="dir"/>: environment on a miss,
    /// otherwise the hit surface's outgoing radiance under the lightmap shading convention.</summary>
    private Float3 ProbeIncomingRadiance(Float3 origin, Float3 dir, int bounces, ref Sampler rng)
    {
        HitInfo hit = ClosestHitWorld(origin, dir, _maxDistance);
        if (!hit.Hit) return SampleEnvironment(dir);

        ResolveHitSurface(hit, out Float3 albedo, out Float3 emissive);
        Float3 lo = emissive;
        if (_scene.Lights.Count > 0)
            lo += albedo * SampleAllLights(hit.Position, hit.Normal);
        if (bounces > 0)
            lo += albedo * TracePath(hit.Position, hit.Normal, Float3.One, bounces, ref rng);
        return lo;
    }

    /// <summary>
    /// Indirect contribution at a surface point: <b>sum</b> of N path traces, each cosine-sampled
    /// and bounced up to <paramref name="bounces"/> times. The caller divides by the running total
    /// sample count when reading the average.
    ///
    /// The throughput starts at <c>(1, 1, 1)</c>: the texel's own albedo is intentionally NOT
    /// folded in here, since the lightmap stores irradiance and the runtime shader applies the
    /// surface's diffuse texture at draw time. <paramref name="albedo"/> is accepted for API
    /// compatibility but ignored.
    /// </summary>
    public Float3 IntegrateIndirect(Float3 position, Float3 normal, Float3 albedo,
                                    int samples, int bounces, ref Sampler rng)
    {
        _ = albedo;
        if (samples <= 0 || bounces <= 0) return Float3.Zero;
        Float3 sum = Float3.Zero;
        for (int s = 0; s < samples; s++)
            sum += TracePath(position, normal, Float3.One, bounces, ref rng);
        return sum;
    }

    /// <summary>
    /// Record the shadow rays the integrator would cast at <paramref name="position"/> for each
    /// scene light. Used by the demo's ray-visualisation tool. Doesn't accumulate radiance.
    /// </summary>
    public void RecordDirectShadowRays(Float3 position, Float3 normal, System.Collections.Generic.List<DebugSegment> segs)
    {
        for (int i = 0; i < _scene.Lights.Count; i++)
        {
            Light l = _scene.Lights[i];
            if (!l.Sample(position, out Float3 toLight, out Float3 li, out float maxDist, _scene.DefaultAttenuation)) continue;
            if (li.X + li.Y + li.Z <= 0) continue;
            float ndotl = Float3.Dot(normal, toLight);
            if (ndotl <= 0) continue;

            Float3 ro = RayMath.OffsetOrigin(position, normal, _bias);
            bool blocked = false;
            if (l.CastsShadows)
                blocked = _blas.AnyHit(ro, toLight, _bias, maxDist - 2 * _bias, _cullEnabled, ProwlKeepPositiveDet);

            float drawLen = float.IsPositiveInfinity(maxDist) ? 50f : maxDist;
            segs.Add(new DebugSegment
            {
                Start = ro,
                End = ro + toLight * drawLen,
                BounceIndex = 0,
                IsShadow = true,
                Hit = blocked,
            });
        }
    }

    /// <summary>
    /// Trace one path identical to <see cref="TracePath"/>, but append each bounce segment (and
    /// each per-bounce shadow ray) to <paramref name="segs"/>. The radiance is computed and returned
    /// but the caller usually discards it: this method is for visualisation only.
    /// </summary>
    public Float3 TracePathRecorded(Float3 position, Float3 normal, Float3 albedo, int bouncesLeft,
                                     ref Sampler rng, System.Collections.Generic.List<DebugSegment> segs)
    {
        Float3 radiance = Float3.Zero;
        Float3 ro = position;
        Float3 n = normal;
        Float3 t = albedo;
        bool useLUT = _useLUT;

        for (int bounce = 0; bounce < bouncesLeft; bounce++)
        {
            Float3 rd;
            if (useLUT)
            {
                Float3 tsd = CosineHemisphereLUT.Get(rng.NextU32());
                Hemisphere.BuildOrthonormalBasis(n, out Float3 tn, out Float3 b);
                rd = Float3.Normalize(tn * tsd.X + b * tsd.Y + n * tsd.Z);
            }
            else
            {
                float u1 = rng.NextFloat(), u2 = rng.NextFloat();
                rd = Hemisphere.SampleCosine(n, u1, u2);
            }

            Float3 rayOrigin = RayMath.OffsetOrigin(ro, n, _bias);
            HitInfo hit = ClosestHitWorld(rayOrigin, rd, _maxDistance);

            // Record this bounce segment regardless of hit.
            segs.Add(new DebugSegment
            {
                Start = rayOrigin,
                End = hit.Hit ? hit.Position : rayOrigin + rd * System.Math.Min(50f, _maxDistance),
                BounceIndex = bounce,
                IsShadow = false,
                Hit = hit.Hit,
            });

            if (!hit.Hit) { radiance += t * SampleEnvironment(rd); break; }

            Blas.TriRef triRef = _blas.Triangles[hit.TriangleIndex];
            BakeMaterial? mat = _mats[triRef.MaterialGroupIndex];
            Float3 hitAlbedo;
            if (_ignoreAlbedo)
            {
                hitAlbedo = Float3.One;
            }
            else
            {
                hitAlbedo = mat is not null ? mat.DiffuseColor : new Float3(0.7f);
                if (mat is not null && mat.DiffuseTexture is not null
                    && _blas.Mesh.UVLayers.TryGetValue(mat.DiffuseUVLayer, out Float2[]? uvLayer))
                {
                    Float2 uvA = uvLayer[triRef.I0]; Float2 uvB = uvLayer[triRef.I1]; Float2 uvC = uvLayer[triRef.I2];
                    float w = 1f - hit.U - hit.V;
                    Float2 uv = uvA * w + uvB * hit.U + uvC * hit.V;
                    hitAlbedo = hitAlbedo * mat.DiffuseTexture.SampleNearestRGB(uv.X, uv.Y);
                }
            }

            // Record the shadow rays at this bounce hit too: those are the NEE samples.
            for (int i = 0; i < _scene.Lights.Count; i++)
            {
                Light l = _scene.Lights[i];
                if (!l.Sample(hit.Position, out Float3 toLight, out Float3 li, out float maxDist, _scene.DefaultAttenuation)) continue;
                if (li.X + li.Y + li.Z <= 0) continue;
                float ndotl = Float3.Dot(hit.Normal, toLight);
                if (ndotl <= 0) continue;
                Float3 shadowOrigin = RayMath.OffsetOrigin(hit.Position, hit.Normal, _bias);
                bool blocked = false;
                if (l.CastsShadows) blocked = _blas.AnyHit(shadowOrigin, toLight, _bias, maxDist - 2 * _bias, _cullEnabled, ProwlKeepPositiveDet);
                float drawLen = float.IsPositiveInfinity(maxDist) ? 50f : maxDist;
                segs.Add(new DebugSegment
                {
                    Start = shadowOrigin,
                    End = shadowOrigin + toLight * drawLen,
                    BounceIndex = bounce + 1,
                    IsShadow = true,
                    Hit = blocked,
                });
            }

            t = t * hitAlbedo;
            if (t.X + t.Y + t.Z < 1e-4f) break;
            ro = hit.Position;
            n = hit.Normal;
        }
        return radiance;
    }

    /// <summary>
    /// Direct lighting at a surface point via next-event estimation. When
    /// <paramref name="bakedDirectOnly"/> is true, only lights with <see cref="Scene.Lights.Light.BakeDirect"/>
    /// contribute — used for the lightmap texel itself, so "mixed" lights (BakeDirect=false) leave
    /// their direct term to the runtime shader. Bounce hits call this with <c>false</c> so every
    /// light's bounced (indirect) energy is still baked.
    /// </summary>
    private Float3 SampleAllLights(Float3 position, Float3 normal, bool bakedDirectOnly = false)
    {
        Float3 sum = Float3.Zero;
        for (int i = 0; i < _scene.Lights.Count; i++)
        {
            Light l = _scene.Lights[i];
            if (bakedDirectOnly && !l.BakeDirect) continue;
            if (!l.Sample(position, out Float3 toLight, out Float3 li, out float maxDist, _scene.DefaultAttenuation)) continue;
            if (li.X + li.Y + li.Z <= 0) continue;
            float ndotl = Float3.Dot(normal, toLight);
            if (ndotl <= 0) continue;

            if (l.CastsShadows)
            {
                Float3 ro = RayMath.OffsetOrigin(position, normal, _bias);
                if (_blas.AnyHit(ro, toLight, _bias, maxDist - 2 * _bias, _cullEnabled, ProwlKeepPositiveDet))
                    continue;
            }
            sum += li * ndotl;
        }
        return sum;
    }

    public HitInfo ClosestHitWorld(Float3 ro, Float3 rd, float maxT)
    {
        var hit = new HitInfo { Distance = maxT };
        if (_blas.ClosestHit(ro, rd, _bias, maxT, out float tt, out float uu, out float vv, out int triIdx, _cullEnabled, ProwlKeepPositiveDet))
        {
            hit.Hit = true;
            hit.Distance = tt;
            hit.U = uu; hit.V = vv;
            hit.TriangleIndex = triIdx;

            // The merged BLAS already holds world-space positions + normals.
            Blas.TriRef tri = _blas.Triangles[triIdx];
            Float3[] positions = _blas.Mesh.Positions;
            Float3[] normals = _blas.Mesh.Normals;
            float w = 1f - uu - vv;
            hit.Position = positions[tri.I0] * w + positions[tri.I1] * uu + positions[tri.I2] * vv;
            hit.Normal = Float3.Normalize(normals[tri.I0] * w + normals[tri.I1] * uu + normals[tri.I2] * vv);
        }
        return hit;
    }
}
