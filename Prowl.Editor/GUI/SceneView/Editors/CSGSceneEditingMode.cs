// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.CSG;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>Active while <see cref="CSGEditMode"/> has a model to work on. Its scene tools do the rest, so it changes nothing in the panels.</summary>
internal sealed class CSGSceneEditingMode : SceneEditingMode
{
    public override bool IsActive => CSGSelection.ActiveModel().IsValid();
}

/// <summary>A CSG model regenerates its renderer, so a material goes on the surface under the cursor.</summary>
[SceneDropHandler(typeof(Material), Order = 5)]
internal sealed class CSGMaterialDropHandler : ISceneDropHandler
{
    public string DropHint => $"{EditorIcons.ArrowDown}  Drop on object to assign material";

    public bool CanHandle(AssetDragPayload payload, SceneDropContext context) => ModelUnder(context).IsValid();

    public void Handle(AssetDragPayload payload, SceneDropContext context)
    {
        if (AssetDatabase.Get(payload.AssetGuid) is Material material && material.IsValid())
            CSGSurfaceSelection.AssignMaterial(ModelUnder(context)!, context.Camera.ScreenPointToRay(context.MouseLocal, context.PanelSize), material);
    }

    private static CSGModel? ModelUnder(SceneDropContext context)
    {
        GameObject? hit = context.PickTarget();
        return hit.IsValid() ? hit!.GetComponent<CSGModel>() : null;
    }
}
