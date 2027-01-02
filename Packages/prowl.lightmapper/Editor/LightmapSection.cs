// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;

using Action = System.Action;

[assembly: EngineModule(typeof(Prowl.Editor.Lightmapping.LightmapBakeModule))]

namespace Prowl.Editor.Lightmapping;

internal sealed class LightmapBakeModule : EngineModule
{
    public override void Initialize() => LightmapSection.ShowBake();

    public override void BeginFrame() => LightmapSection.Poll();
}

[EditorSlot(typeof(EnvironmentPanel), "lightmap", Order = 30, Title = "env.tab_lightmap", Icon = EditorIcons.TableCellsLarge)]
internal sealed class LightmapSection : EditorSlot
{
    // Outlives the section, which a script reload replaces while a bake may be running
    private static readonly LightmapBakeService s_bake = new();

    internal static void Poll() => s_bake.Poll();

    /// <summary>Shows a bake that a script reload interrupted in the status bar again.</summary>
    internal static void ShowBake() => s_bake.ShowTask();

    public override void Draw(Paper paper, string id, object? context)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        Scene scene = EditorSceneManager.EditedWorld;
        if (font == null || scene.IsNotValid()) return;

        // IsBaking alone doesn't say WHICH scene it's for - only one bake can run at a time, so
        // switching to a different scene while it's in flight must not show this scene as baking too. During play the
        // bake of the edit world still shows, with its progress and Cancel.
        bool baking = s_bake.IsBaking && (s_bake.TargetScene == scene || (Application.IsPlaying && s_bake.TargetScene == EditorSceneManager.EditWorld));
        LightmapBakeSettings s = scene.LightmapBake;
        SceneSection section = scene.ActiveSection;
        void Record() => Undo.RecordObject(() => section.IsLoaded ? section.LightmapBake : null, UndoOwner.OfScene(EditorSceneManager.SceneOf(section)), "Lightmap Settings");

        EditorGUI.SectionHeader(paper, $"{id}_h_res", Loc.Get("game.resolution"), first: true);

        EditorGUI.SettingsRow(paper, $"{id}_size", Loc.Get("env.atlas_size"), () =>
            Origami.IntSlider(paper, $"{id}_size_v", s.AtlasSize, v => { if (!baking) { Record(); s.AtlasSize = v; } }, 256, 4096).Show());
        EditorGUI.SettingsRow(paper, $"{id}_tpu", Loc.Get("env.texels_unit"), () =>
            Origami.Slider(paper, $"{id}_tpu_v", s.TexelsPerUnit, v => { if (!baking) { Record(); s.TexelsPerUnit = v; } }, 1f, 100f).Format("F0").Show());
        EditorGUI.SettingsRow(paper, $"{id}_dil", Loc.Get("env.padding_dilate"), () =>
            Origami.IntSlider(paper, $"{id}_dil_v", s.DilatePixels, v => { if (!baking) { Record(); s.DilatePixels = v; } }, 0, 16).Show());

        EditorGUI.SectionHeader(paper, $"{id}_h_qual", Loc.Get("env.quality"));

        EditorGUI.SettingsRow(paper, $"{id}_bnc", Loc.Get("env.bounces"), () =>
            Origami.IntSlider(paper, $"{id}_bnc_v", s.Bounces, v => { if (!baking) { Record(); s.Bounces = v; } }, 0, 8).Show());
        EditorGUI.SettingsRow(paper, $"{id}_smp", Loc.Get("env.indirect_samples"), () =>
            Origami.IntSlider(paper, $"{id}_smp_v", s.Samples, v => { if (!baking) { Record(); s.Samples = v; } }, 1, 1024).Show());
        EditorGUI.SettingsRow(paper, $"{id}_psmp", Loc.Get("env.probe_samples"), () =>
            Origami.IntSlider(paper, $"{id}_psmp_v", s.ProbeSamples, v => { if (!baking) { Record(); s.ProbeSamples = v; } }, 16, 2048).Show());
        EditorGUI.SettingsToggle(paper, $"{id}_cull", Loc.Get("env.backface_cull"), s.DoBackfaceCull, v => { if (!baking) { Record(); s.DoBackfaceCull = v; } });
        EditorGUI.SettingsRow(paper, $"{id}_spr", Loc.Get("env.sparse_stride"), () =>
            Origami.IntSlider(paper, $"{id}_spr_v", s.SparseStride, v => { if (!baking) { Record(); s.SparseStride = v; } }, 1, 16).Show());

        EditorGUI.SectionHeader(paper, $"{id}_h_env", Loc.Get("panel.environment"));
        EditorGUI.SettingsToggle(paper, $"{id}_sky", Loc.Get("env.bake_sky_gi"), s.BakeSkyLighting, v => { if (!baking) { Record(); s.BakeSkyLighting = v; } });

        EditorGUI.SectionHeader(paper, $"{id}_h_adv", Loc.Get("env.advanced"));
        EditorGUI.SettingsToggle(paper, $"{id}_alb", Loc.Get("env.ignore_albedo"), s.IgnoreAlbedo, v => { if (!baking) { Record(); s.IgnoreAlbedo = v; } });

        DrawBakeCard(paper, id, font, scene, s, baking);
    }

    private static void DrawBakeCard(Paper paper, string id, Scribe.FontFile font, Scene scene,
        LightmapBakeSettings s, bool baking)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        Scribe.FontFile semi = EditorTheme.FontSemiBold ?? font;
        bool hasBaked = LightmapBakeService.HasBakedData(scene);

        using (paper.Column($"{id}_card").Height(UnitValue.Auto).Margin(m.PaddingLarge, m.PaddingLarge, 16, 0)
            .Padding(12).Rounded(m.ContainerRounding).BackgroundColor(EditorTheme.Glass)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1).Gap(10).Enter())
        {
            if (baking)
            {
                Origami.ProgressBar(paper, $"{id}_pb", s_bake.Progress).Show();
                paper.Box($"{id}_status").Height(18)
                    .Text($"{s_bake.Status}  ({s_bake.Progress * 100f:F0}%)", font)
                    .TextColor(EditorTheme.Ink300).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                EditorGUI.CtaButton(paper, $"{id}_cancel", $"{EditorIcons.Xmark}  {Loc.Get("common.cancel")}", EditorTheme.Red400, () => s_bake.Cancel(), height: 34f);
            }
            else
            {
                using (paper.Row($"{id}_info").Height(UnitValue.Auto).MinHeight(18).Gap(8).Enter())
                {
                    paper.Box($"{id}_info_i").Width(14).Height(18).Margin(0, UnitValue.StretchOne).IsNotInteractable()
                        .Text(hasBaked ? EditorIcons.Check : EditorIcons.Sun, font)
                        .TextColor(hasBaked ? EditorTheme.Green400 : EditorTheme.Ink300)
                        .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);
                    paper.Box($"{id}_info_t").Height(18).IsNotInteractable()
                        .Text($"{s.AtlasSize}px atlas  ·  {s.Bounces} bounce{(s.Bounces == 1 ? "" : "s")}  ·  {s.TexelsPerUnit:F0} texels/unit", font)
                        .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);
                }

                using (paper.Row($"{id}_btns").Height(34).Gap(8).Enter())
                {
                    EditorGUI.CtaButton(paper, $"{id}s_bake", $"{EditorIcons.Sun}  {Loc.Get("env.generate_lighting")}", EditorTheme.Accent,
                        () =>
                        {
                            if (s_bake.IsBaking)
                            {
                                Toasts.Warning(Loc.Get("env.toast_bake_busy"), Loc.Get("env.toast_bake_busy_msg"));
                                return;
                            }
                            // A scene's pages go beside its file, so an untitled one is saved first.
                            if (LightmapBakeService.UntitledScene(scene) is { } untitled)
                            {
                                Toasts.Warning(Loc.Get("env.toast_bake_untitled"), Loc.Get("env.toast_bake_untitled_msg", new { name = untitled.Name }));
                                EditorApplication.PromptSaveAs(untitled, () => s_bake.Start(scene, scene.LightmapBake));
                                return;
                            }
                            s_bake.Start(scene, scene.LightmapBake);
                        }, grow: true, height: 34f);
                    if (hasBaked)
                        ChipButton(paper, $"{id}_clear", Loc.Get("console.clear"), () => s_bake.Clear(scene));
                }
            }
        }
    }

    private static void ChipButton(Paper paper, string id, string label, Action onClick)
        => Origami.Button(paper, id, label, onClick).Height(34).Show();
}
