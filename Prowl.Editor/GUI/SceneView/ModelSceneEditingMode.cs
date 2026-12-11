// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.Core;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Modeling;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.Rosetta;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>What the panels offer while a model is open in <see cref="ModelEditingMode"/>, and the menu items that open one.</summary>
internal sealed class ModelSceneEditingMode : SceneEditingMode
{
    public override bool IsActive => ModelEditingMode.IsEditing;

    // A model saves model objects and nothing else
    public override bool AllowsComponents => false;

    public override bool ShowsCursor => true;

    public override bool BuildCreateMenu(ContextBuilder builder)
    {
        ModelEditingMode.BuildCreateMenu(builder);
        return true;
    }

    public override bool CanOpen(Guid asset) => ModelEditingMode.IsModelAsset(asset);

    public override string OpenLabel => Loc.Get("model.open_model");

    public override void Open(Guid asset) => ModelEditingMode.Open(asset);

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
