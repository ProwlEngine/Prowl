// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Navigation;

internal static class NavigationSceneMenu
{
    [ContextMenuItems]
    private static void AddItems(ContextBuilder b, SceneViewSettingsTarget _)
    {
        b.Header(Loc.Get("scene.navigation"));
        b.Toggle(Loc.Get("scene.navmesh_always_show"),
            () => NavigationPreferences.Change(n => n.AlwaysShow = !n.AlwaysShow),
            () => NavMeshDebugDisplay.AlwaysShow);
        b.Toggle(Loc.Get("scene.navmesh_show_detail"),
            () => NavigationPreferences.Change(n => n.ShowDetail = !n.ShowDetail),
            () => NavMeshDebugDisplay.ShowDetail);
        b.Toggle(Loc.Get("scene.navmesh_show_vertices"),
            () => NavigationPreferences.Change(n => n.ShowVertices = !n.ShowVertices),
            () => NavMeshDebugDisplay.ShowVertices);
    }
}
