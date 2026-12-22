---
name: prowl-rendering
description: Materials, shaders, cameras, lights and effects in Prowl. Use for materials, shaders, camera setup (FOV, clip planes, viewmodel cameras), post processing, lights, fog, skybox, lightmaps, or particles.
---

# Prowl rendering

## Materials

- **Linear colour** (`value ^ 2.2`; sRGB 0.5 grey is ~0.21 linear). Textures decode from sRGB, typed colours do not.
- `DefaultShader.Lit` (OpenPBR; `material <ref>` lists any shader's properties): `base_color`, `base_color_map`, `base_metalness`, `specular_roughness` (0.3), `specular_ior` (1.5), `geometry_normal_map`, `ambient_occlusion_map`, `emission_luminance` (nits), `emission_color`, `geometry_opacity`, `geometry_thin_walled`, `alpha_cutoff`, `transmission_weight`. Scalar/colour maps default to white (`base_metalness` and `emission_luminance` work untextured).
- CLI: `material Materials/Metal.mat --values '{"base_color": [0.8, 0.8, 0.8, 1], "emission_color": [1, 0.5, 0, 1], "emission_luminance": 200}'`.
- Shaders: `Shader.LoadDefault(DefaultShader.Lit)` (also `Unlit`, sky shaders, `Sprite`, `Line`, `Refraction`; no `Shader.Find`). `.shader` files use Prowl's GLSL ShaderDef format, not ShaderLab — see the `prowl-shaders` skill.
- Transparency/culling: `material.Surface = new SurfaceSettings(SurfaceType.Transparent, SurfaceBlend.Alpha, SurfaceCull.Off)` (`Prowl.Runtime`), or `geometry_thin_walled = 1` for two-sided Lit.
- **No MaterialPropertyBlock.** Use `material.Clone()` per object and dispose clones when done.

## Cameras

- New `Camera`: `FarClipPlane` 100, `FieldOfView` 60, `NearClipPlane` 0.1, `Depth` -1, `AntiAliasing` `None`, `Profile` null; `HDR`/`RenderingPath` follow `Graphics` unless `OverrideRendering = true`. `Camera.Main` is the enabled camera in `Scene.Active` with `Target == null` (`Target.IsNotValid()`), highest `Depth`, and `Background != CameraBackground.None`.
- New scenes and `GameObject > Camera` assign `VolumeProfile.CreateCameraDefault(...)` (`TonemappingMode.ACES` + `AutoExposure`). Without tonemapping, HDR > 1 clips.
- `camera.Profile` sits beneath scene `Volume` components (`IsGlobal = false` + `Size` for boxes). Set fields via `.Set(value)` or `Add<T>(overrideAll: true)`. `Bloom` activates at `Intensity > 0` (`Threshold` 1.2). Custom effects subclass `PostEffect` (`PostEffectStage.Tonemap` replaces tonemapping).

```csharp
// prowl eval: bloom, tonemapping and FXAA on the main camera
using Prowl.Runtime.Rendering;
var camera = Scene.Main.GetAll<Camera>(includeDisabled: true)[0]!;
camera.Profile = VolumeProfile.CreateCameraDefault("Main Camera Profile");
camera.Profile.Add<Bloom>().Intensity.Set(1f);
camera.Profile.Get<Tonemapping>()!.Mode.Set(TonemappingMode.ACES);
camera.AntiAliasing = AntiAliasingMode.FXAA;
return camera.Profile.Components.Count;
```

Eval marks modified scenes dirty and is not undoable; run `scene --action save` to write changes to disk.

```csharp
using Prowl.Runtime;

public sealed class ViewmodelSetup : Component
{
    public Camera World;
    public Camera Viewmodel;

    public override void Start()
    {
        int weapon = LayerMask.NameToLayer("Weapon");
        World.CullingMask.RemoveLayer(weapon);
        Viewmodel.Depth = World.Depth + 1;
        Viewmodel.Background = CameraBackground.None;
        Viewmodel.CullingMask = LayerMask.FromMask(1u << weapon);
        Viewmodel.NearClipPlane = 0.01f;
    }
}
```

## Environment, lights and particles

- `Scene.Main.Environment`: `SkyMaterial` (`SceneEnvironment.CreateSkyMaterial(BuiltInSky.Procedural)` etc.; null shows `SkyColor`), `Ambient`, and `Fog` (default `ExponentialSquared`, `Density` 0.01, `UseSky` true). `Ambient` and `Fog` are structs: mutate fields directly (`Environment.Fog.Mode = FogMode.Off`), not on a local copy.
- Lights shine along `Forward`: `DirectionalLight` (lux; default midday sun 100000 lux, 5600 K), `PointLight`/`SpotLight` (candela; auto `Range` unless `Range` set; `Cookie` and `IesProfile`), `RectLight`/`DiskLight`/`TubeLight` (nits; no shadows yet). Brightest directional light is the sun.
- Renderers take `ShadowCasting` (`Off`, `On`, `ShadowsOnly`) and `ReceiveShadows`. Only `IsStatic` objects bake into lightmaps (Environment panel while open).
- `ParticleSystemComponent` (`Prowl.Runtime.ParticleSystem`): `Initial`, `Emission`, `Shape`, `Renderer` start enabled; others need `Enabled = true`.

```csharp
using Prowl.Runtime;
using Prowl.Runtime.ParticleSystem;

public sealed class MuzzleFlash : Component
{
    public ParticleSystemComponent Flash;

    public override void Start()
    {
        Flash.Looping = false;
        Flash.PlayOnEnable = false;
        Flash.Emission.RateOverTime.ConstantValue = 0f;
        Flash.Initial.StartLifetime.ConstantValue = 0.05f;
        Flash.Initial.StartSpeed.ConstantValue = 0f;
    }

    public void Fire() => Flash.Emit(6);
}
```

Look up `Material`, `Shader`, `Camera`, `VolumeProfile`, `Light` and `ParticleSystemComponent` with `api --type`.
