// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;

using Prowl.Echo;
using Prowl.Editor.Colliders;
using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Inspector;

/// <summary>The model inspector's Colliders tab: what to make for the model to collide with.</summary>
[EditorSlot(typeof(ModelAssetEditor), ModelAssetEditor.TabSlot, Order = 20, Title = "Colliders")]
internal sealed class ColliderImportTab : ModelImportTab
{
    /// <summary>How many colliders a model's objects have, kept for as long as they aren't imported again.</summary>
    private static readonly ConditionalWeakTable<EchoObject, StrongBox<int>> s_counts = [];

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

        if (mode is ColliderGeneration.Primitives or ColliderGeneration.ConvexHulls)
        {
            EditorGUI.Row(paper, $"{id}_colError", "Max Error (% of size)", () =>
                Origami.NumericField<float>(paper, $"{id}_colError_v", Float(colliders, ColliderImportSettings.MaxErrorPercentKey, defaults.MaxErrorPercent),
                    v => Set(ColliderImportSettings.MaxErrorPercentKey, new EchoObject(Math.Clamp(v, 0.1f, 100f)))).Min(0.1f).Max(100f).Show(),
                tooltip: "How far a collider may reach past its mesh into open space, up to 0.25 metres. Lower follows the mesh more "
                    + "closely with more colliders. Gaps up to about twice this wide can be filled in.");

            EditorGUI.Row(paper, $"{id}_colMax", "Max Per Mesh", () =>
                Origami.NumericField<int>(paper, $"{id}_colMax_v", Int(colliders, ColliderImportSettings.MaxCollidersKey, defaults.MaxColliders),
                    v => Set(ColliderImportSettings.MaxCollidersKey, new EchoObject(Math.Clamp(v, 1, 1024)))).Min(1).Max(1024).Show(),
                tooltip: "A mesh that needs more colliders than this gets a mesh collider of its exact triangles, and a warning in the console.");
        }

        PrefabAsset? asset = AssetDatabase.Get<PrefabAsset>(model.Entry.Guid);
        if (asset.IsNotValid() || asset.GameObjectData is not { } data) return;
        int count = s_counts.GetValue(data, d => new StrongBox<int>(CountColliders(d))).Value;
        EditorGUI.Note(paper, $"{id}_colNote", $"The last import made {count} {(count == 1 ? "collider" : "colliders")}. "
            + "Importing again after a change can replace them, along with any overrides on them.");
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
