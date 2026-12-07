// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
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

using NuGet.Versioning;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// A NuGet package, downloaded as a .nupkg and written out as a Prowl package: managed assemblies under Plugins/,
/// analyzers under Analyzers/, content files under Content/, and a package.json made from the nuspec. No restore.
/// </summary>
public sealed class NuGetSource(NuGetClient? client = null) : IPackageSource, IReleaseBrowser, IPackageCatalog
{
    // Feeds in the order they are asked. The first one that has a package supplies it, so a private feed listed
    // before nuget.org keeps a public package of the same id from taking its place.
    private IReadOnlyList<NuGetClient> _clients = client != null ? [client] : [];
    private IReadOnlyList<NuGetClient> Clients => _clients.Count > 0 ? _clients : _clients = [new NuGetClient()];

    internal IReadOnlyList<string> FeedHosts => [.. Clients.Select(c => c.Host)];

    public string CacheScope => string.Join('\n', Clients.Select(c => c.ServiceIndex));

    /// <summary>Reads packages from these feeds, in this order.</summary>
    internal void UseFeeds(IReadOnlyList<NuGetClient> clients) => _clients = clients;

    // The first feed that has the id at all, at any version, owns it: a later feed never supplies that id, so a public
    // package cannot stand in for a private one whose only versions are pre-releases or unlisted.
    private async Task<(NuGetClient Feed, IReadOnlyList<string> Versions)?> OwnerAsync(string id, CancellationToken cancel)
    {
        foreach (NuGetClient feed in Clients)
            if (await feed.GetVersionsAsync(id, cancel).ConfigureAwait(false) is { Count: > 0 } versions) return (feed, versions);
        return null;
    }

    /// <summary>The runtimes whose runtimes/&lt;rid&gt;/lib assemblies suit the editor, most specific first.</summary>
    internal static readonly string[] HostRuntimes = HostRuntimeChain();

    private static string[] HostRuntimeChain()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return os == "win" ? [os + "-" + arch, os] : [os + "-" + arch, os, "unix"];
    }

    /// <summary>
    /// The version of an assembly the shared .NET framework provides under a simple name, or null. The editor's own
    /// app-local libraries do not count, as packages may need another version of them. Replaceable for tests.
    /// </summary>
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

    // A dependency whose assembly the framework already has at that version or newer. Old packages list the framework's own
    // assemblies (System.IO, System.Globalization) this way, and installing them would only add empty packages.
    private static bool IsProvidedByEditor(string id, string range)
        => VersionRange.TryParse(range, out VersionRange? wanted) && ProvidedVersion(id) is { } have
            && (!wanted.HasLowerBound || (wanted.IsMinInclusive ? have >= wanted.MinVersion.Version : have > wanted.MinVersion.Version));

    public string Scheme => "nuget";

    // 2: weaver commands and the tools they run are kept (see WriteWeavers).
    public int ConverterVersion => 2;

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

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        string normalized = Normalize(spec);
        string id = IdOf(normalized);
        (NuGetClient feed, IReadOnlyList<string> known) = await OwnerAsync(id, cancel) ?? throw new PackageException($"NuGet has no package {id}.");
        string version;
        if (string.IsNullOrWhiteSpace(pin))
            version = await feed.GetLatestListedAsync(id, includePreRelease: false, cancel)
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

        IReadOnlyList<NuGetClient.NuGetRelease> releases = await feed.GetReleasesAsync(id, cancel);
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
            if ((releases = await feed.GetReleasesAsync(id, cancel)).Count > 0) break;
        return [.. releases
            .OrderByDescending(r => PackageVersion.ParseOrNull(r.Version))
            .Select(r => new ReleaseInfo(r.Version, r.Version, "", r.Published, PackageVersion.ParseOrNull(r.Version)?.IsPreRelease ?? r.Version.Contains('-'), IsTag: false, r.Listed, r.Vulnerabilities))];
    }

    public async Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var found = new List<NuGetSearchResult>();
        foreach (NuGetClient feed in Clients)
            foreach (NuGetSearchResult result in await feed.SearchAsync(query, includePreRelease, take, cancel, skip))
                if (seen.Add(result.Id)) found.Add(result);
        return [.. found.Select(r => new CatalogEntry("nuget:" + r.Id.ToLowerInvariant(), r.Id, r.Description, r.Version, r.Authors, r.TotalDownloads, r.IconUrl.Length > 0 ? r.IconUrl : null))];
    }

    public async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string id = IdOf(package.Spec);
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
        if (x.IsFloating || y.IsFloating) return x.IsFloating ? a : b;

        VersionRange both = VersionRange.CommonSubSet([x, y]);
        if (both.HasLowerAndUpperBounds && (both.MinVersion > both.MaxVersion || both.MinVersion == both.MaxVersion && !(both.IsMinInclusive && both.IsMaxInclusive)))
            return null;
        foreach ((string text, VersionRange range) in new[] { (a, x), (b, y) })
            if (PackageVersion.TryParse(text, out _) && both.IsMinInclusive && both.MinVersion == range.MinVersion) return text;
        return both.Equals(x) ? a : both.Equals(y) ? b : both.ToNormalizedString();
    }

    public bool Satisfies(string resolved, string range)
        => !VersionRange.TryParse(range, out VersionRange? parsed)
            || !NuGetVersion.TryParse(resolved, out NuGetVersion? version)
            || Satisfies(parsed, version);

    private static bool Satisfies(VersionRange range, NuGetVersion version)
        => range.Satisfies(version) && (!range.IsFloating || range.Float.Satisfies(version));

    public string? MapEntry(ResolvedPackage package, string entryPath) => throw new InvalidOperationException("NuGet maps whole archives.");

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
                bool wanted = stem.StartsWith("readme") || stem.StartsWith("license") || stem.StartsWith("notice");
                return wanted && !named.Values.Contains(name, StringComparer.OrdinalIgnoreCase) ? name : null;
            }

            if (assemblies.Contains(lower)) return "Plugins/" + name;

            if (fody != null && parts.Length == 2 && parts[0].Equals(fody, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return ".tools/fody/" + name;

            if (analyzers != null && lower.StartsWith(analyzers, StringComparison.Ordinal) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                && lower[analyzers.Length..] is var rest && (!rest.Contains('/') || rest.StartsWith("cs/", StringComparison.Ordinal) && rest.LastIndexOf('/') == 2))
                return "Analyzers/" + name;

            if (parts.Length >= 4 && parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("native", StringComparison.OrdinalIgnoreCase)
                && NativeRuntime(parts[1]) is { } rid)
            {
                string tail = string.Join('/', parts[3..]);
                // win7-x64 and the like stand in for win-x64 only where the package has no win-x64 file of that name.
                if (!rid.Equals(parts[1], StringComparison.OrdinalIgnoreCase) && present.Contains($"runtimes/{rid}/native/{tail}".ToLowerInvariant())) return null;
                return $"Plugins/runtimes/{rid}/native/{tail}";
            }

            if (content != null && lower.StartsWith(content, StringComparison.Ordinal))
                return "Content/" + path[content.Length..];

            if (parts[0].Equals("tools", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
                return ".tools/" + string.Join('/', parts[1..]);

            if (parts[0].StartsWith("build", StringComparison.OrdinalIgnoreCase) && (name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)))
                return ".build/" + path;

            return null;
        };
    }

    /// <summary>
    /// A native runtime folder name as Prowl files it (win7-x64 and win10-x64 are win-x64, osx.10.12-x64 is osx-x64), or
    /// null for a runtime it does not ship to.
    /// </summary>
    internal static string? NativeRuntime(string rid)
    {
        string[] parts = rid.ToLowerInvariant().Split('-');
        if (parts.Length > 2) return null;
        string os = parts[0].Split('.')[0].TrimEnd("0123456789".ToCharArray());
        if (os is not ("win" or "linux" or "osx")) return null;
        if (parts.Length == 1) return os;
        return parts[1] is "x64" or "arm64" ? os + "-" + parts[1] : null;
    }

    // The icon is kept hidden, so it is read by the Package Manager and never imported as a texture.
    private static string IconName(string file) => ".icon" + Path.GetExtension(file).ToLowerInvariant();

    // The icon, readme and license files the nuspec names, wherever they sit in the archive, keyed by lowercase decoded path.
    private static Dictionary<string, string> NuspecFiles(IReadOnlyList<string> raw, IReadOnlyList<string> decoded, Func<string, string?> readText)
    {
        var named = new Dictionary<string, string>();
        string? nuspecPath = raw.FirstOrDefault(e => e.IndexOf('/') < 0 && e.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspecPath == null || readText(nuspecPath) is not { } text) return named;

        XDocument nuspec;
        try { nuspec = XDocument.Parse(text); }
        catch (System.Xml.XmlException) { return named; }

        void Name(string element, Func<string, string> target, string? type = null)
        {
            XElement? e = nuspec.Descendants().FirstOrDefault(x => x.Name.LocalName == element && (type == null || (string?)x.Attribute("type") == type));
            string path = e?.Value.Trim().Replace('\\', '/').TrimStart('/') ?? "";
            string? entry = path.Length == 0 ? null : decoded.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry != null && target(entry) is var name && !IsReserved(name)) named[entry.ToLowerInvariant()] = name;
        }

        // Files the package manager writes or reads at the root, which a named file must not replace.
        static bool IsReserved(string name)
            => name is ".nuspec" or ".gitignore" || name.Equals(FolderLock.FileName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(PackageDescriptor.FileName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(PackageWeavers.FileName, StringComparison.OrdinalIgnoreCase);

        Name("icon", IconName);
        Name("readme", p => Path.GetFileName(p));
        Name("license", p => Path.GetFileName(p), "file");
        return named;
    }

    // The lowercase paths that go to Plugins/, chosen as NuGet does: runtimes/<rid>/lib for the editor's runtime, else lib/,
    // else ref/, else loose lib/*.dll. A best folder holding only _._ is a match that installs nothing.
    private static HashSet<string> ManagedAssemblies(IReadOnlyList<string> entries)
    {
        string[][] split = [.. entries.Select(e => e.Split('/'))];
        static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

        foreach (string rid in HostRuntimes)
            if (BestGroup(split.Where(p => p.Length == 5 && Is(p[0], "runtimes") && NativeRuntime(p[1]) == rid && Is(p[2], "lib")), 3) is { } runtime)
                return runtime;
        if (BestGroup(split.Where(p => p.Length == 3 && Is(p[0], "lib")), 1) is { } lib) return lib;
        if (BestGroup(split.Where(p => p.Length == 3 && Is(p[0], "ref")), 1) is { } reference) return reference;
        return [.. split.Where(p => p.Length == 2 && Is(p[0], "lib") && p[1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Select(p => string.Join('/', p).ToLowerInvariant())];
    }

    // The .dll and .xml files of the framework folder (at index tfm) that suits the editor best, or null when none does.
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

    // contentFiles/<lang>/<tfm>/..., for any language or c#, and a framework folder that suits or is "any".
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

    public PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package)
    {
        string nuspecPath = Path.Combine(stagedFolder, ".nuspec");
        if (!File.Exists(nuspecPath)) throw new PackageException($"{package.Spec} has no .nuspec, so it is not a NuGet package.");

        WriteWeavers(stagedFolder, package);
        DropProvidedAssemblies(stagedFolder);

        XDocument nuspec = XDocument.Load(nuspecPath);
        string Field(string name) => nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? "";
        string id = IdOf(package.Spec);
        string version = package.Resolved;

        var dependencies = new SortedDictionary<string, PackageDependency>(StringComparer.OrdinalIgnoreCase);
        foreach ((string depId, string depVersion, string depRange) in NuGetClient.ReadDependencies(nuspec, NuGetFrameworks.ScriptFramework, out _))
        {
            // Fody only runs weavers through MSBuild, and Prowl.Weaver stands in for it, so its package is never installed.
            if (IsProvidedByEditor(depId, depRange) || depId.Equals("Fody", StringComparison.OrdinalIgnoreCase)) continue;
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

        return new PackageMetadata(descriptor.Name, descriptor.Version, descriptor.DisplayName, descriptor.Description, descriptor.Author,
            descriptor.License, descriptor.DocumentationUrl, descriptor.Keywords, dependencies);
    }

    // Default weaver commands for a package that ships none (see PackageWeavers). The signals are a Fody weaver DLL and a build
    // target that only runs a tool on the built assembly. Other targets and tasks cannot run here, so they are dropped with a
    // warning, and the user can add a command for the package to manifest.json.
    private static void WriteWeavers(string folder, ResolvedPackage package)
    {
        var commands = new List<object>();
        string fody = Path.Combine(folder, ".tools", "fody");
        if (Directory.Exists(fody))
            foreach (string dll in Directory.EnumerateFiles(fody, "*.Fody.dll").Order(StringComparer.Ordinal))
                commands.Add(new { name = Path.GetFileNameWithoutExtension(dll), run = new[] { "dotnet", "{tools}/Prowl.Weaver.dll", "{assembly}", "{package}/.tools/fody/" + Path.GetFileName(dll) } });

        string build = Path.Combine(folder, ".build");
        if (Directory.Exists(build))
        {
            var tools = new SortedSet<string>(StringComparer.Ordinal);
            foreach (string file in Directory.EnumerateFiles(build, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                if (!TryReadTools(file, Path.Combine(folder, Path.GetRelativePath(build, Path.GetDirectoryName(file)!)), folder, tools))
                    Runtime.Debug.LogWarning($"[Packages] {IdOf(package.Spec)} has MSBuild targets or tasks that Prowl cannot run. To run a command on the compiled assembly instead, add a \"weavers\" entry for it to Packages/manifest.json.");
            Directory.Delete(build, recursive: true);
            foreach (string tool in tools)
                commands.Add(new { name = Path.GetFileNameWithoutExtension(tool), run = new[] { "dotnet", "{package}/" + tool, "{assembly}" } });
        }

        if (commands.Count > 0 && !File.Exists(Path.Combine(folder, PackageWeavers.FileName)))
            File.WriteAllText(Path.Combine(folder, PackageWeavers.FileName), System.Text.Json.JsonSerializer.Serialize(new { weavers = commands }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    // True for a file with no targets, or whose targets only run `dotnet "<tool>.dll" "$(TargetPath)"` (and print messages);
    // the tools go in <tools>. Conditions are not evaluated, so an opt-out property in the file has no effect.
    private static bool TryReadTools(string file, string fileFolder, string folder, SortedSet<string> tools)
    {
        XDocument doc;
        try { doc = XDocument.Load(file); }
        catch (System.Xml.XmlException) { return false; }
        if (doc.Descendants().Any(e => e.Name.LocalName == "UsingTask")) return false;

        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSBuildThisFileDirectory"] = Path.GetFullPath(fileFolder) + "/",
        };
        string Expand(string text)
        {
            for (int i = 0; i < 8; i++)
                text = System.Text.RegularExpressions.Regex.Replace(text, @"\$\((\w+)\)", m => properties.TryGetValue(m.Groups[1].Value, out string? v) ? v : m.Value);
            return text;
        }
        foreach (XElement property in doc.Descendants().Where(e => e.Parent?.Name.LocalName == "PropertyGroup"))
            properties[property.Name.LocalName] = Expand(property.Value.Trim());

        bool any = false;
        foreach (XElement target in doc.Descendants().Where(e => e.Name.LocalName == "Target"))
            foreach (XElement task in target.Elements())
            {
                if (task.Name.LocalName == "Message") continue;
                System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(
                    task.Name.LocalName == "Exec" ? Expand((string?)task.Attribute("Command") ?? "") : "", "^dotnet\\s+\"([^\"]+)\"\\s+\"\\$\\(TargetPath\\)\"$");
                if (!m.Success) return false;

                string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
                string relative = Path.GetRelativePath(root, Path.GetFullPath(m.Groups[1].Value.Replace('\\', '/'))).Replace('\\', '/');
                if (relative.StartsWith("tools/")) relative = "." + relative;
                if (relative.StartsWith("..") || !File.Exists(Path.Combine(folder, relative))) return false;
                tools.Add(relative);
                any = true;
            }
        return any || !doc.Descendants().Any(e => e.Name.LocalName == "Target");
    }

    // An assembly the editor already has at the same or a newer version must not load a second time.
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
