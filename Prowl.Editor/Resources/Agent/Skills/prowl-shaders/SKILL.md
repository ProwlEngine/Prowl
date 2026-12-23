---
name: prowl-shaders
description: Writing Graphite ShaderDef (.shader) and GLSL include files in Prowl. Use when authoring or debugging custom Lit or Unlit surface shaders, vertex deformation, custom lighting blocks, includes, custom varyings, cutout/discard, data lookup textures, or storage buffers.
---

# Graphite shaders

Prowl `.shader` files use Graphite's GLSL ShaderDef format, not Unity ShaderLab. Look up material APIs with `api --type Material` and inspect a shader's properties with `Library/prowl command material <ref>`.

## Structure

A `.shader` file declares `Shader "Name"`, an optional `Properties` block, and either a `Surface "Lit"` / `Surface "Unlit"` block or one or more explicit `Pass` blocks with `GLSLPROGRAM ... ENDGLSL`.

```glsl
Shader "MyGame/Rim"
{
    Properties
    {
        _RimColor("Rim Color", Color) = (0.3, 0.6, 1.0, 1.0)
        _RimPower("Rim Power", Float) = 3.0
    }

    Surface "Lit"
    {
        GLSLPROGRAM
        uniform vec4 _RimColor;
        uniform float _RimPower;

        void Surface(inout PBR_Params p, Graphite_SurfaceData i)
        {
            float rim = 1.0 - max(dot(p.geometryNormal, i.viewDir), 0.0);
            p.emissionColor = _RimColor.rgb;
            p.emissionLuminance = 500.0 * pow(rim, _RimPower);
        }
        ENDGLSL
    }
}
```

## Surface, Vertex, and Lighting blocks

- **`Surface "Lit"`:** `void Surface(inout PBR_Params p, Graphite_SurfaceData i)`. `PBR_Params` uses camelCase OpenPBR names (`baseColor`, `emissionColor`, `emissionLuminance`, `geometryNormal`, `occlusion`, etc.). `i` provides `uv`, `uv1`, `vertexColor`, `relativePos`, `viewDir`, `geometryNormal`, `tangent`, and `bitangent`.
- **`Surface "Unlit"`:** `void Surface(inout Unlit_Params p, Graphite_SurfaceData i)` over `baseColor`, `emissionLuminance`, and `alpha`. Output is `baseColor * emissionLuminance * Graphite_Exposure()`. `emission_luminance` defaults to `20000` nits; low values like `1` draw near black in lit scenes. To hold a color as written across exposures, set `p.emissionLuminance = 1.0 / Graphite_Exposure();`.
- **`Vertex` block:** `void SurfaceVertex(inout Graphite_SurfaceVertex v)` edits object-space `position`, `normal`, `tangent`, `color`, `uv`, and `uv1` before transformation in every pass. Animate with `v.time` rather than view time so motion vectors and TAA stay correct.
- **`Lighting` block (`Surface "Lit"` only):** defines `vec3 Graphite_BRDF(PBR_Closure c, Graphite_LightContribution l)` and/or `vec3 Graphite_AmbientBRDF(PBR_Closure c, PBR_Indirect i)` in lit passes only. `Surface "Unlit"` rejects a `Lighting` block.
- **Positions:** `i.relativePos` is camera-relative; call `Graphite_RelativeToWorld(i.relativePos)` for world space. Directions and normals are already world space.

## Gotchas

- **Multi-pass Surface compilation:** `Surface "Lit"` compiles the `Surface` block into all 7 passes (`Forward`, `GBuffer`, `Transmission`, `BackDepth`, `Prepass`, `ShadowCaster`, `Impostor`). Only `Forward`, `GBuffer`, and `Transmission` define `GRAPHITE_STANDARD_FORWARD`. Guard forward-only helpers, light types (`PBR_Closure`), and custom fragment varyings with `#ifdef GRAPHITE_STANDARD_FORWARD`. Without the guard, depth and shadow passes fail to compile on first draw and objects silently drop out of the prepass or shadows while still drawing in Forward. Shaders compile on first draw, not at import, so draw with the shader and check `Library/prowl command logs --level warning`.
- **Includes and reloading:** `#include` resolves beside the outermost `.shader` file, then from `Assets`, then built-in engine includes (`ShaderImporter.ResolveInclude`). Nested includes resolve relative to the outermost `.shader`'s folder, and a missing include fails silently as empty. Editing a `.glsl` include does not reimport shaders that include it — run `Library/prowl command asset reimport --path <file.shader>` before testing. Changing a `#pragma global`'s type requires an editor restart.
- **`discard` in Opaque:** calling `discard` in an Opaque surface leaves black holes because the depth prepass only cuts pixels under `_SURFACE_CUTOUT`. Use `SurfaceType.Cutout`, write coverage into `p.alpha`, and set `alpha_cutoff`.
- **Custom varyings:** Graphite matches varyings between stages by name (`GRAPHITE_VERTEX` / `GRAPHITE_FRAGMENT`). Declare `out <type> name;` at file scope in the `Vertex` block, assign it in `SurfaceVertex`, and declare `#if defined(GRAPHITE_FRAGMENT) && defined(GRAPHITE_STANDARD_FORWARD)` `in <type> name;` (plus the same guard around its use) in the `Surface` block.
- **Data textures and buffers:** non-color lookup textures must import with `textureType` `4` (`LookupTable`) and `srgb` `false` (pass the integer `4` in CLI `importer --values '{"textureType":4,"srgb":false}'`, not a string), and textures upload bottom row first. Extra lookup textures can be plain `Texture2D` properties read with `texelFetch` without spending a `[Map]` bit. A shader that reads a custom storage buffer will not draw until something binds it; register a fallback buffer on `Graphics.Renderer.Globals` (including from `[InitializeOnLoad]` in an `Editor` folder for edit-mode views and thumbnails).
- **Linear colors:** `Color` properties are stored linear unless marked `[Gamma]`. Use linear values when writing `.mat` files or setting colors from code.
