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
        public readonly List<Double3[]> MeshSizes = SizesIn(asset);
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
                + "more closely, but needs watertight meshes, imports slower and costs more in physics. Mesh uses the exact triangles, "
                + "which suits things that don't move. Skinned meshes and meshes with blend shapes get no colliders.");
        if (mode == ColliderGeneration.None) return;

        PrefabAsset? asset = AssetDatabase.Get<PrefabAsset>(model.Entry.Guid);
        Imported? imported = asset.IsValid() && asset.GameObjectData is { } data ? s_imported.GetValue(data, d => new Imported(asset, d)) : null;

        if (mode is ColliderGeneration.Primitives or ColliderGeneration.ConvexHulls)
        {
            float percent = Float(colliders, ColliderImportSettings.MaxErrorPercentKey, defaults.MaxErrorPercent);
            EditorGUI.Row(paper, $"{id}_colError", "Max Error (% of size)", () =>
                Origami.NumericField<float>(paper, $"{id}_colError_v", percent,
                    v => Set(ColliderImportSettings.MaxErrorPercentKey, new EchoObject(Math.Clamp(v, 0.1f, 100f)))).Min(0.1f).Max(100f).Show(),
                tooltip: "How far a collider may reach past its mesh into open space, within fixed limits. Lower follows the mesh "
                    + "more closely with more colliders. Gaps up to about twice this wide can be filled in.");
            if (imported != null && ErrorLimitNote(mode, percent, imported.MeshSizes) is { } limits) EditorGUI.Note(paper, $"{id}_colLimits", limits);

            EditorGUI.Row(paper, $"{id}_colMax", "Max Per Mesh", () =>
                Origami.NumericField<int>(paper, $"{id}_colMax_v", Int(colliders, ColliderImportSettings.MaxCollidersKey, defaults.MaxColliders),
                    v => Set(ColliderImportSettings.MaxCollidersKey, new EchoObject(Math.Clamp(v, 1, 1024)))).Min(1).Max(1024).Show(),
                tooltip: "A mesh that needs more colliders than this gets a mesh collider of its exact triangles, and a warning in the console.");
        }

        if (imported == null) return;
        int count = imported.Colliders;
        EditorGUI.Note(paper, $"{id}_colNote", $"The last import made {count} {(count == 1 ? "collider" : "colliders")}. "
            + "Importing again after a change can replace them, along with any overrides on them.");
    }

    private static List<Double3[]> SizesIn(PrefabAsset asset)
    {
        GameObject? instance = GameObject.InstantiateDetached(asset);
        if (instance.IsNotValid()) return [];
        try
        {
            return ColliderModelImport.MeshSizes(instance);
        }
        finally
        {
            instance.Dispose();
        }
    }

    /// <summary>Says how many meshes use a fixed limit instead of the percentage, or null when none do.</summary>
    internal static string? ErrorLimitNote(ColliderGeneration mode, float percent, List<Double3[]> meshSizes)
    {
        int Count(ErrorLimit limit) => meshSizes.Count(sizes => Array.Exists(sizes, size =>
        {
            // These get a mesh collider, whatever the error
            if (mode == ColliderGeneration.ConvexHulls && ColliderModelImport.IsTooLongForHulls(size)) return false;
            ColliderModelImport.ErrorFor(mode, percent, size, out ErrorLimit used);
            return used == limit;
        }));
        static string Meshes(int count) => count == 1 ? "1 mesh" : $"{count} meshes";

        int atMax = Count(ErrorLimit.Maximum), atMin = Count(ErrorLimit.Minimum);
        if (atMax == 0 && atMin == 0) return null;
        string max = string.Create(CultureInfo.InvariantCulture, $"{Meshes(atMax)} will use the {ColliderModelImport.MaxError}m fixed maximum error");
        string min = mode == ColliderGeneration.ConvexHulls
            ? string.Create(CultureInfo.InvariantCulture, $"{Meshes(atMin)} will use the fixed minimum error, which is {ColliderModelImport.MinError}m or {ColliderModelImport.MinHullError * 100}% of the longest side if that's larger")
            : string.Create(CultureInfo.InvariantCulture, $"{Meshes(atMin)} will use the {ColliderModelImport.MinError}m fixed minimum error");
        return $"Based on the last import, {(atMin == 0 ? max : atMax == 0 ? min : $"{max} and {min}")}.";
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
