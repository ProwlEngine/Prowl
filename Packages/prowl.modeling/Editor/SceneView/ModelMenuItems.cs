// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Modeling;
using Prowl.Editor.Prefabs;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>The menu items that make and edit models in <see cref="ModelEditingMode"/>.</summary>
internal static class ModelMenuItems
{
    [ContextMenuItems]
    private static void HierarchyItems(ContextBuilder builder, HierarchyMenuTarget target)
    {
        if (ModelEditingMode.IsEditing)
        {
            builder.Item(Loc.Get("model.join"), () => ModelEditingMode.Join(target.Selected, target.Clicked), enabled: target.Selected.Count > 1,
                icon: EditorIcons.ObjectGroup);
            builder.Item(Loc.Get("model.origin_to_geometry"), () => ModelEditingMode.OriginToGeometry(target.Selected), icon: EditorIcons.Crosshairs);
            builder.Item(Loc.Get("model.export"), ModelEditingMode.ExportGlb, icon: EditorIcons.FileExport);
        }

        if (!IsolatedWorld.IsOpen && ModelEditingMode.CanEditAsModel(target.Selected))
            builder.Item(Loc.Get("model.edit_as_model"), () => ModelEditingMode.EditAsModel(target.Selected, target.Clicked), icon: EditorIcons.Shapes);

        List<GameObject> roots = [.. target.Selected.Where(g => g.IsValid() && g.IsPrefabInstance)
            .Select(g => PrefabUtility.GetPrefabInstanceRoot(g) is { } root && root.IsValid() ? root : g).Distinct()];
        if (roots.Count == 1 && ModelEditingMode.IsModelAsset(roots[0].PrefabAssetId))
        {
            Guid asset = roots[0].PrefabAssetId;
            builder.Item(Loc.Get("model.open_model"), () => ModelEditingMode.Open(asset), icon: EditorIcons.PenToSquare);
        }
    }

    [ContextMenuItems]
    private static void SceneViewItems(ContextBuilder builder, SceneViewMenuTarget target)
    {
        if (!IsolatedWorld.IsOpen && ModelEditingMode.CanEditAsModel(target.Selected))
            builder.Item(Loc.Get("model.edit_as_model"), () => ModelEditingMode.EditAsModel(target.Selected, Selection.ActiveObject as GameObject),
                icon: EditorIcons.Shapes);
    }

    [ContextMenuItems]
    private static void ProjectItems(ContextBuilder builder, ProjectMenuTarget target)
    {
        if (ModelEditingMode.CanCreateModelFrom(target.Asset))
            builder.Item(Loc.Get("project.create_model_from"), () => ModelEditingMode.CreateModelFrom(target.Asset), icon: EditorIcons.Shapes);
    }

    [MenuItem("Assets/Create/Model", priority: 101, Icon = EditorIcons.Shapes, Separator = true)]
    private static void CreateModelItem() => CreateAssetTask.Begin(AssetCreateMenu.GetCurrentFolder(), "New Model", PMeshDocument.Extension, WriteModel);

    private static bool WriteModel(string path, string name)
    {
        var cube = new PMeshObject { Name = name, Mesh = Primitives.Make(PrimitiveKind.Cube) };
        System.IO.File.WriteAllBytes(path, new PMeshDocument { Objects = { cube } }.Write());
        return true;
    }
}
