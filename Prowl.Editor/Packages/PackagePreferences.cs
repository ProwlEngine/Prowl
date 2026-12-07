// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.Theming;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// Per user package settings: whether packages restore when a project opens, and which sources are set up, each with
/// its own options. A source that is in the list is on; one that is not is never contacted.
/// </summary>
[EditorPreferences("Packages", EditorIcons.Box, order: 30)]
public sealed class PackagePreferences : EditorPreferences
{
    [Tooltip("Automatic restores missing packages in the background when a project opens. Manual leaves them missing until you press Restore.")]
    public RestoreOnOpenMode RestoreOnOpen = RestoreOnOpenMode.Automatic;

    /// <summary>The sources set up, in the order they are listed. Git, GitHub and NuGet to begin with.</summary>
    [Header("Sources")]
    [Tooltip("The sources packages can come from. One that is in the list is on; one that is not is never contacted. Editor scripts can provide more with [PackageSource].")]
    public List<PackageSourceSettings> Sources = [new GitSourceSettings(), new GitHubSourceSettings(), new NuGetSourceSettings()];

    public override void Apply()
    {
        HashSet<string> enabled = PackageSources.Providers.Enabled;
        enabled.Clear();
        foreach (PackageSourceSettings? settings in Sources)
        {
            if (settings == null || DescriptorOf(settings) is not { } descriptor) continue;
            // A kind listed twice is set up by the first.
            if (!enabled.Add(descriptor.Scheme)) continue;
            if (PackageSources.Find(descriptor.Scheme) is { } source) settings.Apply(source);
        }
        PackageManager.RestoreMode = RestoreOnOpen;
        PackageManager.Instance?.Reload();
    }

    private static PackageSources.SourceDescriptor? DescriptorOf(PackageSourceSettings settings)
        => PackageSources.Descriptors.FirstOrDefault(d => d.SettingsType == settings.GetType());

    /// <summary>Applies the saved settings again, once every source the scan found is registered.</summary>
    public static void ApplyCurrent()
    {
        try { Preferences.Get<PackagePreferences>().Apply(); }
        catch (InvalidOperationException) { }
    }
}
