// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

using Prowl.Editor.GUI;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.PaperUI.LayoutEngine;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// Per user package settings: which sources are set up, each with its own options and an on switch, and whether
/// packages restore when a project opens. A source that is not in the list is not offered and never contacted.
/// </summary>
[EditorPreferences("Packages", EditorIcons.Box, order: 30)]
public sealed class PackagePreferences : EditorPreferences
{
    /// <summary>The sources set up, in the order they are listed. Git, GitHub and NuGet to begin with.</summary>
    [HideInInspector]
    public List<PackageSourceSettings> Sources = [new GitSourceSettings(), new GitHubSourceSettings(), new NuGetSourceSettings()];

    [Tooltip("Automatic restores missing packages in the background when a project opens. Manual leaves them missing until you press Restore.")]
    public RestoreOnOpenMode RestoreOnOpen = RestoreOnOpenMode.Automatic;

    public override void Apply()
    {
        HashSet<string> enabled = PackageSources.Providers.Enabled;
        enabled.Clear();
        foreach (PackageSourceSettings settings in Sources)
        {
            PackageSources.SourceDescriptor? descriptor = DescriptorOf(settings);
            if (descriptor == null) continue;
            if (settings.Enabled) enabled.Add(descriptor.Scheme);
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

    private void Changed() => Preferences.Changed(Preferences.SectionOf(this));

    public override void OnGUI(Paper paper, float width)
    {
        var font = EditorTheme.DefaultFont!;
        for (int i = 0; i < Sources.Count; i++)
        {
            PackageSourceSettings settings = Sources[i];
            PackageSources.SourceDescriptor? descriptor = DescriptorOf(settings);
            string id = $"pref_pkg_src_{settings.GetType().Name}";
            string title = descriptor?.Name ?? settings.GetType().Name;

            bool expanded = GameObjectInspector.SectionHeader(paper, font, id, EditorIcons.Globe, title,
                settings.Enabled ? EditorTheme.Ink500 : EditorTheme.Ink300,
                trailing: () =>
                {
                    using (paper.Box($"{id}_en_wrap").Width(UnitValue.Auto).Height(UnitValue.Auto)
                        .Margin(0, 0, UnitValue.StretchOne, UnitValue.StretchOne).Enter())
                        Origami.Checkbox(paper, $"{id}_en", settings.Enabled, v => { settings.Enabled = v; Changed(); }).NoLabel().Show();
                });
            if (!expanded) continue;

            if (descriptor == null)
                EditorGUI.Note(paper, $"{id}_missing", Loc.Get("pref.packages_source_missing"));
            else if (PropertyGridUtils.GetSerializableFields(settings.GetType()).Any(f => f.Name != nameof(PackageSourceSettings.Enabled)))
                DrawOptions(paper, id, settings);
            else
                EditorGUI.Note(paper, $"{id}_none", Loc.Get("pref.packages_no_options"));
        }

        // Add and remove sit at the bottom, as the Add Component button does.
        List<PackageSources.SourceDescriptor> addable = [.. PackageSources.Descriptors.Where(d => Sources.All(s => s.GetType() != d.SettingsType))];
        using (paper.Row("pref_pkg_edit").Height(UnitValue.Auto).Padding(10, 10, 8, 8).Gap(8).Enter())
        {
            using (paper.Box("pref_pkg_add_w").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Enter())
            {
                DropdownBuilder<int> add = Origami.Dropdown(paper, "pref_pkg_add", -1, index =>
                {
                    Sources.Add((PackageSourceSettings)Activator.CreateInstance(addable[index].SettingsType)!);
                    Changed();
                }, [.. addable.Select(d => d.Name)]).Placeholder(Loc.Get("pref.packages_add_source"));
                if (addable.Count == 0) Origami.BeginReadOnly();
                try { add.Show(); }
                finally { if (addable.Count == 0) Origami.EndReadOnly(); }
            }

            using (paper.Box("pref_pkg_remove_w").Width(UnitValue.StretchOne).Height(UnitValue.Auto).Enter())
            {
                DropdownBuilder<int> remove = Origami.Dropdown(paper, "pref_pkg_remove", -1, index =>
                {
                    Sources.RemoveAt(index);
                    Changed();
                }, [.. Sources.Select(s => DescriptorOf(s)?.Name ?? s.GetType().Name)]).Placeholder(Loc.Get("pref.packages_remove_source"));
                if (Sources.Count == 0) Origami.BeginReadOnly();
                try { remove.Show(); }
                finally { if (Sources.Count == 0) Origami.EndReadOnly(); }
            }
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
