// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;

namespace Prowl.Editor;

public static class OceanCreator
{
    [MenuItem("GameObject/3D Object/Ocean", priority: 26, Icon = EditorIcons.Water)]
    static void CreateOcean()
    {
        GameObject go = HierarchyPanel.CreateGameObject("Ocean", MenuContext.ActiveGameObject);
        go.AddComponent<Ocean>();
    }
}
