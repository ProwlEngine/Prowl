// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;

using Prowl.Echo;
using Prowl.Editor.Colliders;
using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Editor.Inspector;

/// <summary>The model inspector's Colliders tab: what to make for the model to collide with.</summary>
[EditorSlot(typeof(ModelAssetEditor), ModelAssetEditor.TabSlot, Order = 20, Title = "Colliders")]
internal sealed class ColliderImportTab : ModelImportTab
{
    /// <summary>What a model's last import made.</summary>
    private sealed class Imported(PrefabAsset asset, EchoObject data)
    {
        public readonly int Colliders = CountColliders(data);
        public readonly List<ImportedMesh> Meshes = MeshesIn(asset);
    }

    /// <summary>Kept for as long as the models aren't imported again.</summary>
    private static readonly ConditionalWeakTable<EchoObject, Imported> s_imported = [];

    private static int Int(EchoObject? s, string key, int fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.IntValue : fallback;

    private static float Float(EchoObject? s, string key, float fallback)
        => s != null && s.TryGet(key, out EchoObject t) ? t.FloatValue : fallback;

    public override void Draw(Paper paper, string id, object? context)
    {
        if (context is not ModelSlotContext model) return;
        EchoObject settings = model.Settings;
        settings.TryGet(ColliderModelImport.SettingsKey, out EchoObject? colliders);
        var defaults = new ColliderImportSettings();

        // Most models have no collider block, so it is added on the first change
        void Set(string key, EchoObject value)
        {
            if (!settings.TryGet(ColliderModelImport.SettingsKey, out EchoObject? block))
                settings[ColliderModelImport.SettingsKey] = block = EchoObject.NewCompound();
            block[key] = value;
        }

        var mode = (ColliderGeneration)Int(colliders, ColliderImportSettings.ModeKey, (int)defaults.Mode);
        EditorGUI.EnumRow(paper, $"{id}_colMode", "Generate Colliders", mode,
            v => Set(ColliderImportSettings.ModeKey, new EchoObject((int)v)),
            tooltip: "Primitives puts a few boxes, spheres, capsules and cylinders around each mesh. Convex Hulls fits uneven shapes "
                + "more closely, but needs watertight meshes, imports slower and costs more in physics. Mesh uses the triangles of the "
                + "mesh itself, which suits things that don't move. Skinned meshes and meshes with blend shapes get no colliders.");
        if (mode == ColliderGeneration.None) return;

        float percent = Float(colliders, ColliderImportSettings.MaxErrorPercentKey, defaults.MaxErrorPercent);
        if (mode is ColliderGeneration.Primitives or ColliderGeneration.ConvexHulls)
        {
            EditorGUI.Row(paper, $"{id}_colError", "Max Error (% of size)", () =>
                Origami.NumericField<float>(paper, $"{id}_colError_v", percent,
                    v => Set(ColliderImportSettings.MaxErrorPercentKey, new EchoObject(Math.Clamp(v, 0.1f, 100f)))).Min(0.1f).Max(100f).Show(),
                tooltip: "How far a collider may reach past its mesh into open space, within fixed limits. Lower follows the mesh "
                    + "more closely with more colliders. Gaps up to about twice this wide can be filled in.");
            EditorGUI.Row(paper, $"{id}_colMax", "Max Per Mesh", () =>
                Origami.NumericField<int>(paper, $"{id}_colMax_v", Int(colliders, ColliderImportSettings.MaxCollidersKey, defaults.MaxColliders),
                    v => Set(ColliderImportSettings.MaxCollidersKey, new EchoObject(Math.Clamp(v, 1, 1024)))).Min(1).Max(1024).Show(),
                tooltip: "A mesh that needs more colliders than this gets a mesh collider instead, and a warning in the console.");
        }

        int maxTriangles = Int(colliders, ColliderImportSettings.MaxTrianglesKey, defaults.MaxTriangles);
        if (mode == ColliderGeneration.Mesh)
        {
            EditorGUI.Row(paper, $"{id}_colTris", "Max Triangles", () =>
                Origami.NumericField<int>(paper, $"{id}_colTris_v", maxTriangles,
                    v => Set(ColliderImportSettings.MaxTrianglesKey, new EchoObject(Math.Max(v, 0)))).Min(0).Show(),
                tooltip: "Meshes with more triangles than this are simplified for their collider, which makes it faster but less exact. "
                    + "What is drawn stays the same. 0 always uses the exact triangles.");
        }

        PrefabAsset? asset = AssetDatabase.Get<PrefabAsset>(model.Entry.Guid);
        if (asset.IsNotValid() || asset.GameObjectData is not { } data) return;
        Imported imported = s_imported.GetValue(data, d => new Imported(asset, d));
        EditorGUI.Note(paper, $"{id}_colNote", ImportNote(mode, percent, maxTriangles, imported.Colliders, imported.Meshes));
    }

    private static List<ImportedMesh> MeshesIn(PrefabAsset asset)
    {
        GameObject? instance = GameObject.InstantiateDetached(asset);
        if (instance.IsNotValid()) return [];
        try
        {
            return ColliderModelImport.MeshesIn(instance);
        }
        finally
        {
            instance.Dispose();
        }
    }

    /// <summary>Says what the last import made, and how many of its meshes the settings' limits apply to.</summary>
    internal static string ImportNote(ColliderGeneration mode, float percent, int maxTriangles, int colliders, List<ImportedMesh> meshes)
    {
        string limits = mode == ColliderGeneration.Mesh ? TriangleLimit(maxTriangles, meshes) : ErrorLimits(mode, percent, meshes);
        return $"The last import made {colliders} {(colliders == 1 ? "collider" : "colliders")}. {limits}"
            + "Importing again can replace the colliders, along with any overrides on them.";
    }

    private static string TriangleLimit(int maxTriangles, List<ImportedMesh> meshes)
    {
        int count = maxTriangles > 0 ? meshes.Count(mesh => mesh.Triangles > maxTriangles) : 0;
        return count == 0 ? "" : $"{count} of its meshes {(count == 1 ? "has" : "have")} more triangles than the limit above and will be simplified. ";
    }

    private static string ErrorLimits(ColliderGeneration mode, float percent, List<ImportedMesh> meshes)
    {
        int Count(ErrorLimit limit) => meshes.Count(mesh => Array.Exists(mesh.Sizes, size =>
        {
            // These get a mesh collider, whatever the error
            if (mode == ColliderGeneration.ConvexHulls && ColliderModelImport.IsTooLongForHulls(size)) return false;
            ColliderModelImport.ErrorFor(mode, percent, size, out ErrorLimit used);
            return used == limit;
        }));
        static string Are(int count) => count == 1 ? "1 is" : $"{count} are";

        int tooLarge = Count(ErrorLimit.Maximum), tooSmall = Count(ErrorLimit.Minimum);
        if (tooLarge == 0 && tooSmall == 0) return "";

        string max = string.Create(CultureInfo.InvariantCulture, $"the {ColliderModelImport.MaxError}m maximum");
        // The minimum for hulls is higher for long meshes
        string min = mode == ColliderGeneration.ConvexHulls
            ? string.Create(CultureInfo.InvariantCulture, $"the minimum of {ColliderModelImport.MinError}m or more")
            : string.Create(CultureInfo.InvariantCulture, $"the {ColliderModelImport.MinError}m minimum");
        string what = tooSmall == 0 ? $"{Are(tooLarge)} too large for the max error above and will use {max} instead"
            : tooLarge == 0 ? $"{Are(tooSmall)} too small for the max error above and will use {min} instead"
            : $"{Are(tooLarge)} too large for the max error above and will use {max}, and {Are(tooSmall)} too small and will use {min}";
        return $"Based on the sizes of its meshes, {what}. ";
    }

    /// <summary>Counts the colliders on a serialized object and everything under it.</summary>
    internal static int CountColliders(EchoObject? gameObject)
    {
        if (gameObject is not { TagType: EchoType.Compound }) return 0;
        int count = 0;
        if (gameObject.TryGet("Components", out EchoObject? components) && components.TagType == EchoType.List)
            foreach (EchoObject component in components.List)
                if (component.TagType == EchoType.Compound && typeof(Collider).IsAssignableFrom(component.GetStoredType())) count++;
        if (gameObject.TryGet("Children", out EchoObject? children) && children.TagType == EchoType.List)
            foreach (EchoObject child in children.List) count += CountColliders(child);
        return count;
    }
}
