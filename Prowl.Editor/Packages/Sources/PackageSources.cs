// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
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

    /// <summary>Which of <paramref name="versions"/> are worth offering as an update: by default all of them.</summary>
    Task<IReadOnlyList<string>> UpdateCandidatesAsync(string spec, IReadOnlyList<string> versions, CancellationToken cancel) => Task.FromResult(versions);

    /// <summary>Turns a pin (a tag, branch, revision or exact version; null for the default) into an exact id.</summary>
    Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel);

    /// <summary>Writes the archive of a resolved package exactly as the remote has it.</summary>
    Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    /// <summary>Reads the metadata of a package already extracted into a staging folder.</summary>
    PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package);

    /// <summary>
    /// Where this source's archives come from when the spec alone does not say, such as the feeds it asks. Part of the
    /// cache key, so an archive from one place is never served for another.
    /// </summary>
    string CacheScope => "";

    /// <summary>Where an archive entry goes in the package folder, or null to drop it. By default every entry stays.</summary>
    string? MapEntry(ResolvedPackage package, string entryPath) => entryPath;

    /// <summary>
    /// The mapping for one archive, given every entry path in it. For sources whose choices depend on the whole archive
    /// (NuGet picks one framework folder). <paramref name="readText"/> reads an entry as text, or null when it is missing.
    /// By default each entry goes through <see cref="MapEntry"/>.
    /// </summary>
    Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText) => path => MapEntry(package, path);

    /// <summary>Combines two requests for one package into one, or null when they conflict. By default they must be equal.</summary>
    string? Reconcile(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal) ? a : null;

    /// <summary>Whether the version <paramref name="resolved"/> is inside a dependent's <paramref name="range"/>. Sources without ranges accept any.</summary>
    bool Satisfies(string resolved, string range) => true;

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
/// <summary>A dependency: where it comes from, the version to install, and optionally the range of versions the dependent works with.</summary>
public sealed record PackageDependency(string Source, string? Version, string? Range = null);

/// <summary>Which sources may be contacted. Local operations (folder, zip) are always on.</summary>
public sealed class PackageProviderSettings
{
    private readonly object _lock = new();
    private volatile HashSet<string> _enabled = new(["git", "github", "nuget"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The sources switched on. Replaced rather than changed, so worker threads can read it at any time.</summary>
    public IReadOnlySet<string> Enabled => _enabled;

    public void Set(IEnumerable<string> schemes)
    {
        lock (_lock) _enabled = new HashSet<string>(schemes, StringComparer.OrdinalIgnoreCase);
    }

    public void Enable(string scheme) => Change(set => set.Add(scheme));
    public void Disable(string scheme) => Change(set => set.Remove(scheme));

    private void Change(Action<HashSet<string>> edit)
    {
        lock (_lock)
        {
            var next = new HashSet<string>(_enabled, StringComparer.OrdinalIgnoreCase);
            edit(next);
            _enabled = next;
        }
    }
}

public static class PackageSources
{
    /// <summary>The per user switches. The editor's Packages preferences fill it in.</summary>
    public static PackageProviderSettings Providers { get; } = new();

    private static readonly string[] s_alwaysOn = ["folder", "zip"];

    private static readonly AsyncLocal<bool> s_unattended = new();

    /// <summary>Whether the work running now was not asked for by the user, so nothing may prompt for a sign-in.</summary>
    public static bool IsUnattended => s_unattended.Value;

    /// <summary>Marks the work started inside the returned scope as unattended, as a background update check is.</summary>
    public static IDisposable Unattended()
    {
        bool before = s_unattended.Value;
        s_unattended.Value = true;
        return new Scope(() => s_unattended.Value = before);
    }

    private static readonly AsyncLocal<string?> s_projectRoot = new();

    /// <summary>The folder of the project whose packages are being read or changed now, which relative local paths start from.</summary>
    public static string? ProjectRoot => s_projectRoot.Value;

    /// <summary>Makes relative local paths inside the returned scope start from <paramref name="projectRoot"/>.</summary>
    public static IDisposable ForProject(string projectRoot)
    {
        string? before = s_projectRoot.Value;
        // Without a trailing separator, which would make the project its own parent below.
        s_projectRoot.Value = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        return new Scope(() => s_projectRoot.Value = before);
    }

    /// <summary>
    /// A local path as a spec writes it: relative to the project when it is beside the project (inside the folder that holds
    /// it), so a team that keeps both in one place shares one manifest; absolute otherwise.
    /// </summary>
    internal static string PortablePath(string path)
    {
        string? root = ProjectRoot;
        string full = Path.GetFullPath(path, root ?? Directory.GetCurrentDirectory());
        string? parent = root == null ? null : Path.GetDirectoryName(root);
        StringComparison paths = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (parent == null || !full.StartsWith(parent + Path.DirectorySeparatorChar, paths))
            return full.Replace('\\', '/').TrimEnd('/');
        return Path.GetRelativePath(root!, full).Replace('\\', '/').TrimEnd('/');
    }

    /// <summary>Where a local path from a spec is on disk.</summary>
    internal static string LocalPath(string path) => Path.GetFullPath(path, ProjectRoot ?? Directory.GetCurrentDirectory());

    private sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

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
        if (IsDrivePath(spec)) return null;
        int colon = spec.IndexOf(':');
        return colon > 0 && spec[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+') ? spec[..colon] : null;
    }

    /// <summary>Which package a spec is, or null when its source can't read it.</summary>
    internal static string? IdentityOf(string spec)
    {
        try { return For(spec).Identity(spec); }
        catch (PackageException) { return null; }
    }

    // "C:\x" is a Windows drive, not a source named C.
    private static bool IsDrivePath(string spec) => spec.Length > 2 && char.IsAsciiLetter(spec[0]) && spec[1] == ':' && spec[2] is '\\' or '/';

    /// <summary>The source that reads <paramref name="spec"/>. An unknown scheme throws, naming it and the known ones.</summary>
    /// <param name="evenIfOff">For reading what is already installed, which contacts nothing: a source switched off is still given.</param>
    public static IPackageSource For(string spec, bool evenIfOff = false)
    {
        string? scheme = SchemeOf(spec);
        lock (s_lock)
        {
            if (scheme != null && s_sources.TryGetValue(scheme, out IPackageSource? source))
            {
                if (!evenIfOff && !IsEnabled(scheme))
                    throw new PackageException($"The '{scheme}' package source is switched off. Switch it on in the Package Manager menu.");
                return source;
            }
            string known = string.Join(", ", s_sources.Keys.Order(StringComparer.OrdinalIgnoreCase));
            throw new PackageException(scheme == null && (IsDrivePath(spec) || Path.IsPathFullyQualified(spec))
                ? $"'{spec}' is a folder on disk. Write it as folder:{spec}, or zip:{spec} for an archive."
                : scheme == null
                ? $"'{spec}' does not name a source. Start it with one of: {known} (for example git:owner/repo)."
                : $"Unknown package source '{scheme}'. Known sources: {known}.");
        }
    }

    /// <summary>The part of a spec after its scheme.</summary>
    public static string AddressOf(string spec) => spec[(spec.IndexOf(':') + 1)..];

    /// <summary>Registers the built-in sources that nobody has registered yet.</summary>
    public static void EnsureDefaults()
    {
        RegisterScanned(typeof(GitSourceSettings));
        RegisterScanned(typeof(GitHubSourceSettings));
        RegisterScanned(typeof(NuGetSourceSettings));
        lock (s_lock)
        {
            if (!s_sources.ContainsKey("folder")) s_sources["folder"] = new FolderSource();
            if (!s_sources.ContainsKey("zip")) s_sources["zip"] = new ZipSource();
        }
    }

    /// <summary>A source an editor class provides: its settings type, its name, and the scheme it reads.</summary>
    public sealed record SourceDescriptor(Type SettingsType, string Name, int Order, string Scheme);

    private static readonly List<SourceDescriptor> s_descriptors = [];

    /// <summary>Every source declared with <see cref="PackageSourceAttribute"/>, in listing order.</summary>
    public static IReadOnlyList<SourceDescriptor> Descriptors
    {
        get { lock (s_lock) return [.. s_descriptors.OrderBy(d => d.Order).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)]; }
    }

    /// <summary>
    /// Takes a class found by the type scan: one with <see cref="PackageSourceAttribute"/> that derives from
    /// <see cref="PackageSourceSettings"/> registers its source, unless one of that kind is already there.
    /// </summary>
    public static void RegisterScanned(Type type)
    {
        if (type.IsAbstract || !typeof(PackageSourceSettings).IsAssignableFrom(type)) return;
        if (type.GetCustomAttribute<PackageSourceAttribute>() is not { } attribute) return;

        var settings = (PackageSourceSettings)Activator.CreateInstance(type)!;
        IPackageSource source = settings.CreateSource();
        lock (s_lock)
        {
            if (!s_sources.TryGetValue(source.Scheme, out IPackageSource? known) || known.GetType() != source.GetType())
                s_sources[source.Scheme] = source;
            s_descriptors.RemoveAll(d => d.SettingsType == type);
            s_descriptors.Add(new SourceDescriptor(type, attribute.Name, attribute.Order, source.Scheme));
        }
    }

    /// <summary>The registered source for a scheme, whether or not it is switched on, or null.</summary>
    public static IPackageSource? Find(string scheme)
    {
        lock (s_lock) return s_sources.GetValueOrDefault(scheme);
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
