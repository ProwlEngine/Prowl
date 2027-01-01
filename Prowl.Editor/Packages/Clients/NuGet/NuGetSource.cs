// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using NuGet.Packaging;
using NuGet.Versioning;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

public sealed class NuGetSource(NuGetClient? client = null) : IPackageSource, IReleaseBrowser, IPackageCatalog
{
    // Feeds in the order they are asked. The first one that has a package supplies it, so a private feed listed
    // before nuget.org keeps a public package of the same id from taking its place.
    private IReadOnlyList<NuGetClient> _clients = client != null ? [client] : [];
    private IReadOnlyList<NuGetClient> Clients => _clients.Count > 0 ? _clients : _clients = [new NuGetClient()];

    internal IReadOnlyList<string> FeedHosts => [.. Clients.Select(c => c.Host)];

    public string CacheScope => string.Join('\n', Clients.Select(c => c.ServiceIndex));

    internal void UseFeeds(IReadOnlyList<NuGetClient> clients)
    {
        lock (_owners)
        {
            _clients = clients;
            _owners.Clear();
        }
    }

    private readonly ConcurrentDictionary<string, NuGetClient> _owners = new(StringComparer.OrdinalIgnoreCase);

    // The first feed that has the id at all, at any version, owns it: a later feed never supplies that id, so a public
    // package cannot stand in for a private one whose only versions are pre-releases or unlisted.
    private async Task<(NuGetClient Feed, IReadOnlyList<string> Versions)?> OwnerAsync(string id, CancellationToken cancel)
    {
        IReadOnlyList<NuGetClient> feeds = Clients;
        foreach (NuGetClient feed in feeds)
            if (await feed.GetVersionsAsync(id, cancel).ConfigureAwait(false) is { Count: > 0 } versions)
            {
                // Feeds changed meanwhile leave the owner to be looked for again.
                lock (_owners)
                    if (ReferenceEquals(_clients, feeds)) _owners[id] = feed;
                return (feed, versions);
            }
        return null;
    }

    internal static readonly string[] s_hostRuntimes = HostRuntimeChain();

    private static string[] HostRuntimeChain()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return os == "win" ? [os + "-" + arch, os] : [os + "-" + arch, os, "unix"];
    }

    // The shared framework's assembly versions; the editor's app-local libraries don't count, as packages may need others.
    internal static Func<string, Version?> ProvidedVersion { get; set; } = name =>
    {
        try { return s_framework.Value.TryGetValue(name, out string? path) ? AssemblyName.GetAssemblyName(path).Version : null; }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException) { return null; }
    };

    private static readonly Lazy<Dictionary<string, string>> s_framework = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string folder = RuntimeEnvironment.GetRuntimeDirectory();
        if (Directory.Exists(folder))
            foreach (string path in Directory.EnumerateFiles(folder, "*.dll"))
                map.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        return map;
    });

    // The NuGet packages and projects the editor is built with, by package id, as its deps.json lists them.
    internal static Func<string, NuGetVersion?> ShippedPackageVersion { get; set; } = id => s_shipped.Value.GetValueOrDefault(id);

    private static readonly Lazy<Dictionary<string, NuGetVersion>> s_shipped = new(() =>
    {
        var map = new Dictionary<string, NuGetVersion>(StringComparer.OrdinalIgnoreCase);
        // The host joins this list with ';' on every platform, unlike its other path lists. The app's own file is first.
        string? deps = (AppContext.GetData("APP_CONTEXT_DEPS_FILES") as string)?.Split(';')[0];
        try
        {
            if (deps == null || !File.Exists(deps) || JsonNode.Parse(File.ReadAllText(deps))?["libraries"] is not JsonObject libraries) return map;
            foreach ((string key, JsonNode? library) in libraries)
            {
                if ((string?)library?["type"] is not ("package" or "project") || key.Split('/') is not [string id, string version]) continue;
                if (NuGetVersion.TryParse(version, out NuGetVersion? parsed)) map[id] = parsed;
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return map;
    });

    /// <summary>
    /// Whether the editor already has a dependency: a package it ships in a version the request allows, or a framework assembly
    /// at that version or newer. Old packages list the framework's own assemblies (System.IO, System.Globalization) this way.
    /// </summary>
    internal static bool IsProvidedByEditor(string id, string? version, string? range)
    {
        VersionRange? wanted = range != null && VersionRange.TryParse(range, out VersionRange? parsed) ? parsed : null;
        if (ShippedPackageVersion(id) is { } shipped)
            return wanted != null ? wanted.Satisfies(shipped)
                : version == null || (NuGetVersion.TryParse(version, out NuGetVersion? pinned) && pinned == shipped);
        return wanted != null && ProvidedVersion(id) is { } have
            && (!wanted.HasLowerBound || (wanted.IsMinInclusive ? have >= wanted.MinVersion.Version : have > wanted.MinVersion.Version));
    }

    public string Scheme => "nuget";

    // 4: MSBuild's folders are kept as the package has them, and Fody installs as a package of its own.
    // 6: Dependencies the editor ships are left out of package.json, on every platform.
    public int ConverterVersion => 6;

    public string Normalize(string spec)
    {
        string id = PackageSources.AddressOf(spec).Trim();
        if (!NuGetClient.IsValidId(id)) throw new PackageException($"'{id}' is not a valid NuGet package id.");
        return "nuget:" + id.ToLowerInvariant();
    }

    private static string IdOf(string spec) => PackageSources.AddressOf(spec);

    public async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        string id = IdOf(Normalize(spec));
        return [.. PackageVersion.NewestFirst((await OwnerAsync(id, cancel))?.Versions ?? [])];
    }

    // Unlisted versions are never installed by default, so they aren't offered as updates either.
    public async Task<IReadOnlyList<string>> UpdateCandidatesAsync(string spec, IReadOnlyList<string> versions, CancellationToken cancel)
    {
        string id = IdOf(Normalize(spec));
        // The versions came from the owner a moment ago, so it is not looked for again.
        NuGetClient? feed = _owners.TryGetValue(id, out NuGetClient? known) ? known : (await OwnerAsync(id, cancel))?.Feed;
        if (feed == null) return versions;
        // A feed that only lists versions can't say which are unlisted, so every version stays a candidate.
        if (await feed.GetReleasesAsync(id, cancel) is not { } releases) return versions;
        var unlisted = releases.Where(r => !r.Listed).Select(r => NuGetClient.NormalizeVersion(r.Version)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. PackageVersion.NewestFirst(versions.Where(v => !unlisted.Contains(NuGetClient.NormalizeVersion(v))))];
    }

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        string normalized = Normalize(spec);
        string id = IdOf(normalized);
        if (Bundled(id, pin) is { } bundled) return new ResolvedPackage(Scheme, normalized, bundled, bundled);
        try { return await ResolveOnlineAsync(normalized, id, pin, cancel); }
        catch (Exception ex) when (ex is PackageException or System.Net.Http.HttpRequestException && Bundled(id, pin, anyInRange: !PackageVersion.TryParse(pin, out _)) is { } fallback)
        {
            return new ResolvedPackage(Scheme, normalized, fallback, fallback);
        }
    }

    // A version the editor carries, when a feed would give that one too: an exact pin, or the minimum of a range.
    private static string? Bundled(string id, string? pin, bool anyInRange = false)
    {
        if (BundledPackages.Current is not { } bundle || !VersionRange.TryParse(pin, out VersionRange? range) || range.IsFloating) return null;
        return bundle.NuGet(id).Select(b => NuGetVersion.Parse(b.Version.ToString())).Order()
            .FirstOrDefault(v => range.Satisfies(v) && (anyInRange || v == range.MinVersion))?.ToNormalizedString();
    }

    private async Task<ResolvedPackage> ResolveOnlineAsync(string normalized, string id, string? pin, CancellationToken cancel)
    {
        (NuGetClient feed, IReadOnlyList<string> known) = await OwnerAsync(id, cancel) ?? throw new PackageException($"NuGet has no package {id}.");
        string version;
        if (string.IsNullOrWhiteSpace(pin))
            version = await feed.GetLatestListedAsync(id, cancel)
                ?? throw new PackageException($"NuGet has no listed version of {id}. Ask for one by number.");
        else
        {
            version = pin.Trim();
            if (!PackageVersion.TryParse(version, out _) && VersionRange.TryParse(version, out VersionRange? range))
                version = await BestInRangeAsync(feed, id, range, known, cancel) ?? throw new PackageException($"NuGet has no {id} in {version}.");
            if (!known.Any(v => NuGetClient.NormalizeVersion(v) == NuGetClient.NormalizeVersion(version)))
                throw new PackageException($"NuGet has no {id} {version}.");
        }
        version = NuGetClient.NormalizeVersion(version);
        return new ResolvedPackage(Scheme, normalized, version, version);
    }

    // The version a range gives as NuGet restores it: the lowest it allows, or the newest match for a floating one like
    // "1.*". Pre-releases only when the range names one, and versions the author unlisted only when nothing listed fits.
    private static async Task<string?> BestInRangeAsync(NuGetClient feed, string id, VersionRange range, IReadOnlyList<string> known, CancellationToken cancel)
    {
        bool preRelease = range.MinVersion?.IsPrerelease == true || range.MaxVersion?.IsPrerelease == true || range.Float?.IncludePrerelease == true;
        List<NuGetVersion> fits = [.. known
            .Select(v => NuGetVersion.TryParse(v, out NuGetVersion? parsed) ? parsed : null)
            .OfType<NuGetVersion>()
            .Where(v => Satisfies(range, v) && (preRelease || !v.IsPrerelease))
            .Order()];
        if (fits.Count == 0) return null;

        IReadOnlyList<NuGetClient.NuGetRelease> releases = await feed.GetReleasesAsync(id, cancel) ?? [];
        var unlisted = releases.Where(r => !r.Listed).Select(r => NuGetClient.NormalizeVersion(r.Version)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<NuGetVersion> listed = [.. fits.Where(v => !unlisted.Contains(NuGetClient.NormalizeVersion(v.ToNormalizedString())))];
        List<NuGetVersion> pool = listed.Count > 0 ? listed : fits;
        return (range.IsFloating ? pool[^1] : pool[0]).ToNormalizedString();
    }

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel)
    {
        string id = IdOf(Normalize(spec));
        IReadOnlyList<NuGetClient.NuGetRelease> releases = [];
        foreach (NuGetClient feed in Clients)
        {
            // A feed that only lists versions gives each as listed, with no date.
            releases = await feed.GetReleasesAsync(id, cancel)
                ?? [.. (await feed.GetVersionsAsync(id, cancel)).Select(v => new NuGetClient.NuGetRelease(v, true, null))];
            if (releases.Count > 0) break;
        }
        return [.. releases
            .OrderByDescending(r => PackageVersion.ParseOrNull(r.Version))
            .Select(r => new ReleaseInfo(r.Version, r.Version, "", r.Published, PackageVersion.ParseOrNull(r.Version)?.IsPreRelease ?? r.Version.Contains('-'), IsTag: false, r.Listed, r.Vulnerabilities))];
    }

    public async Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<CatalogEntry>();
        PackageException? failure = null;
        int answered = 0;
        // A feed that can't be searched (a sign-in not set up, one that is down) leaves the others' results; only when
        // none answers is that an error.
        foreach (NuGetClient feed in Clients)
        {
            IReadOnlyList<CatalogEntry> results;
            try { results = await feed.SearchAsync(query, includePreRelease, take, cancel, skip); }
            catch (PackageException ex)
            {
                failure ??= ex;
                Runtime.Debug.LogWarning($"[Packages] Searching {feed.Host} failed: {ex.Message}");
                continue;
            }
            answered++;
            found.AddRange(results.Where(r => seen.Add(r.Spec)));
        }
        if (answered == 0 && failure != null) throw failure;
        return found;
    }

    public async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string id = IdOf(package.Spec);
        if (BundledPackages.Current?.NuGet(id).FirstOrDefault(b => NuGetClient.NormalizeVersion(b.Version.ToString()) == NuGetClient.NormalizeVersion(package.Resolved)).File is { } bundled)
        {
            await using FileStream file = File.OpenRead(bundled);
            await file.CopyToAsync(archive, cancel);
            return;
        }
        if (await OwnerAsync(id, cancel) is not { } owner || !owner.Versions.Any(v => NuGetClient.NormalizeVersion(v) == NuGetClient.NormalizeVersion(package.Resolved)))
            throw new PackageException($"NuGet has no {id} {package.Resolved}.");
        await owner.Feed.DownloadPackageAsync(id, package.Resolved, archive, cancel);
    }

    // A bare version means that version or newer, as in a nuspec, so requests combine to the range both allow. The bare
    // one is kept when it is that range's minimum, so a pin still resolves to exactly its version.
    public string? Reconcile(string? a, string? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        if (!VersionRange.TryParse(a, out VersionRange? x) || !VersionRange.TryParse(b, out VersionRange? y)) return a;
        // The float starting highest is kept while the other request reaches as far, and is otherwise capped where the
        // other ends. A minimum the capped float can't hold leaves the plain range both allow.
        if (x.IsFloating || y.IsFloating)
        {
            VersionRange span = VersionRange.CommonSubSet([FloatSpan(x), FloatSpan(y)]);
            if (Empty(span)) return null;
            (string text, VersionRange floating) = new[] { (a, x), (b, y) }.Where(r => r.Item2.IsFloating)
                .OrderByDescending(r => r.Item2.MinVersion).ThenByDescending(r => SameUpperBound(FloatSpan(r.Item2), span)).First();
            if (SameUpperBound(FloatSpan(floating), span)) return text;
            if (floating.MinVersion == span.MinVersion && floating.IsMinInclusive == span.IsMinInclusive)
                return new VersionRange(floating.MinVersion, floating.IsMinInclusive, span.MaxVersion, span.IsMaxInclusive, floating.Float).ToNormalizedString();
            return span.Equals(x) ? a : span.Equals(y) ? b : span.ToNormalizedString();
        }

        VersionRange both = VersionRange.CommonSubSet([x, y]);
        if (Empty(both)) return null;
        foreach ((string text, VersionRange range) in new[] { (a, x), (b, y) })
            if (PackageVersion.TryParse(text, out _) && both.IsMinInclusive && both.MinVersion == range.MinVersion) return text;
        return both.Equals(x) ? a : both.Equals(y) ? b : both.ToNormalizedString();
    }

    private static bool Empty(VersionRange range)
        => range.HasLowerAndUpperBounds && (range.MinVersion > range.MaxVersion || range.MinVersion == range.MaxVersion && !(range.IsMinInclusive && range.IsMaxInclusive));

    // The versions a floating range can pick: 1.* is below 2.0, 1.2.* below 1.3. Other kinds keep their own bounds.
    private static VersionRange FloatSpan(VersionRange range)
    {
        if (!range.IsFloating || range.MinVersion is not { } min) return range;
        NuGetVersion? below = range.Float.FloatBehavior switch
        {
            NuGetVersionFloatBehavior.Minor => new NuGetVersion(min.Major + 1, 0, 0),
            NuGetVersionFloatBehavior.Patch => new NuGetVersion(min.Major, min.Minor + 1, 0),
            NuGetVersionFloatBehavior.Revision => new NuGetVersion(min.Major, min.Minor, min.Patch + 1),
            _ => null,
        };
        if (below == null) return range;
        return range.HasUpperBound && range.MaxVersion < below
            ? new VersionRange(min, range.IsMinInclusive, range.MaxVersion, range.IsMaxInclusive)
            : new VersionRange(min, range.IsMinInclusive, below, includeMaxVersion: false);
    }

    private static bool SameUpperBound(VersionRange a, VersionRange b)
        => a.HasUpperBound == b.HasUpperBound && (!a.HasUpperBound || a.MaxVersion == b.MaxVersion && a.IsMaxInclusive == b.IsMaxInclusive);

    public bool Satisfies(string resolved, string range)
        => !VersionRange.TryParse(range, out VersionRange? parsed)
            || !NuGetVersion.TryParse(resolved, out NuGetVersion? version)
            || Satisfies(parsed, version);

    private static bool Satisfies(VersionRange range, NuGetVersion version)
        => range.Satisfies(version) && (!range.IsFloating || range.Float.Satisfies(version));

    public Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText)
    {
        // A nupkg stores entry names URI-escaped ("my%20file.txt"), so everything is matched and written decoded.
        List<string> decoded = [.. entryPaths.Select(Uri.UnescapeDataString)];
        var present = decoded.Select(p => p.ToLowerInvariant()).ToHashSet();
        Dictionary<string, string> named = NuspecFiles(entryPaths, decoded, readText);
        HashSet<string> assemblies = ManagedAssemblies(decoded);
        string? analyzers = AnalyzerFolder(decoded);
        string? content = BestContent(decoded);
        string? fody = FodyFolder(decoded);

        return raw =>
        {
            string path = Uri.UnescapeDataString(raw);
            string[] parts = path.Split('/');
            string name = parts[^1];
            string lower = path.ToLowerInvariant();

            if (named.TryGetValue(lower, out string? target)) return target;

            if (parts.Length == 1)
            {
                if (name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)) return ".nuspec";
                string stem = name.ToLowerInvariant();
                bool wanted = stem.StartsWith("readme", StringComparison.Ordinal) || stem.StartsWith("license", StringComparison.Ordinal) || stem.StartsWith("notice", StringComparison.Ordinal);
                return wanted && !named.Values.Contains(name, StringComparer.OrdinalIgnoreCase) ? name : null;
            }

            if (assemblies.Contains(lower)) return "Plugins/" + name;

            if (fody != null && parts.Length == 2 && parts[0].Equals(fody, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return Weaving.FodyWeaver.WeaverFolder + "/" + name;

            if (parts.Length == 2 && parts[0].Equals("weavers", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return PackageWeavers.Folder + "/" + name;

            if (analyzers != null && lower.StartsWith(analyzers, StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && lower[analyzers.Length..] is var rest && (!rest.Contains('/') || rest.StartsWith("cs/", StringComparison.Ordinal) && rest.LastIndexOf('/') == 2))
                // The C# build of an analyzer wins over the one for every language, as both would land on one file.
                return !rest.Contains('/') && present.Contains(analyzers + "cs/" + rest) ? null : "Analyzers/" + name;

            if (parts.Length >= 4 && parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("native", StringComparison.OrdinalIgnoreCase)
                && NativeRuntime(parts[1]) is { } rid)
            {
                string tail = string.Join('/', parts[3..]);
                // win7-x64, win10-x64 and the like all stand in for win-x64: only the best folder holding the file is taken.
                if (!parts[1].Equals(BestRuntimeFolder(present, rid, "native/" + tail.ToLowerInvariant()), StringComparison.OrdinalIgnoreCase)) return null;
                return $"Plugins/runtimes/{rid}/native/{tail}";
            }

            if (content != null && lower.StartsWith(content, StringComparison.Ordinal))
                return "Content/" + path[content.Length..];

            // What only MSBuild reads (build/, tools/, a task folder) keeps the package's own layout, so its targets find their files.
            return s_compiledFolders.Contains(parts[0]) ? null : PackageBuildFiles.Folder + "/" + path;
        };
    }

    // Folders whose files are placed above or never used: everything else is MSBuild's.
    private static readonly HashSet<string> s_compiledFolders = new(StringComparer.OrdinalIgnoreCase)
        { "lib", "ref", "runtimes", "content", "contentFiles", "analyzers", "weavers", "_rels", "package" };

    // win7-x64 and win10-x64 are win-x64, osx.10.12-x64 is osx-x64; null for a runtime Prowl does not ship to.
    internal static string? NativeRuntime(string rid)
    {
        string[] parts = rid.ToLowerInvariant().Split('-');
        if (parts.Length > 2) return null;
        string os = parts[0].Split('.')[0].TrimEnd("0123456789".ToCharArray());
        if (os is not ("win" or "linux" or "osx")) return null;
        if (parts.Length == 1) return os;
        return parts[1] is "x64" or "arm64" ? os + "-" + parts[1] : null;
    }

    private static string? BestRuntimeFolder(HashSet<string> present, string rid, string rest)
        => present.Where(p => p.StartsWith("runtimes/", StringComparison.Ordinal) && p.EndsWith("/" + rest, StringComparison.Ordinal))
            .Select(p => p["runtimes/".Length..^(rest.Length + 1)])
            .Where(f => !f.Contains('/') && NativeRuntime(f) == rid)
            .OrderByDescending(f => RuntimeRank(f, rid)).FirstOrDefault();

    private static Version RuntimeRank(string folder, string rid)
    {
        string lower = folder.ToLowerInvariant();
        if (lower == rid) return new Version(int.MaxValue, 0);
        string os = lower.Split('-')[0];
        string digits = new([.. os.SkipWhile(c => !char.IsAsciiDigit(c))]);
        if (os.StartsWith("win", StringComparison.Ordinal))
            return new Version(digits switch { "10" => 100, "81" => 81, "8" => 80, "7" => 70, _ => int.TryParse(digits, out int n) ? n : 0 }, 0);
        return Version.TryParse(digits.Contains('.') ? digits : digits + ".0", out Version? v) ? v : new Version(0, 0);
    }

    // The icon is kept hidden, so it is read by the Package Manager and never imported as a texture.
    private static string IconName(string file) => ".icon" + Path.GetExtension(file).ToLowerInvariant();

    private static Dictionary<string, string> NuspecFiles(IReadOnlyList<string> raw, IReadOnlyList<string> decoded, Func<string, string?> readText)
    {
        var named = new Dictionary<string, string>();
        string? nuspecPath = raw.FirstOrDefault(e => e.IndexOf('/') < 0 && e.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspecPath == null || readText(nuspecPath) is not { } text) return named;

        void Name(string? value, Func<string, string> target)
        {
            string path = value?.Trim().Replace('\\', '/').TrimStart('/') ?? "";
            string? entry = path.Length == 0 ? null : decoded.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry != null && target(entry) is var name && !IsReserved(name)) named[entry.ToLowerInvariant()] = name;
        }

        // Files the package manager writes or reads at the root, which a named file must not replace.
        static bool IsReserved(string name)
            => name is ".nuspec" or ".gitignore" || name.Equals(FolderLock.FileName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(PackageDescriptor.FileName, StringComparison.OrdinalIgnoreCase);

        try
        {
            var nuspec = new NuspecReader(XDocument.Parse(text));
            Name(nuspec.GetIcon(), IconName);
            Name(nuspec.GetReadme(), p => Path.GetFileName(p));
            Name(nuspec.GetLicenseMetadata() is { Type: LicenseType.File } license ? license.License : null, p => Path.GetFileName(p));
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or NuGet.Packaging.Core.PackagingException) { }
        return named;
    }

    // The lowercase paths that go to Plugins/, chosen as NuGet does: runtimes/<rid>/lib for the editor's runtime, else lib/,
    // else ref/, else loose lib/*.dll. A best folder holding only _._ is a match that installs nothing.
    private static HashSet<string> ManagedAssemblies(IReadOnlyList<string> entries)
    {
        string[][] split = [.. entries.Select(e => e.Split('/'))];
        static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

        foreach (string rid in s_hostRuntimes)
        {
            // unix and other names with no Prowl form match as written; of several legacy folders only the best counts.
            string? folder = split.Where(p => p.Length == 5 && Is(p[0], "runtimes") && Is(p[2], "lib") && (NativeRuntime(p[1]) ?? p[1].ToLowerInvariant()) == rid)
                .Select(p => p[1]).Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => RuntimeRank(f, rid)).FirstOrDefault();
            if (folder != null && BestGroup(split.Where(p => p.Length == 5 && Is(p[0], "runtimes") && Is(p[1], folder) && Is(p[2], "lib")), 3) is { } runtime)
                return runtime;
        }
        if (BestGroup(split.Where(p => p.Length == 3 && Is(p[0], "lib")), 1) is { } lib) return lib;
        if (BestGroup(split.Where(p => p.Length == 3 && Is(p[0], "ref")), 1) is { } reference) return reference;
        return [.. split.Where(p => p.Length == 2 && Is(p[0], "lib") && p[1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(p => string.Join('/', p).ToLowerInvariant())];
    }

    private static HashSet<string>? BestGroup(IEnumerable<string[]> files, int tfm)
    {
        List<string[]> list = [.. files];
        string? best = NuGetFrameworks.BestMatch(list.Where(p => p[^1] == "_._" || p[^1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[tfm]).Distinct(StringComparer.OrdinalIgnoreCase), NuGetFrameworks.ScriptFramework);
        if (best == null) return null;
        return [.. list.Where(p => p[tfm].Equals(best, StringComparison.OrdinalIgnoreCase)
                && (p[^1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || p[^1].EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
            .Select(p => string.Join('/', p).ToLowerInvariant())];
    }

    // A Fody weaver: weaver/<name>.Fody.dll since Fody 6, before that <framework>/<name>.Fody.dll with the best framework winning.
    private static string? FodyFolder(IReadOnlyList<string> entries)
    {
        var folders = entries.Select(e => e.Split('/')).Where(p => p.Length == 2 && p[1].EndsWith(".Fody.dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return folders.FirstOrDefault(f => f.Equals("weaver", StringComparison.OrdinalIgnoreCase)) ?? NuGetFrameworks.BestMatch(folders, NuGetFrameworks.ScriptFramework);
    }

    // analyzers/dotnet[/roslynX.Y]/, whose .dll files and those in its cs/ folder are used, taking the newest roslyn folder
    // the editor's compiler supports.
    private static string? AnalyzerFolder(IReadOnlyList<string> entries)
    {
        Version supported = typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetName().Version ?? new Version(4, 0);
        var candidates = new List<(Version Roslyn, string Folder)>();
        foreach (string[] p in entries.Select(e => e.Split('/')).Where(p => p.Length >= 3 && p[0].Equals("analyzers", StringComparison.OrdinalIgnoreCase)
            && p[1].Equals("dotnet", StringComparison.OrdinalIgnoreCase) && p[^1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            if (p.Length == 3 || p.Length == 4 && p[2].Equals("cs", StringComparison.OrdinalIgnoreCase))
                candidates.Add((new Version(0, 0), "analyzers/dotnet/"));
            else if ((p.Length == 4 || p.Length == 5 && p[3].Equals("cs", StringComparison.OrdinalIgnoreCase)) && p[2].StartsWith("roslyn", StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(p[2]["roslyn".Length..], out Version? v) && v <= supported)
                candidates.Add((v, $"analyzers/dotnet/{p[2].ToLowerInvariant()}/"));
        }
        return candidates.OrderByDescending(c => c.Roslyn).Select(c => c.Folder).FirstOrDefault();
    }

    private static string? BestContent(IReadOnlyList<string> entries)
    {
        var tfms = entries.Select(e => e.Split('/')).Where(p => p.Length >= 4 && p[0].Equals("contentFiles", StringComparison.OrdinalIgnoreCase)
                && (p[1].Equals("any", StringComparison.OrdinalIgnoreCase) || p[1].Equals("cs", StringComparison.OrdinalIgnoreCase)))
            .Select(p => (Lang: p[1], Tfm: p[2])).Distinct().ToList();
        if (tfms.Count == 0) return null;
        string? best = NuGetFrameworks.BestMatch(tfms.Select(t => t.Tfm).Where(t => !t.Equals("any", StringComparison.OrdinalIgnoreCase)), NuGetFrameworks.ScriptFramework);
        string tfm = best ?? "any";
        string lang = tfms.Any(t => t.Tfm.Equals(tfm, StringComparison.OrdinalIgnoreCase) && t.Lang.Equals("cs", StringComparison.OrdinalIgnoreCase)) ? "cs" : "any";
        return $"contentfiles/{lang.ToLowerInvariant()}/{tfm.ToLowerInvariant()}/";
    }

    public PackageDescriptor ReadManifest(string stagedFolder, ResolvedPackage package)
    {
        string nuspecPath = Path.Combine(stagedFolder, ".nuspec");
        if (!File.Exists(nuspecPath)) throw new PackageException($"{package.Spec} has no .nuspec, so it is not a NuGet package.");

        DropProvidedAssemblies(stagedFolder);

        var nuspec = new NuspecReader(nuspecPath);
        string Field(string name) => nuspec.GetMetadataValue(name).Trim();
        string id = IdOf(package.Spec);
        string version = package.Resolved;

        var dependencies = new SortedDictionary<string, PackageDependency>(StringComparer.OrdinalIgnoreCase);
        foreach ((string depId, string depVersion, string depRange) in NuGetClient.ReadDependencies(nuspec, NuGetFrameworks.ScriptFramework))
        {
            if (IsProvidedByEditor(depId, null, depRange)) continue;
            dependencies[depId.ToLowerInvariant()] = new PackageDependency("nuget:" + depId.ToLowerInvariant(), NuGetClient.NormalizeVersion(depVersion), depRange);
        }

        string title = Field("title") is { Length: > 0 } t ? t : Field("id") is { Length: > 0 } nid ? nid : id;
        var descriptor = new PackageDescriptor
        {
            Name = id,
            DisplayName = title,
            Version = version,
            Description = Field("description"),
            Author = Field("authors"),
            License = Field("license"),
            DocumentationUrl = Field("projectUrl"),
            Dependencies = dependencies,
        };
        string packageJson = Path.Combine(stagedFolder, PackageDescriptor.FileName);
        if (!File.Exists(packageJson)) File.WriteAllText(packageJson, descriptor.ToJson());

        return descriptor;
    }

    private static void DropProvidedAssemblies(string folder)
    {
        string plugins = Path.Combine(folder, "Plugins");
        if (!Directory.Exists(plugins)) return;
        foreach (string dll in Directory.EnumerateFiles(plugins, "*.dll", SearchOption.TopDirectoryOnly))
        {
            Version? have, mine;
            try { mine = AssemblyName.GetAssemblyName(dll).Version; }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException) { continue; }
            have = ProvidedVersion(Path.GetFileNameWithoutExtension(dll));
            if (have == null || mine == null || have < mine) continue;
            File.Delete(dll);
            string xml = Path.ChangeExtension(dll, ".xml");
            if (File.Exists(xml)) File.Delete(xml);
        }
    }
}
