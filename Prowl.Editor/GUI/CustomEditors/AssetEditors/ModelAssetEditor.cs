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
    /// <summary>The slot model import tabs register in, each a <see cref="ModelImportTab"/>.</summary>
    public const string TabSlot = "tab";

    private const string ModelTab = "model";
    private const string MaterialsTab = "materials";

    /// <summary>What the inspector is showing for one model, kept per asset.</summary>
    private sealed class ViewState
    {
        public string Tab = ModelTab;
    }

    private static readonly Dictionary<Guid, ViewState> s_views = [];

    private static IEnumerable<(EditorSlotAttribute Attribute, ModelImportTab Tab)> ExtensionTabs()
    {
        foreach (EditorSlots.Entry entry in EditorSlots.For(typeof(ModelAssetEditor)))
            if (entry.Attribute.Slot == TabSlot && entry.Slot is ModelImportTab tab)
                yield return (entry.Attribute, tab);
    }

    private static string KeyOf(ModelImportTab tab) => tab.GetType().FullName ?? tab.GetType().Name;

    private static ViewState View(AssetEntry entry, ModelStats stats)
    {
        if (!s_views.TryGetValue(entry.Guid, out ViewState? state))
        {
            s_views[entry.Guid] = state = new ViewState();

            // Default to the first tab that has content.
            foreach ((EditorSlotAttribute _, ModelImportTab tab) in ExtensionTabs())
                if (tab.OpensFirst(entry)) { state.Tab = KeyOf(tab); return state; }
            state.Tab = stats.MaterialCount > 0 ? MaterialsTab : ModelTab;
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

    public override void OnGUI(Paper paper, string id, AssetEntry entry, EngineObject? asset)
    {
        // Include the GUID in element IDs so Paper UI state is unique per asset
        id = $"{id}_{entry.Guid:N}";

        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;
        OrigamiMetrics m = Origami.Current.Metrics;

        ModelStats stats = GetStats(entry);
        ViewState view = View(entry, stats);

        EchoObject settings = Settings(entry);

        // Show a preview scene.
        var model = asset as PrefabAsset;
        PreviewRenderer? preview = model.IsValid()
            ? PreviewWidget.For(entry.Guid, showGrid: true).Get(model, p => p.SetupForPrefab(model))
            : null;
        var context = new ModelSlotContext(entry, settings, preview);

        if (preview != null)
        {
            foreach ((EditorSlotAttribute _, ModelImportTab tab) in ExtensionTabs())
                tab.BeforePreview(paper, context);
            DrawPreview(paper, id, m, preview);
            DrawStats(paper, id, m, font, stats);
        }

        DrawTabs(paper, id, view, entry);

        if (view.Tab == ModelTab) DrawModelTab(paper, id, m, settings);
        else if (view.Tab == MaterialsTab) DrawMaterialsTab(paper, id, m, font, settings, entry);
        else
            foreach ((EditorSlotAttribute _, ModelImportTab tab) in ExtensionTabs())
                if (KeyOf(tab) == view.Tab) tab.Draw(paper, $"{id}_tab", context);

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

    private static void DrawPreview(Paper paper, string id, OrigamiMetrics m, PreviewRenderer preview)
    {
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

    private record struct ModelStats(int SubAssetCount, int MeshCount, int MaterialCount);
    private static ModelStats GetStats(AssetEntry entry)
    {
        int meshCount = 0, matCount = 0;
        foreach (SubAssetEntry sub in entry.SubAssets)
        {
            Type? t = sub.Type;
            if (t == null) continue;
            if (typeof(Mesh).IsAssignableFrom(t)) meshCount++;
            else if (typeof(Material).IsAssignableFrom(t)) matCount++;
        }
        return new ModelStats(SubAssetCount: entry.SubAssets.Length, MeshCount: meshCount, MaterialCount: matCount);
    }

    private static void DrawStats(Paper paper, string id, OrigamiMetrics m, Scribe.FontFile font, ModelStats stats)
    {
        using (paper.Row($"{id}_stats").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.SpacingLarge).Gap(m.SpacingMedium).Enter())
        {
            EditorGUI.StatChip(paper, $"{id}_st_meshes", $"{stats.MeshCount} {(stats.MeshCount == 1 ? "Mesh" : "Meshes")}", font);
            EditorGUI.StatChip(paper, $"{id}_st_mats", $"{stats.MaterialCount} {(stats.MaterialCount == 1 ? "Material" : "Materials")}", font);
            EditorGUI.StatChip(paper, $"{id}_st_subs", $"{stats.SubAssetCount} Sub-Assets", font);
            paper.Box($"{id}_st_pad").Height(1).IsNotInteractable();
        }
    }

    private static void DrawTabs(Paper paper, string id, ViewState view, AssetEntry entry)
    {
        OrigamiMetrics m = Origami.Current.Metrics;
        var keys = new List<string> { ModelTab };
        foreach ((EditorSlotAttribute _, ModelImportTab tab) in ExtensionTabs()) keys.Add(KeyOf(tab));
        keys.Add(MaterialsTab);

        int selected = Math.Max(0, keys.IndexOf(view.Tab));
        using (paper.Box($"{id}_tabsRow").Height(UnitValue.Auto)
            .Margin(m.PaddingLarge, m.PaddingLarge, 0, m.Spacing).Enter())
        {
            TabsBuilder tabs = Origami.Tabs(paper, $"{id}_tabs", selected, i => view.Tab = keys[i])
                .Underline()
                .Tab("Model");
            foreach ((EditorSlotAttribute attribute, ModelImportTab tab) in ExtensionTabs())
                tabs.Tab(attribute.Title, null, tab.Badge(entry));
            tabs.Tab("Materials").Show();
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
