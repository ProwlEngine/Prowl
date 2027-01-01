// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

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
        _catalog = new Lazy<IReadOnlyList<CatalogEntry>>(ReadCatalog);
    }

    public static string EngineVersion { get; } = typeof(Component).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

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

    private readonly Lazy<IReadOnlyList<CatalogEntry>> _catalog;

    /// <summary>Every default package this engine supports, by title. The first call reads the archives.</summary>
    public IReadOnlyList<CatalogEntry> Catalog => _catalog.Value;

    private IReadOnlyList<CatalogEntry> ReadCatalog()
        => [.. Index.Packages.Where(p => SupportsEngine(p.Engine)).Select(Describe).OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)];

    private CatalogEntry Describe(BundleEntry entry)
    {
        PackageDescriptor described = new() { Name = entry.Name };
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(Path.Combine(Root, entry.Archive));
            if (archive.GetEntry(PackageDescriptor.FileName) is { } file)
            {
                using var reader = new StreamReader(file.Open());
                described = PackageDescriptor.Parse(reader.ReadToEnd());
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"[Packages] The description of {entry.Name} can't be read: {ex.Message}");
        }
        return new CatalogEntry(ProwlSource.Prefix + entry.Name, described.Title, described.Description, entry.Version, described.Author, null, null);
    }

    /// <summary>The NuGet packages carried for the default packages, by version.</summary>
    public IEnumerable<(PackageVersion Version, string File)> NuGet(string id)
    {
        string folder = Path.Combine(Root, BundleIndex.NuGetFolder);
        if (!Directory.Exists(folder)) yield break;
        string prefix = id.ToLowerInvariant() + ".";
        foreach (string file in Directory.EnumerateFiles(folder, prefix + "*.nupkg"))
            // "a.b.1.0" is also a match for "a", whose version it isn't.
            if (PackageVersion.TryParse(Path.GetFileNameWithoutExtension(file)[prefix.Length..], out PackageVersion version))
                yield return (version, file);
    }

    /// <summary>The range a package that follows updates is given.</summary>
    public static string RangeFrom(string version) => "^" + version.Split('+')[0];

    public static bool IsSourceBuild(string version) => version.Contains("+dev.", StringComparison.Ordinal);

    /// <summary>The repository's own package, which an editor built from source uses over the locked one unless that is newer or pinned.</summary>
    public static BundleEntry? StandInFor(string name, PackageLockEntry entry)
        => Current is { Index.FromSource: true } bundle && entry is { Pin: null } && entry.Spec == ProwlSource.Prefix + name.ToLowerInvariant()
            && bundle.Find(name) is { } own && SupportsEngine(own.Engine)
            && (PackageVersion.ParseOrNull(entry.Resolved) is not { } locked || PackageVersion.ParseOrNull(own.Version) is { } version && version.CompareTo(locked) >= 0)
            ? own : null;

    /// <summary>The hash of the compiled dlls this editor's own build carries for that version, which a package installed from it is marked with.</summary>
    internal static string? BuildOf(string name, ResolvedPackage resolved)
        => resolved.Scheme == "prowl" && Current is { Index.FromSource: true } bundle && bundle.Find(name) is { } own && own.Version == resolved.Resolved ? own.BuildHash : null;

    /// <summary>This editor's entry for a package installed from its own build, when built again since from the same sources.</summary>
    internal static BundleEntry? StaleBuild(string name, PackageMarker marker)
        => Current is { Index.FromSource: true } bundle && marker.Spec == ProwlSource.Prefix + name.ToLowerInvariant() && bundle.Find(name) is { BuildHash: not null } own
            && own.Version == marker.Resolved && own.BuildHash != marker.Build ? own : null;

    /// <summary>Whether the lock names a build of someone's working copy, which only that editor has.</summary>
    public static bool IsForeignBuild(string name, PackageLockEntry entry)
        => IsSourceBuild(entry.Resolved) && Current?.Find(name)?.Version != entry.Resolved;

    /// <summary>The manifest entries of a project that takes every default.</summary>
    public (string Name, PackageDependency Dependency)[] NewProjectDependencies()
        => [.. Index.Packages.Where(p => p.NewProjects && SupportsEngine(p.Engine))
            .Select(p => (p.Name, new PackageDependency("prowl:" + p.Name, null, RangeFrom(p.Version))))];

    /// <summary>
    /// Adds the defaults this project has not been offered yet, such as a feature that has since moved out of the engine.
    /// Those that new projects don't get are added only where the project shows it uses them.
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
                if (!entry.NewProjects && !Uses(project, entry.Detect)) continue;
                manifest.Dependencies[entry.Name] = new PackageDependency(ProwlSource.Prefix + entry.Name, null, RangeFrom(entry.Version));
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

    private static readonly string[] s_detectedIn = [".cs", ".scene", ".prefab", ".yaml"];

    private static bool Uses(Project project, string[] patterns)
    {
        if (patterns.Length == 0) return false;
        var regex = new Regex(string.Join('|', patterns.Select(p => $"(?:{p})")), RegexOptions.CultureInvariant);
        foreach (string root in new[] { project.AssetsPath, project.ProjectSettingsPath }.Where(Directory.Exists))
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                if (s_detectedIn.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) && regex.IsMatch(File.ReadAllText(file)))
                    return true;
        return false;
    }
}
