// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor.Navigation;

/// <summary>The navmesh overlays the Scene view draws.</summary>
[EditorPreferences("Navigation", EditorIcons.Compass, order: 23)]
public sealed class NavigationPreferences : EditorPreferences
{
    public bool AlwaysShow;
    public bool ShowDetail;
    public bool ShowVertices;

    public override void Apply()
    {
        NavMeshDebugDisplay.AlwaysShow = AlwaysShow;
        NavMeshDebugDisplay.ShowDetail = ShowDetail;
        NavMeshDebugDisplay.ShowVertices = ShowVertices;
    }

    internal static void Change(Action<NavigationPreferences> change)
    {
        NavigationPreferences prefs = Preferences.Get<NavigationPreferences>();
        change(prefs);
        Preferences.Changed(Preferences.SectionOf(prefs));
    }
}
