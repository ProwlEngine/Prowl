// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using static Prowl.Editor.GUI.EditorGUI;
using static Prowl.Graphite.Rendering.PropertyIDText;

using Color = System.Drawing.Color;
using Material = Prowl.Runtime.Resources.Material;
using MaterialProperty = Prowl.Graphite.Rendering.MaterialProperty;
using Shader = Prowl.Runtime.Resources.Shader;
namespace Prowl.Editor.GUI.Panels;

public class EnvironmentPanel : DockPanel
{
    [MenuItem("Window/General/Environment", priority: 6)]
    static void Open() => EditorApplication.Instance?.OpenPanel<EnvironmentPanel>();

    public override string Title => Loc.Get("panel.environment");
    public override string Icon => EditorIcons.Sun;

    private string _cat = "sky";

    // label holds a localization key, resolved via Loc.Get at render (see the Sidebar call).
    private static readonly (string id, string label, string icon)[] s_cats =
    [
        ("sky",      "env.tab_sky",      EditorIcons.Sun),
        ("fog",      "env.tab_fog",      EditorIcons.Cloud),
        ("ambient",  "env.tab_ambient",  EditorIcons.Lightbulb),
    ];

    public override void OnGUI(Paper paper, float width, float height)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        IReadOnlyList<(string Id, int Order, PanelSection Section)> sections = PanelSections.For(typeof(EnvironmentPanel));
        foreach ((_, _, PanelSection section) in sections) section.Update();

        Scene scene = EditorSceneManager.EditedWorld;
        if (scene.IsNotValid())
        {
            paper.Box("env_noscene").Height(30)
                .Text(Loc.Get("selector.no_scene"), font).TextColor(EditorTheme.Ink300)
                .FontSize(EditorTheme.FontSize).Alignment(TextAlignment.MiddleCenter);
            return;
        }

        using (paper.Row("env_root").Width(width).Height(height).Clip().Enter())
        {
            (string id, string, string icon)[] cats = [.. s_cats.Select(c => (c.id, Loc.Get(c.label), c.icon)), .. sections.Select(c => (c.Id, c.Section.Title, c.Section.Icon))];
            if (!cats.Any(c => c.id == _cat)) _cat = "sky";
            float side = EditorGUI.Sidebar(paper, "env_side", cats, _cat, c => _cat = c);
            paper.Box("env_vdiv").Width(1).BackgroundColor(EditorTheme.BorderSoft).IsNotInteractable();

            Origami.ScrollView(paper, "env_scroll", width - side - 1, height).Body(() =>
            {
                using (paper.Column("env_content").Height(UnitValue.Auto).Padding(0, 0, 8, 12).Enter())
                {
                    switch (_cat)
                    {
                        case "fog":      DrawFogSection(paper, "env_fog", font, scene); DrawVolumetricFogSection(paper, "env_vfog", scene); break;
                        case "ambient":  DrawAmbientSection(paper, "env_amb", font, scene); break;
                        case "sky":      DrawSkySection(paper, "env_sky", font, scene); DrawCloudsSection(paper, "env_clouds", scene); break;
                        default:         sections.FirstOrDefault(c => c.Id == _cat).Section?.Draw(paper, $"env_{_cat}"); break;
                    }
                }
            });
        }
    }

    private static readonly (BuiltInSky Sky, string Label)[] s_newSkies =
    [
        (BuiltInSky.Procedural, "env.sky_procedural"),
        (BuiltInSky.Gradient, "env.sky_gradient"),
        (BuiltInSky.Cubemap, "env.sky_cubemap"),
        (BuiltInSky.Panorama, "env.sky_panorama"),
    ];

    private static void DrawSkySection(Paper paper, string id, Scribe.FontFile font, Scene scene)
    {
        SceneEnvironment env = scene.Environment;

        EditorGUI.SectionHeader(paper, $"{id}_h", Loc.Get("env.sky"), first: true);

        EditorGUI.SettingsRow(paper, $"{id}_mat", Loc.Get("env.sky_material"), () =>
            PropertyGridUtils.DrawField(paper, $"{id}_mat_v", "", typeof(Material), env.SkyMaterial,
                v => { RecordEnvironment("Sky Material"); env.SkyMaterial = v as Material; }, 0));

        EditorGUI.SettingsRow(paper, $"{id}_new", Loc.Get("env.new_sky"), () =>
        {
            using (paper.Row($"{id}_new_row").Height(28).Gap(6).Enter())
                foreach ((BuiltInSky sky, string label) in s_newSkies)
                    SmallButton(paper, $"{id}_new_{sky}", Loc.Get(label), () =>
                    {
                        RecordEnvironment("Sky Material");
                        env.SkyMaterial = SceneEnvironment.CreateSkyMaterial(sky);
                    });
        });

        Material? material = env.SkyMaterial;
        if (material.IsNotValid())
        {
            // Sky Color is the background when there is no sky material. With one it only stands in for the frames before
            // the sky draws and its ambient is first read back, which is nothing worth tuning, so it is only offered here.
            EditorGUI.SettingsRow(paper, $"{id}_bg", Loc.Get("env.background_color"), () =>
                Origami.ColorField(paper, $"{id}_bg_v", env.SkyColor, v => { RecordEnvironment("Background Color"); env.SkyColor = v; }).Show());
            Hint(paper, $"{id}_none", font, Loc.Get("env.no_sky_hint"));
        }
        else if (material.AssetID != Guid.Empty)
        {
            Hint(paper, $"{id}_asset", font, Loc.Get("env.sky_asset_hint"));
            EditorGUI.SettingsRow(paper, $"{id}_embed", "", () =>
                SmallButton(paper, $"{id}_embed_b", Loc.Get("env.make_embedded"), () =>
                {
                    RecordEnvironment("Sky Material");
                    env.SkyMaterial = material.Clone();
                }));
        }
        else
        {
            EditorGUI.SectionHeader(paper, $"{id}_h_props", Loc.Get("env.sky_properties"));
            Shader? shader = material.Shader;
            if (shader.IsValid())
            {
                Undo.InspectorBaseline(material);
                foreach (MaterialProperty prop in shader.Properties)
                    MaterialPropertyDrawer.DrawPropertyRow(paper, $"{id}_p_{prop.Name.Text()}", material, prop, () => Undo.InspectorChanged(material, ActiveSceneOwner));
                if (shader.Name == "Graphite/Sky/Procedural")
                    Hint(paper, $"{id}_sun", font, Loc.Get("env.sun_auto"));
            }
        }

        EditorGUI.SectionHeader(paper, $"{id}_h_cap", Loc.Get("env.sky_capture"));
        SceneEnvironment.SkyCaptureSettings capture = env.SkyCapture;
        void Capture() { RecordEnvironment("Sky Capture"); env.SkyCapture = capture; }
        EditorGUI.SettingsRow(paper, $"{id}_cap_mode", Loc.Get("env.mode"), () =>
            EditorGUI.EnumDropdown(paper, $"{id}_cap_mode_v", capture.Mode, v => { capture.Mode = v; Capture(); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_cap_res", Loc.Get("env.capture_resolution"), () =>
            Origami.IntSlider(paper, $"{id}_cap_res_v", capture.Resolution, v => { capture.Resolution = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(v, 16, 2048)); Capture(); }, 16, 2048).Show());
        if (capture.Mode == SkyCaptureMode.OnChange)
            EditorGUI.SettingsRow(paper, $"{id}_cap_int", Loc.Get("env.capture_interval"), () =>
                Origami.IntSlider(paper, $"{id}_cap_int_v", capture.Interval, v => { capture.Interval = v; Capture(); }, 1, 30).Show());
    }

    private static void DrawFogSection(Paper paper, string id, Scribe.FontFile font, Scene scene)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h", Loc.Get("env.fog"), first: true);

        SceneEnvironment.FogSettings fog = scene.Environment.Fog;
        void Apply() { RecordEnvironment("Fog"); scene.Environment.Fog = fog; }

        EditorGUI.SettingsRow(paper, $"{id}_mode", Loc.Get("env.mode"), () =>
            EditorGUI.EnumDropdown(paper, $"{id}_mode_v", fog.Mode, v => { fog.Mode = v; Apply(); }).Show());

        if (fog.Mode == FogMode.Off) return;

        EditorGUI.SettingsToggle(paper, $"{id}_sky", Loc.Get("env.fog_use_sky"), fog.UseSky, v => { fog.UseSky = v; Apply(); });
        if (!fog.UseSky)
        {
            EditorGUI.SettingsRow(paper, $"{id}_color", Loc.Get("env.color"), () =>
                Origami.ColorField(paper, $"{id}_color_v", fog.Color, v => { fog.Color = v; Apply(); }).Show());
            EditorGUI.SettingsRow(paper, $"{id}_int", Loc.Get("env.intensity") + " (nits)", () =>
                Origami.NumericField<float>(paper, $"{id}_int_v", fog.Intensity, v => { fog.Intensity = MathF.Max(0f, v); Apply(); }).Show());
        }

        if (fog.Mode == FogMode.Linear)
        {
            EditorGUI.SettingsRow(paper, $"{id}_start", Loc.Get("env.start_distance"), () =>
                Origami.NumericField<float>(paper, $"{id}_start_v", fog.Start, v => { fog.Start = v; Apply(); }).Show());
            EditorGUI.SettingsRow(paper, $"{id}_end", Loc.Get("env.end_distance"), () =>
                Origami.NumericField<float>(paper, $"{id}_end_v", fog.End, v => { fog.End = v; Apply(); }).Show());
        }
        else
        {
            EditorGUI.SettingsRow(paper, $"{id}_density", Loc.Get("env.density"), () =>
                Origami.Slider(paper, $"{id}_density_v", fog.Density, v => { fog.Density = v; Apply(); }, 0f, 0.1f).Format("F4").Show());
        }
    }

    private static void DrawCloudsSection(Paper paper, string id, Scene scene)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h", Loc.Get("env.volumetric_clouds"));

        SceneEnvironment.VolumetricCloudsSettings clouds = scene.Environment.VolumetricClouds;
        static void Record() => RecordEnvironment("Clouds");

        EditorGUI.SettingsToggle(paper, $"{id}_on", Loc.Get("env.enabled"), clouds.Enabled, v => { Record(); clouds.Enabled = v; });
        if (!clouds.Enabled) return;

        EditorGUI.SettingsRow(paper, $"{id}_coverage", Loc.Get("env.coverage"), () =>
            Origami.Slider(paper, $"{id}_coverage_v", clouds.Coverage, v => { Record(); clouds.Coverage = v; }, 0f, 1f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_density", Loc.Get("env.density"), () =>
            Origami.Slider(paper, $"{id}_density_v", clouds.Density, v => { Record(); clouds.Density = v; }, 0f, 4f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_altitude", Loc.Get("env.altitude"), () =>
            Origami.NumericField<float>(paper, $"{id}_altitude_v", clouds.Altitude, v => { Record(); clouds.Altitude = v; }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_thickness", Loc.Get("env.thickness"), () =>
            Origami.NumericField<float>(paper, $"{id}_thickness_v", clouds.Thickness, v => { Record(); clouds.Thickness = MathF.Max(1f, v); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_wind", Loc.Get("env.wind_speed"), () =>
            Origami.NumericField<float>(paper, $"{id}_wind_v", clouds.WindSpeed, v => { Record(); clouds.WindSpeed = v; }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_winddir", Loc.Get("env.wind_direction"), () =>
            Origami.Slider(paper, $"{id}_winddir_v", clouds.WindDirection, v => { Record(); clouds.WindDirection = v; }, 0f, 360f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_sun", Loc.Get("env.sun_brightness"), () =>
            Origami.Slider(paper, $"{id}_sun_v", clouds.SunBrightness, v => { Record(); clouds.SunBrightness = v; }, 0f, 6f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_ambient", Loc.Get("env.ambient_brightness"), () =>
            Origami.Slider(paper, $"{id}_ambient_v", clouds.AmbientBrightness, v => { Record(); clouds.AmbientBrightness = v; }, 0f, 4f).Show());
        EditorGUI.SettingsToggle(paper, $"{id}_temporal", Loc.Get("env.temporal"), clouds.Temporal, v => { Record(); clouds.Temporal = v; });
        EditorGUI.SettingsRow(paper, $"{id}_shadow", Loc.Get("env.shadow_resolution"), () =>
            Origami.NumericField<int>(paper, $"{id}_shadow_v", clouds.ShadowResolution, v => { Record(); clouds.ShadowResolution = Math.Clamp(v, 64, 2048); }).Show());
        EditorGUI.SettingsToggle(paper, $"{id}_high", Loc.Get("env.high_layer"), clouds.HighLayer, v => { Record(); clouds.HighLayer = v; });
    }

    private static void DrawVolumetricFogSection(Paper paper, string id, Scene scene)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h", Loc.Get("env.volumetric_fog"));

        SceneEnvironment.VolumetricFogSettings fog = scene.Environment.VolumetricFog;
        void Apply() { RecordEnvironment("Volumetric Fog"); scene.Environment.VolumetricFog = fog; }

        EditorGUI.SettingsToggle(paper, $"{id}_on", Loc.Get("env.enabled"), fog.Enabled, v => { fog.Enabled = v; Apply(); });
        if (!fog.Enabled) return;

        EditorGUI.SettingsRow(paper, $"{id}_density", Loc.Get("env.density"), () =>
            Origami.Slider(paper, $"{id}_density_v", fog.Density, v => { fog.Density = v; Apply(); }, 0f, 0.2f).Format("F4").Show());
        EditorGUI.SettingsRow(paper, $"{id}_base", Loc.Get("env.base_height"), () =>
            Origami.NumericField<float>(paper, $"{id}_base_v", fog.BaseHeight, v => { fog.BaseHeight = v; Apply(); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_falloff", Loc.Get("env.height_falloff"), () =>
            Origami.Slider(paper, $"{id}_falloff_v", fog.HeightFalloff, v => { fog.HeightFalloff = v; Apply(); }, 0f, 1f).Format("F3").Show());
        EditorGUI.SettingsRow(paper, $"{id}_albedo", Loc.Get("env.albedo"), () =>
            Origami.ColorField(paper, $"{id}_albedo_v", fog.Albedo, v => { fog.Albedo = v; Apply(); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_aniso", Loc.Get("env.anisotropy"), () =>
            Origami.Slider(paper, $"{id}_aniso_v", fog.Anisotropy, v => { fog.Anisotropy = v; Apply(); }, -0.95f, 0.95f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_ambient", Loc.Get("env.ambient_scale"), () =>
            Origami.Slider(paper, $"{id}_ambient_v", fog.AmbientScale, v => { fog.AmbientScale = v; Apply(); }, 0f, 4f).Show());
        EditorGUI.SettingsRow(paper, $"{id}_distance", Loc.Get("env.distance"), () =>
            Origami.NumericField<float>(paper, $"{id}_distance_v", fog.Distance, v => { fog.Distance = MathF.Max(1f, v); Apply(); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_slices", Loc.Get("env.slices"), () =>
            Origami.NumericField<int>(paper, $"{id}_slices_v", fog.Slices, v => { fog.Slices = Math.Clamp(v, 16, 256); Apply(); }).Show());
        EditorGUI.SettingsRow(paper, $"{id}_temporal", Loc.Get("env.temporal_blend"), () =>
            Origami.Slider(paper, $"{id}_temporal_v", fog.TemporalBlend, v => { fog.TemporalBlend = v; Apply(); }, 0f, 0.98f).Show());
    }

    private static void DrawAmbientSection(Paper paper, string id, Scribe.FontFile font, Scene scene)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h", Loc.Get("env.ambient_lighting"), first: true);

        SceneEnvironment.AmbientSettings ambient = scene.Environment.Ambient;
        void Apply() { RecordEnvironment("Ambient"); scene.Environment.Ambient = ambient; }

        EditorGUI.SettingsRow(paper, $"{id}_mode", Loc.Get("env.mode"), () =>
            EditorGUI.EnumDropdown(paper, $"{id}_mode_v", ambient.Mode, v => { ambient.Mode = v; Apply(); }).Show());

        if (ambient.Mode == AmbientMode.Sky)
            EditorGUI.SettingsRow(paper, $"{id}_int", Loc.Get("env.intensity"), () =>
                Origami.Slider(paper, $"{id}_int_v", ambient.Intensity, v => { ambient.Intensity = v; Apply(); }, 0f, 4f).Show());
        else
            EditorGUI.SettingsRow(paper, $"{id}_int", Loc.Get("env.intensity") + " (nits)", () =>
                Origami.NumericField<float>(paper, $"{id}_int_v", ambient.Intensity, v => { ambient.Intensity = MathF.Max(0f, v); Apply(); }).Show());

        switch (ambient.Mode)
        {
            case AmbientMode.Uniform:
                EditorGUI.SettingsRow(paper, $"{id}_color", Loc.Get("env.color"), () =>
                    Origami.ColorField(paper, $"{id}_color_v", ambient.Color, v => { ambient.Color = v; Apply(); }).Show());
                break;
            case AmbientMode.Hemisphere:
                EditorGUI.SettingsRow(paper, $"{id}_sky", Loc.Get("env.sky_color"), () =>
                    Origami.ColorField(paper, $"{id}_sky_v", ambient.SkyColor, v => { ambient.SkyColor = v; Apply(); }).Show());
                EditorGUI.SettingsRow(paper, $"{id}_gnd", Loc.Get("env.ground_color"), () =>
                    Origami.ColorField(paper, $"{id}_gnd_v", ambient.GroundColor, v => { ambient.GroundColor = v; Apply(); }).Show());
                break;
            default:
                Hint(paper, $"{id}_hint", font, Loc.Get("env.sky_ambient_hint"));
                break;
        }
    }

    // Settings are the active section's, recorded against that section so an undo after the active scene changed still
    // reaches and marks the right one.
    private static UndoOwner ActiveSceneOwner => UndoOwner.OfScene(EditorSceneManager.SceneOf(EditorSceneManager.EditedWorld.ActiveSection));

    private static void RecordEnvironment(string name)
    {
        SceneSection section = EditorSceneManager.EditedWorld.ActiveSection;
        Undo.RecordObject(() => section.IsLoaded ? section.Environment : null, ActiveSceneOwner, name);
    }

    private static void Hint(Paper paper, string id, Scribe.FontFile font, string text)
        => paper.Box(id).Height(20).MarginLeft(Origami.Current.Metrics.PaddingLarge)
            .Text(text, font).TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);

    private static void SmallButton(Paper paper, string id, string label, Action onClick)
        => Origami.Button(paper, id, label, onClick).Small().Show();
}
