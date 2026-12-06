// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>Per user package settings: which sources may be contacted, and whether packages restore when a project opens.</summary>
[EditorPreferences("Packages", EditorIcons.Box, order: 30)]
public sealed class PackagePreferences : EditorPreferences
{
    /// <summary>Names of the sources that are switched on.</summary>
    [HideInInspector]
    public List<string> EnabledSources = ["git", "github", "nuget"];

    [Tooltip("Automatic restores missing packages in the background when a project opens. Manual leaves them missing until you press Restore.")]
    public RestoreOnOpenMode RestoreOnOpen = RestoreOnOpenMode.Automatic;

    public override void Apply()
    {
        HashSet<string> enabled = PackageSources.Providers.Enabled;
        enabled.Clear();
        foreach (string name in EnabledSources) enabled.Add(name);
        PackageManager.RestoreMode = RestoreOnOpen;
        PackageManager.Instance?.Reload();
    }

    /// <summary>Switches a source on or off and saves the choice.</summary>
    public static void SetSourceEnabled(string scheme, bool enabled)
    {
        PackagePreferences prefs;
        try { prefs = Preferences.Get<PackagePreferences>(); }
        catch (System.InvalidOperationException) { return; }

        bool changed = enabled ? !prefs.EnabledSources.Contains(scheme) && AddScheme(prefs, scheme) : prefs.EnabledSources.RemoveAll(s => s.Equals(scheme, System.StringComparison.OrdinalIgnoreCase)) > 0;
        if (changed) Preferences.Changed(Preferences.SectionOf(prefs));

        static bool AddScheme(PackagePreferences p, string s)
        {
            p.EnabledSources.Add(s);
            return true;
        }
    }
}
