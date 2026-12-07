// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.GUI;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// Per user package settings: whether packages restore when a project opens, and which sources are set up, each with
/// its own options. A source that is in the list is on; one that is not is never contacted.
/// </summary>
[EditorPreferences("Packages", EditorIcons.Box, order: 30)]
public sealed class PackagePreferences : EditorPreferences
{
    [HideInInspector]
    public RestoreOnOpenMode RestoreOnOpen = RestoreOnOpenMode.Automatic;

    /// <summary>The sources set up, in the order they are listed. Git, GitHub and NuGet to begin with.</summary>
    [HideInInspector]
    public List<PackageSourceSettings> Sources = [new GitSourceSettings(), new GitHubSourceSettings(), new NuGetSourceSettings()];

    public override void Apply()
    {
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PackageSourceSettings? settings in Sources)
        {
            if (settings == null || DescriptorOf(settings) is not { } descriptor) continue;
            // A kind listed twice is set up by the first.
            if (!enabled.Add(descriptor.Scheme)) continue;
            if (PackageSources.Find(descriptor.Scheme) is { } source) settings.Apply(source);
        }
        PackageSources.Providers.Set(enabled);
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

    private void Changed() => Preferences.Changed(Preferences.SectionOf(this));

    public override void OnGUI(Paper paper, float width)
    {
        EditorGUI.Row(paper, "pref_pkg_restore", Loc.Get("pref.packages_restore_on_open"), () =>
            Origami.Dropdown(paper, "pref_pkg_restore_dd", (int)RestoreOnOpen, index =>
            {
                RestoreOnOpen = (RestoreOnOpenMode)index;
                Changed();
            }, [Loc.Get("pref.packages_restore_automatic"), Loc.Get("pref.packages_restore_manual")]).Show());
        EditorGUI.Note(paper, "pref_pkg_restore_note", Loc.Get("pref.packages_restore_tooltip"));

        Origami.Header(paper, "pref_pkg_sources_hdr", Loc.Get("pref.packages_sources")).Show();
        if (Sources.Count == 0)
            EditorGUI.Note(paper, "pref_pkg_empty", Loc.Get("pref.packages_no_sources_set"));

        // A saved source whose type no longer loads comes back as null and has nothing to show.
        if (Sources.RemoveAll(s => s == null) > 0) Changed();

        // One card per source, as the volume profile shows its overrides: its options inside, a remove button in the header.
        for (int i = 0; i < Sources.Count; i++)
        {
            PackageSourceSettings settings = Sources[i];
            PackageSources.SourceDescriptor? descriptor = DescriptorOf(settings);
            string id = $"pref_pkg_src_{i}_{settings.GetType().Name}";
            int index = i;

            EditorCard.Draw(paper, id, descriptor?.Name ?? settings.GetType().Name, () =>
            {
                if (descriptor == null) EditorGUI.Note(paper, $"{id}_missing", Loc.Get("pref.packages_source_missing"));
                else if (PropertyGridUtils.GetSerializableFields(settings.GetType()).Any()) DrawOptions(paper, id, settings);
                else EditorGUI.Note(paper, $"{id}_none", Loc.Get("pref.packages_no_options"));
            }, onRemove: () =>
            {
                Sources.RemoveAt(index);
                Changed();
            });
        }

        // A source can be added once; the ones already there are greyed out, as the volume profile does for its overrides.
        using (paper.Row("pref_pkg_add_row").Height(28).Padding(Origami.Current.Metrics.PaddingLarge, Origami.Current.Metrics.PaddingLarge, 0, 0)
            .Margin(0, 0, Origami.Current.Metrics.Spacing, Origami.Current.Metrics.SpacingLarge).Enter())
        {
            Origami.Button(paper, "pref_pkg_add", $"{EditorIcons.Plus}  {Loc.Get("pref.packages_add_source")}", () =>
                Origami.ContextMenu((float)paper.PointerPos.X, (float)paper.PointerPos.Y, menu =>
                {
                    foreach (PackageSources.SourceDescriptor d in PackageSources.Descriptors)
                    {
                        bool added = Sources.Any(s => s != null && s.GetType() == d.SettingsType);
                        menu.Item(d.Name, () =>
                        {
                            Sources.Add((PackageSourceSettings)Activator.CreateInstance(d.SettingsType)!);
                            Changed();
                        }, enabled: !added, tooltip: added ? Loc.Get("pref.packages_already_added") : "");
                    }
                })).FullWidth().Show();
        }
    }

    // Preferences are not scene data, so the grid runs without the inspector's undo snapshot.
    private void DrawOptions(Paper paper, string id, PackageSourceSettings settings)
    {
        PropertyGridConfig config = Core.EditorApplication.PropertyGridConfig;
        Action<object>? snapshot = config.OnBeginRoot;
        config.OnBeginRoot = null;
        try { Origami.PropertyGrid(paper, $"{id}_grid", settings, config).OnChanged(_ => Changed()).Show(); }
        finally { config.OnBeginRoot = snapshot; }
    }
}
