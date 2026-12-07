// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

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

    private async Task<NuGetClient?> FeedWithAsync(string id, CancellationToken cancel)
    {
        foreach (NuGetClient feed in Clients)
            if ((await feed.GetVersionsAsync(id, cancel).ConfigureAwait(false)).Count > 0) return feed;
        return null;
    }

    // The first feed whose answer is not empty. A feed that fails is an error, not a reason to ask the next one.
    private async Task<T?> FirstAsync<T>(Func<NuGetClient, Task<T?>> ask) where T : class
    {
        foreach (NuGetClient feed in Clients)
            if (await ask(feed).ConfigureAwait(false) is { } found) return found;
        return null;
    }

    /// <summary>The platforms Prowl builds natives for. A native library for another runtime is dropped.</summary>
    internal static readonly string[] NativeRuntimes = ["win-x64", "linux-x64", "osx-x64"];

    /// <summary>
    /// The newest assembly version the editor already has under a simple name, loaded or in the framework and editor
    /// folders it can load from, or null. Replaceable for tests.
    /// </summary>
    internal static Func<string, Version?> ProvidedVersion { get; set; } = name =>
    {
        // Only the editor's own load context: package plugins loaded for scripts are not the editor's.
        Version? loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(a) == System.Runtime.Loader.AssemblyLoadContext.Default)
            .Select(a => a.GetName())
            .Where(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Version).OrderByDescending(v => v).FirstOrDefault();
        if (loaded != null) return loaded;
        try { return s_trusted.Value.TryGetValue(name, out string? path) ? AssemblyName.GetAssemblyName(path).Version : null; }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException) { return null; }
    };

    private static readonly Lazy<Dictionary<string, string>> s_trusted = new(() =>
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            map.TryAdd(Path.GetFileNameWithoutExtension(path), path);
        return map;
    });

    // A dependency whose assembly the editor already has at that version or newer. Old packages list the framework's own
    // assemblies (System.IO, System.Globalization) this way, and installing them would only add empty packages.
    private static bool IsProvidedByEditor(string id, string range)
        => NuGet.Versioning.VersionRange.TryParse(range, out NuGet.Versioning.VersionRange? wanted) && ProvidedVersion(id) is { } have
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
        IReadOnlyList<string> versions = await FirstAsync(async feed => NonEmpty(await feed.GetVersionsAsync(id, cancel))) ?? [];
        return [.. PackageVersion.NewestFirst(versions)];
    }

    private static IReadOnlyList<T>? NonEmpty<T>(IReadOnlyList<T> list) => list.Count > 0 ? list : null;

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        string normalized = Normalize(spec);
        string id = IdOf(normalized);
        string version;
        if (string.IsNullOrWhiteSpace(pin))
        {
            // The feed that has the id at all answers for it, so a public package never stands in for a private one.
            NuGetClient owner = await FeedWithAsync(id, cancel) ?? throw new PackageException($"NuGet has no package {id}.");
            version = await owner.GetLatestListedAsync(id, includePreRelease: false, cancel)
                ?? throw new PackageException($"NuGet has no listed version of {id}. Ask for one by number.");
        }
        else
        {
            version = pin.Trim();
            IReadOnlyList<string>? known = await FirstAsync(async feed => NonEmpty(await feed.GetVersionsAsync(id, cancel)));
            if (known == null) throw new PackageException($"NuGet has no package {id}.");
            if (!PackageVersion.TryParse(version, out _) && NuGet.Versioning.VersionRange.TryParse(version, out NuGet.Versioning.VersionRange? range))
                version = await LowestInRangeAsync(id, range, known, cancel) ?? throw new PackageException($"NuGet has no {id} in {version}.");
            if (!known.Any(v => NuGetClient.NormalizeVersion(v) == NuGetClient.NormalizeVersion(version)))
                throw new PackageException($"NuGet has no {id} {version}.");
        }
        version = NuGetClient.NormalizeVersion(version);
        return new ResolvedPackage(Scheme, normalized, version, version);
    }

    // The lowest version a range allows, as NuGet restores it: pre-releases only when the range names one, and
    // versions the author unlisted only when nothing listed fits.
    private async Task<string?> LowestInRangeAsync(string id, NuGet.Versioning.VersionRange range, IReadOnlyList<string> known, CancellationToken cancel)
    {
        bool preRelease = range.MinVersion?.IsPrerelease == true || range.MaxVersion?.IsPrerelease == true;
        List<NuGet.Versioning.NuGetVersion> fits = [.. known
            .Select(v => NuGet.Versioning.NuGetVersion.TryParse(v, out NuGet.Versioning.NuGetVersion? parsed) ? parsed : null)
            .OfType<NuGet.Versioning.NuGetVersion>()
            .Where(v => range.Satisfies(v) && (preRelease || !v.IsPrerelease))
            .Order()];
        if (fits.Count == 0) return null;

        IReadOnlyList<NuGetClient.NuGetRelease> releases = await FirstAsync(async feed => NonEmpty(await feed.GetReleasesAsync(id, cancel))) ?? [];
        var unlisted = releases.Where(r => !r.Listed).Select(r => NuGetClient.NormalizeVersion(r.Version)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (fits.FirstOrDefault(v => !unlisted.Contains(NuGetClient.NormalizeVersion(v.ToNormalizedString()))) ?? fits[0]).ToNormalizedString();
    }

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel)
    {
        string id = IdOf(Normalize(spec));
        IReadOnlyList<NuGetClient.NuGetRelease> releases = await FirstAsync(async feed => NonEmpty(await feed.GetReleasesAsync(id, cancel))) ?? [];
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
        foreach (NuGetClient feed in Clients)
        {
            IReadOnlyList<string> versions = await feed.GetVersionsAsync(id, cancel);
            if (!versions.Any(v => NuGetClient.NormalizeVersion(v) == NuGetClient.NormalizeVersion(package.Resolved))) continue;
            await feed.DownloadPackageAsync(id, package.Resolved, archive, cancel);
            return;
        }
        throw new PackageException($"NuGet has no {id} {package.Resolved}.");
    }

    public string? Reconcile(string? a, string? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        bool aVersion = PackageVersion.TryParse(a, out PackageVersion x);
        bool bVersion = PackageVersion.TryParse(b, out PackageVersion y);
        // A range is checked against the result on its own, so an exact version or the first range stands in for it.
        return (aVersion, bVersion) switch
        {
            (true, true) => x >= y ? a : b,
            (false, true) => b,
            _ => a,
        };
    }

    public bool Satisfies(string resolved, string range)
        => !NuGet.Versioning.VersionRange.TryParse(range, out NuGet.Versioning.VersionRange? parsed)
            || !NuGet.Versioning.NuGetVersion.TryParse(resolved, out NuGet.Versioning.NuGetVersion? version)
            || parsed.Satisfies(version);

    public string? MapEntry(ResolvedPackage package, string entryPath) => throw new InvalidOperationException("NuGet maps whole archives.");

    public Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText)
    {
        Dictionary<string, string> named = NuspecFiles(entryPaths, readText);
        string? lib = BestFramework(entryPaths, "lib") ?? BestFramework(entryPaths, "ref");
        string libRoot = lib != null && entryPaths.Any(p => p.StartsWith("lib/" + lib + "/", StringComparison.OrdinalIgnoreCase)) ? "lib" : "ref";
        string? analyzers = AnalyzerFolder(entryPaths);
        string? content = BestContent(entryPaths);
        string? fody = FodyFolder(entryPaths);

        return path =>
        {
            string[] parts = path.Split('/');
            string name = parts[^1];
            string lower = path.ToLowerInvariant();

            if (named.TryGetValue(lower, out string? target)) return target;

            if (parts.Length == 1)
            {
                if (name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)) return ".nuspec";
                string stem = name.ToLowerInvariant();
                if (stem.StartsWith("icon")) return named.ContainsValue(".icon" + Path.GetExtension(name).ToLowerInvariant()) ? null : IconName(name);
                bool wanted = stem.StartsWith("readme") || stem.StartsWith("license") || stem.StartsWith("notice");
                return wanted && !named.Values.Contains(name, StringComparer.OrdinalIgnoreCase) ? name : null;
            }

            if (lib != null && parts.Length == 3 && parts[0].Equals(libRoot, StringComparison.OrdinalIgnoreCase) && parts[1].Equals(lib, StringComparison.OrdinalIgnoreCase)
                && (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
                return "Plugins/" + name;

            if (fody != null && parts.Length == 2 && parts[0].Equals(fody, StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return ".tools/fody/" + name;

            if (analyzers != null && lower.StartsWith(analyzers, StringComparison.Ordinal) && parts.Length == analyzers.Count(c => c == '/') + 1 && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return "Analyzers/" + name;

            if (parts.Length >= 4 && parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("native", StringComparison.OrdinalIgnoreCase)
                && NativeRuntimes.Contains(parts[1], StringComparer.OrdinalIgnoreCase))
                return "Plugins/runtimes/" + parts[1] + "/native/" + string.Join('/', parts[3..]);

            if (content != null && lower.StartsWith(content, StringComparison.Ordinal))
                return "Content/" + path[content.Length..];

            if (parts[0].Equals("tools", StringComparison.OrdinalIgnoreCase) && parts.Length > 1)
                return ".tools/" + string.Join('/', parts[1..]);

            if (parts[0].StartsWith("build", StringComparison.OrdinalIgnoreCase) && (name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)))
                return ".build/" + path;

            return null;
        };
    }

    // The icon is kept hidden, so it is read by the Package Manager and never imported as a texture.
    private static string IconName(string file) => ".icon" + Path.GetExtension(file).ToLowerInvariant();

    // The icon, readme and license files the nuspec names, wherever they sit in the archive, keyed by lowercase path.
    private static Dictionary<string, string> NuspecFiles(IReadOnlyList<string> entries, Func<string, string?> readText)
    {
        var named = new Dictionary<string, string>();
        string? nuspecPath = entries.FirstOrDefault(e => e.IndexOf('/') < 0 && e.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspecPath == null || readText(nuspecPath) is not { } text) return named;

        XDocument nuspec;
        try { nuspec = XDocument.Parse(text); }
        catch (System.Xml.XmlException) { return named; }

        void Name(string element, Func<string, string> target, string? type = null)
        {
            XElement? e = nuspec.Descendants().FirstOrDefault(x => x.Name.LocalName == element && (type == null || (string?)x.Attribute("type") == type));
            string path = e?.Value.Trim().Replace('\\', '/').TrimStart('/') ?? "";
            string? entry = path.Length == 0 ? null : entries.FirstOrDefault(p => p.Equals(path, StringComparison.OrdinalIgnoreCase));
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

    // The folder under lib/ (or ref/) that suits the editor's framework best, or null.
    private static string? BestFramework(IReadOnlyList<string> entries, string root)
    {
        var folders = entries.Select(e => e.Split('/')).Where(p => p.Length == 3 && p[0].Equals(root, StringComparison.OrdinalIgnoreCase) && p[2].EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[1]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return NuGetFrameworks.BestMatch(folders, NuGetFrameworks.ScriptFramework);
    }

    // Signal for a Fody weaver: <framework>/<name>.Fody.dll at the package root, with the best framework folder winning.
    private static string? FodyFolder(IReadOnlyList<string> entries)
    {
        var folders = entries.Select(e => e.Split('/')).Where(p => p.Length == 2 && p[1].EndsWith(".Fody.dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return NuGetFrameworks.BestMatch(folders, NuGetFrameworks.ScriptFramework);
    }

    // analyzers/dotnet[/roslynX.Y]/cs, using the newest roslyn folder the editor's compiler supports.
    private static string? AnalyzerFolder(IReadOnlyList<string> entries)
    {
        Version supported = typeof(Microsoft.CodeAnalysis.Compilation).Assembly.GetName().Version ?? new Version(4, 0);
        var candidates = new List<(Version Roslyn, string Folder)>();
        foreach (string[] p in entries.Select(e => e.Split('/')).Where(p => p.Length >= 4 && p[0].Equals("analyzers", StringComparison.OrdinalIgnoreCase) && p[^1].EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
        {
            if (p.Length == 4 && p[1].Equals("dotnet", StringComparison.OrdinalIgnoreCase) && p[2].Equals("cs", StringComparison.OrdinalIgnoreCase))
                candidates.Add((new Version(0, 0), "analyzers/dotnet/cs/"));
            else if (p.Length == 5 && p[2].StartsWith("roslyn", StringComparison.OrdinalIgnoreCase) && p[3].Equals("cs", StringComparison.OrdinalIgnoreCase)
                && Version.TryParse(p[2]["roslyn".Length..], out Version? v) && v <= supported)
                candidates.Add((v, $"analyzers/dotnet/{p[2].ToLowerInvariant()}/cs/"));
        }
        return candidates.OrderByDescending(c => c.Roslyn).Select(c => c.Folder.ToLowerInvariant()).FirstOrDefault();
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
