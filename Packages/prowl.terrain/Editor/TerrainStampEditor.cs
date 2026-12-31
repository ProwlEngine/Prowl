// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.PaperUI;
using Prowl.Runtime.Terrain;

namespace Prowl.Editor.Inspector;

/// <summary>Inspector of every kind of <see cref="TerrainStampBase"/>.</summary>
[CustomEditor(typeof(TerrainStampBase))]
public class TerrainStampEditor : CustomEditor
{
    /// <summary>Draws the stamp's inspector.</summary>
    public override void OnGUI(Paper paper, string id, object target) => TerrainStampGUI.DrawInspector(paper, id, (TerrainStampBase)target);
}
