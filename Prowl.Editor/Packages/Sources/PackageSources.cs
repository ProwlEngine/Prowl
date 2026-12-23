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

/// <summary>A package source. The core does extraction, hashing and writing; a source never writes into the project.</summary>
public interface IPackageSource
{
    string Scheme { get; }

    /// <summary>The spec in one canonical spelling, without the version. No network.</summary>
    string Normalize(string spec);

    Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel);

    Task<IReadOnlyList<string>> UpdateCandidatesAsync(string spec, IReadOnlyList<string> versions, CancellationToken cancel) => Task.FromResult(versions);

    Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel);

    /// <summary>As above, for a source that picks a version by the ranges asked of it.</summary>
    Task<ResolvedPackage> ResolveAsync(string spec, string? pin, IReadOnlyList<string> ranges, CancellationToken cancel) => ResolveAsync(spec, pin, cancel);

    Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    PackageDescriptor ReadManifest(string stagedFolder, ResolvedPackage package);

    /// <summary>Where archives come from when the spec does not say, such as the feeds asked. Part of the cache key.</summary>
    string CacheScope => "";

    /// <summary>Where each archive entry goes in the package folder, or null to drop it.</summary>
    Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText) => path => path;

    /// <summary>Combines two requests for one package, or null when they conflict.</summary>
    string? Reconcile(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal) ? a : null;

    bool Satisfies(string resolved, string range) => true;

    /// <summary>Two specs with one identity are one package, whatever their spelling.</summary>
    string Identity(string spec) => Normalize(spec);

    string? VersionIn(string spec) => null;

    /// <summary>Raising it makes folders extracted by older rules need a restore.</summary>
    int ConverterVersion => 1;

    /// <summary>An archive the editor carries for this package, taken ahead of the cache and never added to it.</summary>
    string? LocalArchive(ResolvedPackage package) => null;

    /// <summary>False for a source whose archives may differ between editors, so a lock file's hashes would not match.</summary>
    bool ChecksLockHashes => true;
}

public sealed record ResolvedPackage(string Scheme, string Spec, string Resolved, string? Version);

public sealed record PackageDependency(string Source, string? Version, string? Range = null);

public sealed class PackageProviderSettings
{
    private readonly object _lock = new();
    private volatile HashSet<string> _enabled = new(["git", "github", "nuget"], StringComparer.OrdinalIgnoreCase);

    // Replaced rather than changed, so worker threads can read it at any time.
    public IReadOnlySet<string> Enabled => _enabled;

    public void Set(IEnumerable<string> schemes)
    {
        lock (_lock) _enabled = new HashSet<string>(schemes, StringComparer.OrdinalIgnoreCase);
    }
}

public static class PackageSources
{
    public static PackageProviderSettings Providers { get; } = new();

    private static readonly string[] s_alwaysOn = ["folder", "zip", "prowl"];

    private static readonly AsyncLocal<bool> s_unattended = new();

    /// <summary>Work the user did not ask for, so nothing may prompt for a sign-in.</summary>
    public static bool IsUnattended => s_unattended.Value;

    public static IDisposable Unattended()
    {
        bool before = s_unattended.Value;
        s_unattended.Value = true;
        return new Scope(() => s_unattended.Value = before);
    }

    private static readonly AsyncLocal<string?> s_projectRoot = new();

    public static string? ProjectRoot => s_projectRoot.Value;

    public static IDisposable ForProject(string projectRoot)
    {
        string? before = s_projectRoot.Value;
        // Without a trailing separator, which would make the project its own parent below.
        s_projectRoot.Value = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRoot));
        return new Scope(() => s_projectRoot.Value = before);
    }

    // Relative when beside the project (in the folder holding it), so a team keeping both together shares one manifest.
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

    internal static string LocalPath(string path) => Path.GetFullPath(path, ProjectRoot ?? Directory.GetCurrentDirectory());

    private sealed class Scope(Action end) : IDisposable
    {
        public void Dispose() => end();
    }

    public static bool IsEnabled(string scheme)
        => s_alwaysOn.Contains(scheme, StringComparer.OrdinalIgnoreCase) || Providers.Enabled.Contains(scheme);

    private static readonly Dictionary<string, IPackageSource> s_sources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object s_lock = new();

    public static void Register(IPackageSource source)
    {
        lock (s_lock) s_sources[source.Scheme] = source;
    }

    public static string? SchemeOf(string spec)
    {
        if (IsDrivePath(spec)) return null;
        int colon = spec.IndexOf(':');
        return colon > 0 && spec[..colon].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '+') ? spec[..colon] : null;
    }

    internal static string? IdentityOf(string spec)
    {
        try { return For(spec).Identity(spec); }
        catch (PackageException) { return null; }
    }

    // "C:\x" is a Windows drive, not a source named C.
    private static bool IsDrivePath(string spec) => spec.Length > 2 && char.IsAsciiLetter(spec[0]) && spec[1] == ':' && spec[2] is '\\' or '/';

    // evenIfOff: for reading what is installed, which contacts nothing.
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

    public static string AddressOf(string spec) => spec[(spec.IndexOf(':') + 1)..];

    public static void EnsureDefaults()
    {
        RegisterScanned(typeof(GitSourceSettings));
        RegisterScanned(typeof(GitHubSourceSettings));
        RegisterScanned(typeof(NuGetSourceSettings));
        lock (s_lock)
        {
            if (!s_sources.ContainsKey("prowl")) s_sources["prowl"] = new ProwlSource();
            if (!s_sources.ContainsKey("folder")) s_sources["folder"] = new FolderSource();
            if (!s_sources.ContainsKey("zip")) s_sources["zip"] = new ZipSource();
        }
    }

    public sealed record SourceDescriptor(Type SettingsType, string Name, int Order, string Scheme);

    private static readonly List<SourceDescriptor> s_descriptors = [];

    public static IReadOnlyList<SourceDescriptor> Descriptors
    {
        get { lock (s_lock) return [.. s_descriptors.OrderBy(d => d.Order).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)]; }
    }

    /// <summary>Registers the source of a scanned settings class, unless one of that kind is already there.</summary>
    public static bool RegisterScanned(Type type)
    {
        if (type.IsAbstract || !typeof(PackageSourceSettings).IsAssignableFrom(type)) return false;
        if (type.GetCustomAttribute<PackageSourceAttribute>() is not { } attribute) return false;

        var settings = (PackageSourceSettings)Activator.CreateInstance(type)!;
        IPackageSource source = settings.CreateSource();
        lock (s_lock)
        {
            if (!s_sources.TryGetValue(source.Scheme, out IPackageSource? known) || known.GetType() != source.GetType())
                s_sources[source.Scheme] = source;
            s_descriptors.RemoveAll(d => d.SettingsType == type);
            s_descriptors.Add(new SourceDescriptor(type, attribute.Name, attribute.Order, source.Scheme));
        }
        return true;
    }

    public static IPackageSource? Find(string scheme)
    {
        lock (s_lock) return s_sources.GetValueOrDefault(scheme);
    }

    public static IReadOnlyList<IPackageSource> Switchable()
    {
        lock (s_lock) return [.. s_sources.Values.Where(s => !s_alwaysOn.Contains(s.Scheme, StringComparer.OrdinalIgnoreCase)).OrderBy(s => s.Scheme, StringComparer.OrdinalIgnoreCase)];
    }

    internal static IReadOnlyList<IPackageSource> All()
    {
        lock (s_lock) return [.. s_sources.Values];
    }
}
