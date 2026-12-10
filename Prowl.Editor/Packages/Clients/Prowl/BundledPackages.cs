// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Prowl.Editor.Projects;
using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>The default packages carried beside the editor.</summary>
public sealed class BundledPackages
{
    public const string EnvironmentVariable = "PROWL_PACKAGE_BUNDLE";

    public string Root { get; }
    public BundleIndex Index { get; }

    private BundledPackages(string root, BundleIndex index)
    {
        Root = root;
        Index = index;
    }

    public static string EngineVersion { get; } = typeof(Component).Assembly.GetName().Version!.ToString(3);

    public static bool SupportsEngine(string? range) => range == null || SemRange.Allows(range, EngineVersion);

    private static BundledPackages? s_current;
    private static bool s_read;

    /// <summary>Null when this editor carries none.</summary>
    public static BundledPackages? Current
    {
        get
        {
            if (!s_read)
            {
                string? overridden = Environment.GetEnvironmentVariable(EnvironmentVariable);
                s_current = Load(string.IsNullOrWhiteSpace(overridden) ? Path.Combine(AppContext.BaseDirectory, "Packages") : overridden);
                s_read = true;
            }
            return s_current;
        }
    }

    internal static void Use(BundledPackages? bundle) => (s_current, s_read) = (bundle, true);

    public static BundledPackages? Load(string root)
    {
        string path = Path.Combine(root, BundleIndex.FileName);
        if (!File.Exists(path)) return null;
        try { return new BundledPackages(root, IndexJson.Read<BundleIndex>(File.ReadAllText(path))); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"[Packages] The bundled packages in {root} can't be read: {ex.Message}");
            return null;
        }
    }

    public BundleEntry? Find(string name) => Index.Find(name);

    /// <summary>The manifest entries of a project that takes every default.</summary>
    public (string Name, PackageDependency Dependency)[] NewProjectDependencies()
        => [.. Index.Packages.Where(p => p.NewProjects && SupportsEngine(p.Engine))
            .Select(p => (p.Name, new PackageDependency("prowl:" + p.Name, null, "^" + p.Version)))];

    /// <summary>
    /// Adds the defaults this project has not been offered yet, such as a feature that has since moved out of the engine.
    /// Those that new projects don't get are added too, as an existing project had them built in.
    /// </summary>
    public void OfferDefaults(Project project)
    {
        string path = Path.Combine(project.PackagesPath, "manifest.json");
        try
        {
            ProjectManifest manifest = ProjectManifest.Load(path);
            bool changed = false;
            var added = new List<string>();
            foreach (BundleEntry entry in Index.Packages)
            {
                if (!SupportsEngine(entry.Engine) || !manifest.OfferedDefaults.Add(entry.Name)) continue;
                changed = true;
                // A folder of that name is the project's own package, which stays.
                if (manifest.RemovedDefaults.Contains(entry.Name) || manifest.Dependencies.ContainsKey(entry.Name)
                    || Directory.Exists(Path.Combine(project.PackagesPath, entry.Name))) continue;
                manifest.Dependencies[entry.Name] = new PackageDependency(ProwlSource.Prefix + entry.Name, null, "^" + entry.Version);
                added.Add(entry.Name);
            }

            if (!changed) return;
            manifest.Save(path);
            if (added.Count > 0) Debug.Log($"[Packages] Added default packages to the project: {string.Join(", ", added)}");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // The package manager reports a manifest it can't read.
            Debug.LogWarning($"[Packages] Could not add the default packages: {ex.Message}");
        }
    }
}
