// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>A package source: git, a folder, a zip, NuGet. The core does extraction, hashing and writing; a source never writes into the project.</summary>
public interface IPackageSource
{
    /// <summary>The prefix of a spec this source reads, such as "git".</summary>
    string Scheme { get; }

    /// <summary>The spec without the scheme or the version, in one canonical spelling. Pure string work, no network.</summary>
    string Normalize(string spec);

    /// <summary>The versions (tags, releases) that can be asked for, newest first.</summary>
    Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel);

    /// <summary>Turns a pin (a tag, branch, revision or exact version; null for the default) into an exact id.</summary>
    Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel);

    /// <summary>Writes the archive of a resolved package exactly as the remote has it.</summary>
    Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    /// <summary>Reads the metadata of a package already extracted into a staging folder.</summary>
    PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package);

    /// <summary>Where an archive entry goes in the package folder, or null to drop it. By default every entry stays.</summary>
    string? MapEntry(ResolvedPackage package, string entryPath) => entryPath;

    /// <summary>
    /// The mapping for one archive, given every entry path in it. For sources whose choices depend on the whole archive
    /// (NuGet picks one framework folder). By default each entry goes through <see cref="MapEntry"/>.
    /// </summary>
    Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths) => path => MapEntry(package, path);

    /// <summary>Combines two requests for one package into one, or null when they conflict. By default they must be equal.</summary>
    string? Reconcile(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal) ? a : null;

    /// <summary>Says which repository or package a spec is, whatever its spelling or source. Two specs with one identity are one package.</summary>
    string Identity(string spec) => Normalize(spec);

    /// <summary>The version written inside a spec ("owner/repo@v1", "...#v1"), or null. Used when none is given separately.</summary>
    string? VersionIn(string spec) => null;

    /// <summary>Which version of the extraction rules this source applies. Raising it makes folders extracted by older rules need a restore.</summary>
    int ConverterVersion => 1;
}

/// <summary>A package pinned to exact content. <c>Resolved</c> means whatever the source says it does.</summary>
public sealed record ResolvedPackage(string Scheme, string Spec, string Resolved, string? Version);

/// <summary>What a source reports about a package once extracted.</summary>
public sealed record PackageMetadata(
    string Name, string Version, string DisplayName, string Description,
    string Author, string License, string DocumentationUrl,
    IReadOnlyList<string> Keywords, IReadOnlyDictionary<string, PackageDependency> Dependencies);

/// <summary>A dependency as written in a manifest: a source such as "git:owner/repo", and the version that pins it.</summary>
public sealed record PackageDependency(string Source, string? Version);

/// <summary>Which sources may be contacted. Local operations (folder, zip) are always on.</summary>
public sealed class PackageProviderSettings
{
    public HashSet<string> Enabled { get; } = new(["git", "github", "nuget"], StringComparer.OrdinalIgnoreCase);
}

public static class PackageSources
{
    /// <summary>The per user switches. The editor's Packages preferences fill it in.</summary>
    public static PackageProviderSettings Providers { get; } = new();

    private static readonly string[] s_alwaysOn = ["folder", "zip"];

    /// <summary>Whether a source may be used: always for local ones, else when it is switched on.</summary>
    public static bool IsEnabled(string scheme)
        => s_alwaysOn.Contains(scheme, StringComparer.OrdinalIgnoreCase) || Providers.Enabled.Contains(scheme);

    private static readonly Dictionary<string, IPackageSource> s_sources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_lock = new();

    public static void Register(IPackageSource source)
    {
        lock (s_lock) s_sources[source.Scheme] = source;
    }

    /// <summary>The scheme of a spec: the text before the first colon, or null when there is none.</summary>
    public static string? SchemeOf(string spec)
    {
        int colon = spec.IndexOf(':');
        return colon > 0 && spec[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+') ? spec[..colon] : null;
    }

    /// <summary>The source that reads <paramref name="spec"/>. An unknown scheme throws, naming it and the known ones.</summary>
    public static IPackageSource For(string spec)
    {
        string? scheme = SchemeOf(spec);
        lock (s_lock)
        {
            if (scheme != null && s_sources.TryGetValue(scheme, out IPackageSource? source))
            {
                if (!IsEnabled(scheme))
                    throw new PackageException($"The '{scheme}' package source is switched off. Switch it on in the Package Manager menu.");
                return source;
            }
            string known = string.Join(", ", s_sources.Keys.Order(StringComparer.OrdinalIgnoreCase));
            throw new PackageException(scheme == null
                ? $"'{spec}' does not name a source. Start it with one of: {known} (for example git:owner/repo)."
                : $"Unknown package source '{scheme}'. Known sources: {known}.");
        }
    }

    /// <summary>The part of a spec after its scheme.</summary>
    public static string AddressOf(string spec) => spec[(spec.IndexOf(':') + 1)..];

    /// <summary>Registers the built-in sources that nobody has registered yet.</summary>
    public static void EnsureDefaults()
    {
        lock (s_lock)
        {
            if (!s_sources.ContainsKey("git")) s_sources["git"] = new GitSource();
            if (!s_sources.ContainsKey("github")) s_sources["github"] = new GitHubSource();
            if (!s_sources.ContainsKey("nuget")) s_sources["nuget"] = new NuGetSource();
            if (!s_sources.ContainsKey("folder")) s_sources["folder"] = new FolderSource();
            if (!s_sources.ContainsKey("zip")) s_sources["zip"] = new ZipSource();
        }
    }

    /// <summary>Every registered source that has a switch, enabled or not.</summary>
    public static IReadOnlyList<IPackageSource> Switchable()
    {
        lock (s_lock) return [.. s_sources.Values.Where(s => !s_alwaysOn.Contains(s.Scheme, StringComparer.OrdinalIgnoreCase)).OrderBy(s => s.Scheme, StringComparer.OrdinalIgnoreCase)];
    }

    internal static IReadOnlyList<IPackageSource> All()
    {
        lock (s_lock) return [.. s_sources.Values];
    }
}
