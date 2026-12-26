// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Linq;

using Prowl.Editor.Core;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

namespace Prowl.Editor.GUI.SceneView.Editors;

/// <summary>
/// Outlines the selected terrain stamps on the ground, beside the usual transform gizmo. Paths are left to
/// <see cref="TerrainSplineSceneEditor"/>.
/// </summary>
[ComponentSceneTool(typeof(TerrainStampBase))]
public class TerrainStampSceneEditor : SceneTool
{
    /// <summary>The tool's name.</summary>
    public override string Name => "Terrain Stamp";

    /// <summary>The tool's icon.</summary>
    public override string Icon => EditorIcons.Stamp;

    /// <summary>Hides the move arrows where nothing selected would change by being moved: rules over a whole terrain, on objects of their own.</summary>
    public override bool SuppressTransformGizmo => Selection.GetSelected<GameObject>().All(go =>
        go.Children.Count == 0 && go.GetComponents<Component>().All(component => component is TerrainStampBase stamp && TerrainStampCommands.IsPlaceless(stamp)));

    /// <summary>Outlines every selected stamp.</summary>
    public override void OnSceneInput(SceneToolContext ctx)
    {
        TerrainStampPreview preview = ctx.State<TerrainStampPreview>();
        preview.Begin();
        foreach (GameObject go in ctx.SelectedObjects)
        {
            if (go.IsNotValid()) continue;
            TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
            foreach (TerrainStampBase stamp in go.GetComponents<TerrainStampBase>())
                if (stamp is not TerrainSplineStamp)
                    preview.Draw(ctx.Draw, terrain, stamp, TerrainStampCommands.IsPlaceless(stamp) ? null : stamp.Transform.Position);
        }
    }

    /// <summary>Labels the outlines.</summary>
    public override void OnDrawOverlay(SceneToolContext ctx, Quill.Canvas canvas) => ctx.State<TerrainStampPreview>().DrawLabels(ctx, canvas);

    /// <summary>The ground under every stamp of an object, paths included.</summary>
    public override AABB? BoundsOf(GameObject go)
    {
        TerrainComponent? terrain = TerrainStampCommands.FindTerrain(go);
        AABB? bounds = null;
        foreach (TerrainStampBase stamp in go.GetComponents<TerrainStampBase>())
            if (TerrainStampPreview.BoundsOf(terrain, stamp) is { } reach)
                bounds = bounds is { } held ? held.Encapsulating(reach) : reach;
        return bounds;
    }
}
