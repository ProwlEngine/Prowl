// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor;

public static class NavigationCreators
{
    [MenuItem("GameObject/Navigation/NavMesh Surface", priority: 75, Icon = EditorIcons.Map)]
    static void CreateNavMeshSurface()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Surface", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshSurface>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Link", priority: 76, Icon = EditorIcons.Link)]
    static void CreateNavMeshLink()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Link", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshLink>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Modifier Volume", priority: 77, Icon = EditorIcons.Cube)]
    static void CreateNavMeshModifierVolume()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Modifier Volume", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshModifierVolume>();
    }

    [MenuItem("GameObject/Navigation/NavMesh Obstacle", priority: 78, Icon = EditorIcons.Ban)]
    static void CreateNavMeshObstacle()
    {
        GameObject go = HierarchyPanel.CreateGameObject("NavMesh Obstacle", MenuContext.ActiveGameObject);
        go.AddComponent<NavMeshObstacle>();
    }
}
