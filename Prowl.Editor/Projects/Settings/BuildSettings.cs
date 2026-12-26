using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

using Prowl.Editor.Build;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Inspector;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor.Projects.Settings;

public enum BuildTarget { Windows, Linux, MacOS }
public enum BuildConfiguration { Debug, Release }
public enum AssetExportMode { AllAssets, DependenciesOnly }

public class SceneBuildEntry
{
    public string Path = "";
    public Guid SceneGuid;
    public bool Enabled = true;
}

/// <summary> Project settings for configuring builds, including scenes, build configuration, output directory, asset packaging, and platform profiles. </summary>
[ProjectSettings("Build", EditorIcons.Hammer, order: 50, exportToBuild: false)]
public sealed class BuildSettings : ProjectSettingsBase
{
    public const string DefaultOutputName = "$(ProductName)";

    private static readonly HashSet<char> s_invalidExecutableChars =
        [.. Path.GetInvalidFileNameChars(), '\\', '/', ':', '*', '?', '"', '<', '>', '|'];

    public override bool DrawInProjectSettingsPanel => false;

    public List<SceneBuildEntry> Scenes = [];

    /// <summary>Adds every listed scene with a file that is not in <paramref name="scenes"/> yet, in order. Returns how many.</summary>
    internal static int AddOpenScenes(List<SceneBuildEntry> scenes)
    {
        int added = 0;
        foreach (OpenScene open in EditorSceneManager.OpenScenes)
        {
            if (open.Scene.IsNotValid() || open.Path is not { } path || scenes.Any(s => s.SceneGuid == open.Scene.AssetID)) continue;
            scenes.Add(new SceneBuildEntry { Path = path, SceneGuid = open.Scene.AssetID });
            added++;
        }
        return added;
    }

    public BuildConfiguration Config = BuildConfiguration.Release;
    public string OutputDirectory = "Builds";
    /// <summary>
    /// Template for the built executable name (without extension). Supports case-insensitive
    /// <c>$(CompanyName)</c>, <c>$(ProductName)</c>, <c>$(Version)</c>, <c>$(ProjectName)</c>, and <c>$(Configuration)</c> hooks.
    /// </summary>
    public string OutputName = DefaultOutputName;
    public AssetPackagingMode PackagingMode = AssetPackagingMode.ProwlPak;
    public AssetExportMode AssetMode = AssetExportMode.DependenciesOnly;
    public int MaxPakSizeMB = 2048;

    /// <summary>Full name of the <see cref="BuildPipeline"/> to build with. Empty means desktop.</summary>
    public string SelectedPipeline = "";

    /// <summary>
    /// Per-platform profiles.  Missing entries will be created with
    /// defaults on first access.
    /// </summary>
    public List<PlatformBuildProfile> PlatformProfiles = [];

    public T GetOrCreateProfile<T>() where T : PlatformBuildProfile, new()
    {
        T? profile = PlatformProfiles.OfType<T>().FirstOrDefault();
        return profile ?? AddProfile(new T());
    }

    public PlatformBuildProfile? GetOrCreateProfile(Type pipelineType)
    {
        PlatformBuildProfile? profile = PlatformProfiles.FirstOrDefault(p => p.GetPipelineType() == pipelineType);
        if (profile != null) return profile;

        foreach (Type type in EditorUtils.GetEngineTypes())
        {
            if (type.IsAbstract || !type.IsSubclassOf(typeof(PlatformBuildProfile))) continue;
            PlatformBuildProfile candidate = (PlatformBuildProfile)Activator.CreateInstance(type)!;
            if (candidate.GetPipelineType() == pipelineType)
                return AddProfile(candidate);
        }
        return null;
    }

    T AddProfile<T>(T profile) where T : PlatformBuildProfile
    {
        PlatformProfiles.Add(profile);
        EditorRegistries.SaveSettings();
        return profile;
    }

    /// <summary>
    /// Resolves <see cref="OutputName"/> by substituting case-insensitive <c>$(CompanyName)</c>,
    /// <c>$(ProductName)</c>, <c>$(Version)</c>, <c>$(ProjectName)</c>, and <c>$(Configuration)</c> hooks from
    /// <paramref name="general"/>, <paramref name="projectName"/>, and <see cref="Config"/>, returning a sanitized file name without extension.
    /// </summary>
    public string ResolveOutputName(string projectName, GeneralSettings? general)
        => ResolveOutputName(OutputName, projectName, Config, general);

    /// <summary>
    /// Resolves an output name template by substituting case-insensitive <c>$(CompanyName)</c>,
    /// <c>$(ProductName)</c>, <c>$(Version)</c>, <c>$(ProjectName)</c>, and <c>$(Configuration)</c> hooks from
    /// <paramref name="general"/>, <paramref name="projectName"/>, and <paramref name="configuration"/>, returning a sanitized file name without extension.
    /// </summary>
    public static string ResolveOutputName(string? outputNameTemplate, string projectName, BuildConfiguration configuration, GeneralSettings? general)
    {
        string template = string.IsNullOrWhiteSpace(outputNameTemplate) ? DefaultOutputName : outputNameTemplate;
        string fallbackProject = SanitizeExecutableName(projectName, "Game");

        string resolved = template
            .Replace("$(CompanyName)", general?.CompanyName ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(ProductName)", general?.ProductName ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(Version)", general?.Version ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(ProjectName)", projectName ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("$(Configuration)", configuration.ToString(), StringComparison.OrdinalIgnoreCase)
            .Trim();

        if (resolved.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            resolved = resolved[..^4].TrimEnd();

        return SanitizeExecutableName(resolved, fallbackProject);
    }

    private static string SanitizeExecutableName(string? raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
            sb.Append(char.IsControl(c) || s_invalidExecutableChars.Contains(c) ? '_' : c);

        string safe = sb.ToString().Trim().TrimEnd('.');
        return safe.TrimStart('.').Length == 0 ? fallback : safe;
    }

    /// <summary> Draws the build settings UI in the project settings panel. </summary>
    public override void OnGUI(Paper paper, float width)
    {
        Scribe.FontFile? font = EditorTheme.DefaultFont;
        if (font == null) return;

        // Scene List
        Origami.Header(paper, "bld_scenes_h", $"{EditorIcons.Shapes}  Scenes").Underline().Show();

        for (int i = 0; i < Scenes.Count; i++)
        {
            int idx = i;
            SceneBuildEntry scene = Scenes[i];

            using (paper.Row($"bld_scene_{i}").Height(EditorTheme.RowHeight).Gap(4).PaddingLeft(4).Enter())
            {
                // Index
                paper.Box($"bld_si_{i}")
                    .Width(20).Height(EditorTheme.RowHeight)
                    .Text(i.ToString(CultureInfo.CurrentCulture), font).TextColor(EditorTheme.Ink400)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleCenter);

                // Enable toggle
                Origami.Checkbox(paper, $"bld_se_{i}", scene.Enabled,
                        v => { scene.Enabled = v; EditorRegistries.SaveSettings(); })
                    .NoLabel().Show();

                // Scene name
                string displayName = !string.IsNullOrEmpty(scene.Path)
                    ? System.IO.Path.GetFileNameWithoutExtension(scene.Path)
                    : scene.SceneGuid.ToString()[..8];

                paper.Box($"bld_sn_{i}")
                    .Height(EditorTheme.RowHeight).PaddingLeft(4)
                    .Text(displayName, font).TextColor(EditorTheme.Ink500)
                    .FontSize(EditorTheme.FontSizeSmall).Alignment(TextAlignment.MiddleLeft);

                // Move up/down
                if (i > 0)
                {
                    Origami.IconButton(paper, $"bld_su_{i}", EditorIcons.ArrowUp_I, () =>
                        {
                            (Scenes[idx - 1], Scenes[idx]) = (Scenes[idx], Scenes[idx - 1]);
                            EditorRegistries.SaveSettings();
                        })
                        .Small().Width(EditorTheme.RowHeight).Height(EditorTheme.RowHeight).Ghost().Show();
                }

                // Remove
                Origami.IconButton(paper, $"bld_sr_{i}", EditorIcons.Xmark_I, () =>
                    {
                        Scenes.RemoveAt(idx);
                        EditorRegistries.SaveSettings();
                    })
                    .Small().Width(EditorTheme.RowHeight).Height(EditorTheme.RowHeight).Ghost().Show();
            }
        }

        // Add scene buttons
        using (paper.Row("bld_add_row").Height(EditorTheme.RowHeight).Gap(6).PaddingLeft(4).Enter())
        {
            Origami.Button(paper, "bld_add_open", $"{EditorIcons.Plus} Add Open Scenes", () =>
                {
                    if (AddOpenScenes(Scenes) > 0) EditorRegistries.SaveSettings();
                }).Width(140).Show();
        }

        paper.Box("bld_sp1").Height(12);

        // Build Configuration
        Origami.Header(paper, "bld_config_h", $"{EditorIcons.Gear}  Configuration").Underline().Show();

        EditorGUI.SettingsEnumDropdown(paper, "bld_config", "Configuration", Config, v => Config = v);
        EditorGUI.SettingsTextField(paper, "bld_output", "Output Directory", OutputDirectory, v => OutputDirectory = v);
        EditorGUI.SettingsTextField(paper, "bld_outputname", "Output Name", OutputName, v => OutputName = v);
        EditorGUI.SettingsEnumDropdown(paper, "bld_packaging", "Asset Packaging", PackagingMode, v => PackagingMode = v);
        EditorGUI.SettingsEnumDropdown(paper, "bld_assetmode", "Asset Export", AssetMode, v => AssetMode = v);

        if (PackagingMode == AssetPackagingMode.ProwlPak)
            EditorGUI.SettingsIntSlider(paper, "bld_maxpak", "Max Pak Size (MB)", MaxPakSizeMB, 256, 4096, v => MaxPakSizeMB = v);

        paper.Box("bld_sp3").Height(12);

    }

    public override void ResetToDefaults()
    {
        Scenes.Clear();
        OutputName = DefaultOutputName;
        PlatformProfiles.ForEach(p => p.ToDefault());
    }
}
