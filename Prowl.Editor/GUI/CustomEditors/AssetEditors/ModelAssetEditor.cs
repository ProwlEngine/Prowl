using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Editor.GUI;
using Prowl.Editor.Importers;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

using SdfOptions = Prowl.Graphite.Rendering.SdfOptions;

namespace Prowl.Editor.Inspector;

// Targets the importer, not the asset type: a model imports into a PrefabAsset like any prefab,
// so keying on the asset would hand these files the generic prefab editor and drop the import settings.
[CustomAssetEditor(typeof(Importers.EditorModelImporter))]
public class ModelAssetEditor : ImportSettingsEditor
{
    /// <summary>The extension slot under a humanoid rig's settings. Its target is the <see cref="Avatar"/>.</summary>
    public const string HumanoidSlot = "humanoid";

    private enum Tab { Model, Animation, Materials }

    /// <summary>What the inspector is showing for one model, kept per asset: the tab and the preview's playhead.</summary>
    private sealed class ViewState
    {
        public Tab Tab;
        public int Clip = -1;
        public bool Playing = true;
        public float Time;
        public double LastFrame = -1;
        public readonly ClipEventTrack Events = new();
    }

    private static readonly Dictionary<Guid, ViewState> s_views = [];

    // The list of frame rates. 0 = keep the original rate.
    private static readonly float[] s_sampleRates = [0f, 15f, 24f, 25f, 30f, 48f, 50f, 60f, 120f];

    private static ViewState View(Guid guid, ModelStats stats)
    {
        if (!s_views.TryGetValue(guid, out ViewState? state))
        {
            s_views[guid] = state = new ViewState();

            // Default to the first tab that has content.
            if (stats.AvatarCount > 0 || stats.AnimationCount > 0)
                state.Tab = Tab.Animation;
            else if (stats.MaterialCount > 0)
                state.Tab = Tab.Materials;
            else
                state.Tab = Tab.Model;
        }
        return state;
    }

    protected override bool ApplyState(AssetEntry entry, EngineObject? asset)
    {
        if (!base.ApplyState(entry, asset)) return false;

        // Reimporting rebuilds every mesh this model owns, so the cached previews are stale.
        PreviewWidget.For(entry.Guid, showGrid: true).Invalidate();
        foreach (SubAssetEntry sub in entry.SubAssets)
            PreviewWidget.Invalidate(sub.Guid);
        s_views.Remove(entry.Guid);
        return true;
    }

    protected override void RevertState(AssetEntry entry, EngineObject? asset, EchoObject baseline)
    {
        base.RevertState(entry, asset, baseline);
        PreviewWidget.For(entry.Guid, showGrid: true).Invalidate();
    }

    // Settings live in the compound rather than in fields, so there is one copy of each value and
    // nothing to keep in sync. Reads never create anything, materialising a key just by
    // looking at it would register as an edit and ask to apply a change nobody made.
    private static bool Bool(EchoObject? s, string key, bool fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.BoolValue : fallback;

    private static int Int(EchoObject? s, string key, int fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.IntValue : fallback;

    private static float Float(EchoObject? s, string key, float fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.FloatValue : fallback;

    private static string Str(EchoObject? s, string key, string fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.StringValue ?? fallback : fallback;

    private static EchoObject? Anim(EchoObject s) => Importers.ModelImportOverrides.ReadAnimationBlock(s);

    /// <summary>Reads the rig type from the settings being edited, which may not have been applied yet.</summary>
    private static ModelRigType RigType(EchoObject? s) => (ModelRigType)Int(Anim(s), "rigType", (int)ModelRigType.Generic);

    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        // Include the GUID in element IDs so Paper UI state is unique per asset
        id = $"{id}_{entry.Guid:N}";

        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;

        ModelStats stats = GetStats(entry);
        ViewState view = View(entry.Guid, stats);

        EchoObject settings = Settings(entry);

        // Show a preview scene.
        var model = asset as PrefabAsset;
        PreviewRenderer? preview = model.IsValid()
            ? PreviewWidget.For(entry.Guid, showGrid: true).Get(model, p => p.SetupForPrefab(model))
            : null;

        if (preview != null)
        {
            DrawPreview(paper, id, m, preview, view, RigType(settings) != ModelRigType.None);
            DrawStats(paper, id, m, font, stats);
        }

        DrawTabs(paper, id, view, entry, stats);

        switch (view.Tab)
        {
            case Tab.Animation: DrawAnimationTab(paper, id, m, font, settings, entry, preview, view, stats); break;
            case Tab.Materials: DrawMaterialsTab(paper, id, m, font, settings, entry); break;
            default: DrawModelTab(paper, id, m, settings); break;
        }

        DrawApplyRevertBar(paper, id, entry, asset);

        // Reimport stays available when there is nothing pending, for re-running the import as-is.
        if (!HasPendingChanges(entry, asset))
        {
            using (paper.Box($"{id}_reimport_w").Width(UnitValue.Auto).Height(UnitValue.Auto)
                .Margin(m.PaddingLarge, m.SpacingLarge).Enter())
                Origami.Button(paper, $"{id}_reimport", $"{EditorIcons.ArrowsRotate}  Reimport", () =>
                {
                    PreviewWidget.For(entry.Guid, showGrid: true).Invalidate();
                    s_views.Remove(entry.Guid);
                    EditorAssetBackend.Instance?.Reimport(entry.Guid);
                }).Primary().Height(30).Show();
        }
    }

    // ---- preview ------------------------------------------------------------------------------

    /// <summary>Draws the model preview, playing the selected clip on it when <paramref name="animate"/> is set.</summary>
    private static void DrawPreview(Paper paper, string id, OrigamiMetrics m, PreviewRenderer preview, ViewState view, bool animate)
    {
        AdvanceClip(paper, preview, view, animate);

        using (paper.Box($"{id}_previewCard").Height(200)
            .Margin(m.PaddingLarge, m.PaddingLarge, m.PaddingLarge, m.Spacing)
            .Rounded(m.ContainerRounding).Clip()
            .BackgroundColor(EditorTheme.Neutral300)
            .BorderColor(EditorTheme.BorderSoft).BorderWidth(1)
            .JustifyContent(LayoutJustification.Center).AlignItems(LayoutAlignment.Center).Enter())
        {
            preview.DrawPreview(paper, $"{id}_preview", 184, 184);
        }
    }

    /// <summary>
    /// Moves the preview's playhead on the UI clock and poses the model. When <paramref name="animate"/>
    /// is off the playhead holds still, so the model stays frozen on the current frame.
    /// </summary>
    private static void AdvanceClip(Paper paper, PreviewRenderer preview, ViewState view, bool animate)
    {
        if (!preview.CanAnimate) return;

        // The preview starts playing on its own.
        if (view.Clip < 0 && preview.Clips.Count > 0) view.Clip = 0;

        AnimationClip? clip = view.Clip >= 0 && view.Clip < preview.Clips.Count ? preview.Clips[view.Clip] : null;
        double now = paper.Time;
        double elapsed = view.LastFrame < 0 || !animate ? 0 : now - view.LastFrame;
        view.LastFrame = now;

        // Frozen rather than put in the reference pose: a reference pose is every rotation at zero, which for
        // many clips (BVH in particular) lays the bones out in a line rather than in any pose a body takes.
        if (animate && view.Playing && clip.IsValid() && clip!.Duration > 0f)
        {
            view.Time += (float)elapsed / clip.Duration;
            view.Time -= MathF.Floor(view.Time);
        }

        preview.PoseAt(clip, view.Time);
    }

    private record struct ModelStats(int SubAssetCount, int MeshCount, int AvatarCount, int AnimationCount, int MaterialCount);
    private static ModelStats GetStats(AssetEntry entry)
    {
        int meshCount = 0, matCount = 0, animCount = 0, avatarCount = 0;
        foreach (SubAssetEntry sub in entry.SubAssets)
        {
            Type? t = sub.Type;
            if (t == null) continue;
            if (typeof(Mesh).IsAssignableFrom(t)) meshCount++;
            else if (typeof(Material).IsAssignableFrom(t)) matCount++;
            else if (typeof(AnimationClip).IsAssignableFrom(t)) animCount++;
            else if (typeof(Avatar).IsAssignableFrom(t)) avatarCount++;
        }
        return new ModelStats(SubAssetCount: entry.SubAssets.Length, MeshCount: meshCount, AvatarCount: avatarCount, AnimationCount: animCount, MaterialCount: matCount);
    }

    private static void DrawStats(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, ModelStats stats)
    {
        using (paper.Row($"{id}_stats").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge).Gap(m.SpacingMedium).Enter())
        {
            EditorGUI.StatChip(paper, $"{id}_st_meshes", $"{stats.MeshCount} {(stats.MeshCount == 1 ? "Mesh" : "Meshes")}", font);
            EditorGUI.StatChip(paper, $"{id}_st_mats", $"{stats.MaterialCount} {(stats.MaterialCount == 1 ? "Material" : "Materials")}", font);
            if (stats.AnimationCount > 0)
                EditorGUI.StatChip(paper, $"{id}_st_anims", $"{stats.AnimationCount} {(stats.AnimationCount == 1 ? "Animation" : "Animations")}", font);
            EditorGUI.StatChip(paper, $"{id}_st_subs", $"{stats.SubAssetCount} Sub-Assets", font);
            paper.Box($"{id}_st_pad").Height(1).IsNotInteractable();
        }
    }

    private static void DrawTabs(Paper paper, string id, ViewState view, AssetEntry entry, ModelStats stats)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        using (paper.Box($"{id}_tabsRow").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.Spacing).Enter())
        {
            Origami.Tabs(paper, $"{id}_tabs", (int)view.Tab, i => view.Tab = (Tab)i)
                .Underline()
                .Tab("Model")
                .Tab("Animation", null, stats.AnimationCount > 0 ? stats.AnimationCount.ToString() : null)
                .Tab("Materials")
                .Show();
        }
    }

    // ---- model --------------------------------------------------------------------------------

    private static void DrawModelTab(Paper paper, string id, OrigamiMetrics m, EchoObject settings)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h_geometry", "Geometry", first: true);

        EditorGUI.Row(paper, $"{id}_unitScale", "Unit Scale", () =>
            Origami.NumericField<float>(paper, $"{id}_unitScale_v", Float(settings, "unitScale", 1f),
                v => settings["unitScale"] = new EchoObject(v)).Show());

        EditorGUI.SettingsToggle(paper, $"{id}_genNormals", "Generate Normals", Bool(settings, "generateNormals", true),
            v => settings["generateNormals"] = new EchoObject(v), separator: false);

        EditorGUI.SettingsToggle(paper, $"{id}_smoothNormals", "Smooth Normals", Bool(settings, "generateSmoothNormals", false),
            v => settings["generateSmoothNormals"] = new EchoObject(v), separator: false);

        EditorGUI.SettingsToggle(paper, $"{id}_tangents", "Calculate Tangents", Bool(settings, "calculateTangents", true),
            v => settings["calculateTangents"] = new EchoObject(v), separator: false);

        EditorGUI.SettingsToggle(paper, $"{id}_impBlendShapes", "Import Blend Shapes", Bool(settings, "importBlendShapes", true),
            v => settings["importBlendShapes"] = new EchoObject(v), separator: false);

        // Lightmapping generates a UV2 atlas for every mesh via Prowl.Unwrapper. Off by default:
        // it's slow (a full unwrap per mesh) and some models already ship their own UV2.
        EditorGUI.SettingsToggle(paper, $"{id}_lightmapUVs", "Generate Lightmap UVs (slow)", Bool(settings, "generateLightmapUVs", false),
            v => settings["generateLightmapUVs"] = new EchoObject(v), separator: false);

        EditorGUI.SettingsToggle(paper, $"{id}_lods", "Generate LODs", Bool(settings, "generateLods", true),
            v => settings["generateLods"] = new EchoObject(v), separator: false);
        if (Bool(settings, "generateLods", true))
            EditorGUI.Row(paper, $"{id}_lodError", "LOD Pixel Error", () =>
                Origami.NumericField<float>(paper, $"{id}_lodError_v", Float(settings, "lodPixelError", 4f),
                    v => settings["lodPixelError"] = new EchoObject(MathF.Max(0.1f, v))).Min(0.1f).Show());

        EditorGUI.SectionHeader(paper, $"{id}_h_scene", "Scene");

        EditorGUI.SettingsToggle(paper, $"{id}_impCameras", "Import Cameras", Bool(settings, "importCameras", true),
            v => settings["importCameras"] = new EchoObject(v), separator: false);

        EditorGUI.SettingsToggle(paper, $"{id}_impLights", "Import Lights", Bool(settings, "importLights", true),
            v => settings["importLights"] = new EchoObject(v), separator: false);

        EditorGUI.Row(paper, $"{id}_sceneIndex", "Scene Index (-1 = default)", () =>
            Origami.NumericField<int>(paper, $"{id}_sceneIndex_v", Int(settings, "sceneIndex", -1),
                v => settings["sceneIndex"] = new EchoObject(v)).Min(-1).Show());

        EditorGUI.SectionHeader(paper, $"{id}_h_optimize", "Optimization");

        EditorGUI.SettingsToggle(paper, $"{id}_optMeshes", "Merge Sibling Meshes", Bool(settings, "optimizeMeshes", false),
            v => settings["optimizeMeshes"] = new EchoObject(v), separator: false);

        bool optimizeHierarchy = Bool(settings, "optimizeHierarchy", false);
        EditorGUI.SettingsToggle(paper, $"{id}_optGraph", "Collapse Empty Nodes", optimizeHierarchy,
            v => settings["optimizeHierarchy"] = new EchoObject(v), separator: false);

        if (optimizeHierarchy)
            EditorGUI.Row(paper, $"{id}_preserveNodes", "Never Collapse (comma separated)", () =>
                Origami.TextField(paper, $"{id}_preserveNodes_v", Str(settings, "preserveNodeNames", ""),
                    v => settings["preserveNodeNames"] = new EchoObject(v)).CommitOnEnter().Show());

        EditorGUI.SettingsToggle(paper, $"{id}_strict", "Fail On Validation Errors", Bool(settings, "strictValidation", false),
            v => settings["strictValidation"] = new EchoObject(v), separator: false);

        DrawSDFSection(paper, id, settings);
    }

    private static void DrawSDFSection(Paper paper, string id, EchoObject settings)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h_sdf", "Signed Distance Field");

        settings.TryGet(MeshSDFImport.Key, out EchoObject? sdf);

        // Older settings have no SDF block, so it is added on the first change
        void Set(string key, EchoObject value)
        {
            if (!settings.TryGet(MeshSDFImport.Key, out EchoObject? block))
            {
                MeshSDFImport.PopulateDefaults(settings);
                block = settings[MeshSDFImport.Key];
            }
            block[key] = value;
        }

        bool custom = Bool(sdf, MeshSDFImport.OverrideKey, false);
        EditorGUI.SettingsToggle(paper, $"{id}_sdfOverride", "Override Project Settings", custom,
            v => Set(MeshSDFImport.OverrideKey, new EchoObject(v)), separator: false);
        if (!custom) return;

        bool generate = Bool(sdf, MeshSDFImport.GenerateKey, true);
        EditorGUI.SettingsToggle(paper, $"{id}_sdfGenerate", "Generate SDFs", generate,
            v => Set(MeshSDFImport.GenerateKey, new EchoObject(v)), separator: false);
        if (!generate) return;

        EditorGUI.Row(paper, $"{id}_sdfVoxel", "Voxel Size", () =>
            Origami.NumericField<float>(paper, $"{id}_sdfVoxel_v", Float(sdf, MeshSDFImport.VoxelSizeKey, MeshSDFImport.Options.VoxelSize),
                v => Set(MeshSDFImport.VoxelSizeKey, new EchoObject(MathF.Max(0.001f, v)))).Min(0.001f).Show());

        EditorGUI.Row(paper, $"{id}_sdfMax", "Max Resolution", () =>
            Origami.NumericField<int>(paper, $"{id}_sdfMax_v", Int(sdf, MeshSDFImport.MaxResolutionKey, MeshSDFImport.Options.MaxResolution),
                v => Set(MeshSDFImport.MaxResolutionKey, new EchoObject(Math.Clamp(v, SdfOptions.MinResolution, 256))))
                .Min(SdfOptions.MinResolution).Max(256).Show());
    }

    // ---- rig ----------------------------------------------------------------------------------

    private static void DrawRigSection(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, EchoObject settings, AssetEntry entry)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h_rig", "Rig", first: true);

        // Humanoid maps the bones to the human body, which is what lets a clip play on another rig.
        ModelRigType rigType = RigType(settings);
        EditorGUI.EnumRow(paper, $"{id}_rigType", "Rig Type", rigType,
            v => Importers.ModelImportOverrides.AnimationBlock(settings)["rigType"] = new EchoObject((int)v));

        if (rigType == ModelRigType.None)
        {
            EditorGUI.Note(paper, $"{id}_rigNone", "This model imports as geometry only: no skeleton, and no animation.");
            return;
        }

        Avatar? avatar = FindAvatar(entry);
        if (avatar.IsNotValid())
        {
            EditorGUI.Note(paper, $"{id}_rigNoAvatar",
                "No rig has been built. Apply to build one; a rig is only built for models with skinned meshes or animation clips.");
            return;
        }

        EditorGUI.Row(paper, $"{id}_rigBones", "Bones", () =>
            paper.Box($"{id}_rigBones_v").Height(m.RowHeight).IsNotInteractable()
                .Text((avatar!.Skeleton?.BoneCount ?? 0).ToString(), font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft));

        EditorGUI.Row(paper, $"{id}_rigChannels", "Blend Shape Channels", () =>
            paper.Box($"{id}_rigChannels_v").Height(m.RowHeight).IsNotInteractable()
                .Text((avatar!.Skeleton?.FloatChannelCount ?? 0).ToString(), font).TextColor(EditorTheme.Ink400)
                .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft));

        if (rigType != ModelRigType.Humanoid) return;

        EditorGUI.SectionHeader(paper, $"{id}_h_humanoid", "Humanoid");

        if (avatar!.IsHuman)
        {
            int mapped = CountMappedBones(avatar);
            EditorGUI.Note(paper, $"{id}_rigOk",
                $"Mapped to the human body: {mapped} of {Prowl.Motion.HumanTrait.BoneCount} humanoid bones. Clips from this model retarget onto any humanoid rig.");
        }
        else
        {
            EditorGUI.Note(paper, $"{id}_rigFail",
                "The auto mapper could not recognise a humanoid in this skeleton, so the model plays as a generic rig and its clips will not retarget. Map the bones by hand in the Avatar editor.");
        }

        EditorSlots.Draw(typeof(ModelAssetEditor), HumanoidSlot, paper, id, new AssetSlotContext(entry.Guid, avatar));
    }


    private static Avatar? FindAvatar(AssetEntry entry)
    {
        foreach (SubAssetEntry sub in entry.SubAssets)
        {
            if (sub.Type == null || !typeof(Avatar).IsAssignableFrom(sub.Type)) continue;
            Avatar? avatar = AssetDatabase.Get<Avatar>(sub.Guid);
            if (avatar.IsValid()) return avatar;
        }
        return null;
    }

    private static int CountMappedBones(Avatar avatar)
    {
        Prowl.Motion.HumanDescription? description = avatar.Description;
        if (description == null) return 0;

        int mapped = 0;
        for (int i = 0; i < Prowl.Motion.HumanTrait.BoneCount; i++)
            if (description.GetSkeletonBoneIndex((Prowl.Motion.HumanBodyBone)i) >= 0) mapped++;
        return mapped;
    }

    // ---- animation ----------------------------------------------------------------------------

    private static void DrawAnimationTab(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        EchoObject settings, AssetEntry entry, PreviewRenderer? preview, ViewState view, ModelStats stats)
    {
        // The rig section is always shown: the clip count comes from the last import, which may have had no rig.
        DrawRigSection(paper, id, m, font, settings, entry);

        // Without a rig the import has nothing to play clips on, so it skips them and there is nothing more to set.
        if (RigType(settings) == ModelRigType.None) return;

        // With nothing imported there is nothing to configure, unless clips were turned off: then the toggle
        // has to stay, or there would be no way to turn them back on.
        bool importAnimations = Bool(Anim(settings), "importAnimations", true);
        if (stats.AnimationCount == 0 && importAnimations)
        {
            EditorGUI.SectionHeader(paper, $"{id}_h_clips", "Clips");
            EditorGUI.Note(paper, $"{id}_noClips", "This model has no animation clips.");
            return;
        }

        EditorGUI.SectionHeader(paper, $"{id}_h_animSettings", "Import");

        EditorGUI.SettingsToggle(paper, $"{id}_impAnimations", "Import Animations", importAnimations,
            v => Importers.ModelImportOverrides.AnimationBlock(settings)["importAnimations"] = new EchoObject(v), separator: false);

        // Model formats carry no looping flag, so the import decides.
        if (importAnimations)
        {
            EditorGUI.SettingsToggle(paper, $"{id}_loopAnims", "Loop Animations", Bool(Anim(settings), "loopAnimations", true),
                v => Importers.ModelImportOverrides.AnimationBlock(settings)["loopAnimations"] = new EchoObject(v), separator: false);

            // Any rate of zero or less keeps the original, so show them all as that.
            float sampleRate = MathF.Max(Float(Anim(settings), "animationSampleRate", 0f), 0f);
            static string GetSampleRateLabel(float r) => r <= 0f ? "Automatic" : $"{r:0.###} fps";
            EditorGUI.Row(paper, $"{id}_sampleRate", "Sample Rate", () =>
                EditorGUI.NumericDropdown(paper, $"{id}_sampleRate_v", sampleRate,
                    v => Importers.ModelImportOverrides.AnimationBlock(settings)["animationSampleRate"] = new EchoObject(v), s_sampleRates, GetSampleRateLabel).Show(),
                tooltip: "Resamples each clip at the given rate.\n\n" +
                "Automatic: samples each clip at the rate it was authored at, or 30 fps if the source rate is not available.");

            // Compression quantizes bone rotations, translations and scales to 16 bits; off keeps full precision.
            // Humanoid clips are baked to full precision muscle values, so the import never compresses them.
            if (RigType(settings) != ModelRigType.Humanoid)
                EditorGUI.SettingsToggle(paper, $"{id}_compressAnims", "Compress Animations", Bool(Anim(settings), "compressAnimations", true),
                    v => Importers.ModelImportOverrides.AnimationBlock(settings)["compressAnimations"] = new EchoObject(v), separator: false);
        }

        EditorGUI.SectionHeader(paper, $"{id}_h_clips", "Clips");

        if (preview == null || preview.Clips.Count == 0)
        {
            EditorGUI.Note(paper, $"{id}_noClips", "This model has no animation clips.");
            return;
        }

        DrawClipTable(paper, id, m, preview, view);
        DrawTransport(paper, id, m, font, preview, view);
        DrawClipSettings(paper, id, m, font, settings, preview, view);
    }

    /// <summary>The settings of the selected clip, keyed by its name in the file.</summary>
    private static void DrawClipSettings(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        EchoObject settings, PreviewRenderer preview, ViewState view)
    {
        if (view.Clip < 0 || view.Clip >= preview.Clips.Count) return;

        AnimationClip clip = preview.Clips[view.Clip];
        string sourceName = clip.SourceName.Length > 0 ? clip.SourceName : clip.Name;

        EchoObject? block = Importers.ModelImportOverrides.ReadClipBlock(settings, sourceName);
        EchoObject Write() => Importers.ModelImportOverrides.ClipBlock(settings, sourceName);

        EditorGUI.SectionHeader(paper, $"{id}_h_clipSettings", $"Clip: {clip.Name}");

        EditorGUI.Row(paper, $"{id}_clipName", "Name", () =>
            Origami.TextField(paper, $"{id}_clipName_v", Str(block, AnimationImportSettings.ClipName, sourceName),
                v => Write()[AnimationImportSettings.ClipName] = new EchoObject(v)).CommitOnEnter().Show());

        EditorGUI.SettingsToggle(paper, $"{id}_clipLoop", "Loop",
            Bool(block, AnimationImportSettings.ClipLoop, Bool(Anim(settings), "loopAnimations", true)),
            v => Write()[AnimationImportSettings.ClipLoop] = new EchoObject(v), separator: false);

        // Trimming is in seconds from the take's start.
        EditorGUI.Row(paper, $"{id}_clipTrimStart", "Trim Start (s)", () =>
            Origami.NumericField<float>(paper, $"{id}_clipTrimStart_v", Float(block, AnimationImportSettings.ClipTrimStart, 0f),
                v => Write()[AnimationImportSettings.ClipTrimStart] = new EchoObject(MathF.Max(0f, v))).Min(0f).Show());

        EditorGUI.Row(paper, $"{id}_clipTrimEnd", "Trim End (s, 0 = full)", () =>
            Origami.NumericField<float>(paper, $"{id}_clipTrimEnd_v", Float(block, AnimationImportSettings.ClipTrimEnd, 0f),
                v => Write()[AnimationImportSettings.ClipTrimEnd] = new EchoObject(MathF.Max(0f, v))).Min(0f).Show());

        // What the body does across the clip can move the character instead of staying in the pose.
        EditorGUI.SectionHeader(paper, $"{id}_h_clipRoot", "Root Motion");
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootTravel", "Travel",
            Bool(block, AnimationImportSettings.ClipRootTravel, true),
            v => Write()[AnimationImportSettings.ClipRootTravel] = new EchoObject(v), separator: false);
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootTurn", "Turn",
            Bool(block, AnimationImportSettings.ClipRootTurn, true),
            v => Write()[AnimationImportSettings.ClipRootTurn] = new EchoObject(v), separator: false);
        EditorGUI.SettingsToggle(paper, $"{id}_clipRootHeight", "Height",
            Bool(block, AnimationImportSettings.ClipRootHeight, false),
            v => Write()[AnimationImportSettings.ClipRootHeight] = new EchoObject(v), separator: false);

        // Markers the graph and gameplay read: footsteps, named moments, windows for warps and transitions.
        EditorGUI.SectionHeader(paper, $"{id}_h_clipEvents", "Events");
        view.Events.Draw(paper, $"{id}_clipEvents", font, settings, sourceName,
            clip.TakeStart, clip.Duration, view.Time, t =>
            {
                view.Time = Math.Clamp(t, 0f, 1f);
                view.Playing = false;
            });

        EditorGUI.Note(paper, $"{id}_clipTrimNote",
            $"The imported clip is {clip.Duration:0.00}s at {clip.FrameCount} frames. Trimming, renaming, root motion and events take effect on the next import. Event times are in seconds of the take, before trimming.");
    }

    private static void DrawClipTable(Paper paper, string id, OrigamiMetrics m, PreviewRenderer preview, ViewState view)
    {
        IReadOnlyList<AnimationClip> clips = preview.Clips;

        using (paper.Box($"{id}_clipTableWrap").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.Spacing).Enter())
        {
            // No internal scroll, the inspector scrolls instead.
            TableBuilder table = Origami.Table(paper, $"{id}_clipTable", view.Clip, i => Select(view, i))
                .Bordered(false)
                .RowHeight(m.RowHeight)
                .Column("Name", 2.2f)
                .Column("Length", 0.8f, align: TextAlignment.MiddleRight)
                .Column("Frames", 0.7f, align: TextAlignment.MiddleRight)
                .Column("Kind", 0.9f)
                .IsSelected(i => i == view.Clip)
                .OnSelectModified((i, _, _) => Select(view, i))
                .OnRowActivate(i => { Select(view, i); view.Playing = true; });

            foreach (AnimationClip clip in clips)
            {
                table.Row()
                    .Cell(clip.Name, EditorTheme.Ink700)
                    .CellRight($"{clip.Duration:0.00}s", EditorTheme.Ink400)
                    .CellRight(clip.FrameCount.ToString(), EditorTheme.Ink400)
                    .Cell(clip.Kind == AnimationClipKind.Humanoid ? "Humanoid" : "Skeletal", EditorTheme.Ink400);
            }

            table.Show();
        }
    }

    private static void Select(ViewState view, int index)
    {
        if (view.Clip == index) return;
        view.Clip = index;
        view.Time = 0f;
        view.Events.Reset();
    }

    private static void DrawTransport(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        PreviewRenderer preview, ViewState view)
    {
        if (!preview.CanAnimate)
        {
            EditorGUI.Note(paper, $"{id}_noRig", "The preview cannot play these clips: the model has no rig bound to it.");
            return;
        }

        AnimationClip? clip = view.Clip >= 0 && view.Clip < preview.Clips.Count ? preview.Clips[view.Clip] : null;
        if (clip.IsNotValid())
        {
            EditorGUI.Note(paper, $"{id}_pickClip", "Pick a clip to play it in the preview.");
            return;
        }

        using (paper.Row($"{id}_transport").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.Spacing).Gap(m.SpacingMedium)
            .AlignItems(LayoutAlignment.Center).Enter())
        {
            bool playing = view.Playing;
            ButtonBuilder play = Origami.IconButton(paper, $"{id}_playBtn", playing ? EditorIcons.CirclePause_I : EditorIcons.CirclePlay_I,
                () => view.Playing = !view.Playing).Small().Width(34).Height(26);
            if (playing) play.Primary();
            play.Show();

            using (paper.Box($"{id}_scrubWrap").Width(UnitValue.Stretch()).Height(26)
                .AlignItems(LayoutAlignment.Center).Enter())
            {
                // Scrubbing stops playback.
                Origami.Slider(paper, $"{id}_scrub", view.Time, v =>
                {
                    view.Time = Math.Clamp(v, 0f, 1f);
                    view.Playing = false;
                }, 0f, 1f).Show();
            }

            paper.Box($"{id}_timeLabel").Width(78).Height(26).IsNotInteractable()
                .Text($"{view.Time * clip!.Duration:0.00} / {clip.Duration:0.00}s", font)
                .TextColor(EditorTheme.Ink400).FontSize(EditorTheme.FontSizeSmall)
                .Alignment(TextAlignment.MiddleRight);
        }
    }

    // ---- materials and contents ----------------------------------------------------------------

    private static void DrawMaterialsTab(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, EchoObject settings, AssetEntry entry)
    {
        EditorGUI.SectionHeader(paper, $"{id}_h_matSettings", "Import", first: true);

        EditorGUI.SettingsToggle(paper, $"{id}_impMaterials", "Import Materials", Bool(settings, "importMaterials", true),
            v => settings["importMaterials"] = new EchoObject(v), separator: false);

        EditorGUI.SectionHeader(paper, $"{id}_h_matList", "Materials");

        List<MaterialSlot> slots = CollectMaterials(settings, entry);
        if (slots.Count == 0)
        {
            EditorGUI.Note(paper, $"{id}_noMats", "This model defines no materials.");
            return;
        }

        EditorGUI.Note(paper, $"{id}_matNote",
            "An extracted material is a real asset in the project: edits to it survive a reimport, and the model points at it. Delete it and the next import rebuilds an embedded one.");

        for (int i = 0; i < slots.Count; i++)
            DrawMaterialSlot(paper, $"{id}_mat{i}", m, font, settings, entry, slots[i]);
    }

    /// <summary>One material the model defines, and where it currently comes from.</summary>
    private readonly struct MaterialSlot
    {
        public MaterialSlot(string name, Guid embedded, Guid extracted, bool missing)
        {
            Name = name; Embedded = embedded; Extracted = extracted; Missing = missing;
        }

        public string Name { get; }
        /// <summary>The sub-asset this import built, or empty when the slot is extracted.</summary>
        public Guid Embedded { get; }
        /// <summary>The asset the settings point at, or empty when nothing is extracted.</summary>
        public Guid Extracted { get; }
        /// <summary>The settings point somewhere, but nothing is there any more.</summary>
        public bool Missing { get; }
    }

    // The full set is the materials this import owns plus the ones that were extracted out of it,
    // since an extracted material leaves no sub-asset behind.
    private static List<MaterialSlot> CollectMaterials(EchoObject settings, AssetEntry entry)
    {
        var slots = new List<MaterialSlot>();
        var seen = new HashSet<string>();

        foreach (SubAssetEntry sub in entry.SubAssets)
        {
            if (sub.Type == null || !typeof(Material).IsAssignableFrom(sub.Type)) continue;
            if (!seen.Add(sub.Name)) continue;
            slots.Add(new MaterialSlot(sub.Name, sub.Guid, Guid.Empty, false));
        }

        if (settings.TryGet(Importers.ModelImportKeys.MaterialRemap, out EchoObject remap))
            foreach (KeyValuePair<string, EchoObject> pair in remap.Tags)
            {
                if (!seen.Add(pair.Key)) continue;
                Guid guid = Guid.TryParse(pair.Value.StringValue, out Guid g) ? g : Guid.Empty;
                bool missing = guid == Guid.Empty || EditorAssetBackend.Instance?.GuidToPath(guid) == null;
                slots.Add(new MaterialSlot(pair.Key, Guid.Empty, guid, missing));
            }

        slots.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return slots;
    }

    private static void DrawMaterialSlot(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font,
        EchoObject settings, AssetEntry entry, MaterialSlot slot)
    {
        string state = slot.Extracted != Guid.Empty
            ? (slot.Missing ? "missing" : EditorAssetBackend.Instance?.GuidToPath(slot.Extracted) ?? "extracted")
            : "embedded";

        EditorGUI.Row(paper, $"{id}_row", slot.Name, () =>
        {
            using (paper.Row($"{id}_actions").Height(m.RowHeight).Gap(m.SpacingMedium).AlignItems(LayoutAlignment.Center).Enter())
            {
                paper.Box($"{id}_state").Width(UnitValue.Stretch()).Height(m.RowHeight).IsNotInteractable()
                    .Text(state, font)
                    .TextColor(slot.Missing ? EditorTheme.Red400 : EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);

                if (slot.Extracted == Guid.Empty)
                    SmallButton(paper, $"{id}_extract", "Extract", () => Extract(settings, entry, slot));
                else
                {
                    SmallButton(paper, $"{id}_reextract", slot.Missing ? "Re-extract" : "Replace", () => Extract(settings, entry, slot));
                    SmallButton(paper, $"{id}_reset", "Reset",
                        () => Importers.ModelImportOverrides.SetExtractedMaterial(settings, slot.Name, Guid.Empty));
                }
            }
        });
    }

    private static void Extract(EchoObject settings, AssetEntry entry, MaterialSlot slot)
    {
        // An extracted slot has no sub-asset to copy, so a re-extract needs the model reimported
        // against the embedded material first. Resetting is the way back to one.
        Guid source = slot.Embedded;
        if (source == Guid.Empty)
        {
            Debug.LogWarning($"[Model] '{slot.Name}' is already pointing at an asset. Reset it and apply, then extract again.");
            return;
        }

        Material? material = AssetDatabase.Get<Material>(source);
        if (material.IsNotValid())
        {
            Debug.LogWarning($"[Model] '{slot.Name}' could not be loaded, so there is nothing to extract.");
            return;
        }

        string? path = EditorAssetBackend.Instance?.GuidToPath(entry.Guid);
        Guid guid = Importers.ModelImportOverrides.ExtractMaterial(material!, path ?? "", slot.Name);
        if (guid == Guid.Empty) return;

        Core.Undo.RegisterImporterUndo(entry.Guid, "Extract Material");
        Importers.ModelImportOverrides.SetExtractedMaterial(settings, slot.Name, guid);
    }

    private static void SmallButton(Paper paper, string id, string label, Action onClick)
        => EditorGUI.PillButton(paper, id, label, active: false, onClick).Height(Origami.Current.Metrics.RowHeight - 2).Padding(10, 0);
}
