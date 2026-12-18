// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;

using Prowl.Editor.Packages;

const string Usage = """
    prowl-pkg verify [--strict] [--compile <file listing references> [--generators <file listing generators>] [--editor] [--emit <dir> [--optimize]] [--cache <dir>]] [--configuration <name>] [<package>...]
    prowl-pkg pack <package> --out <dir>
    prowl-pkg bundle --out <dir> [--configuration <name>] [--require-released] [--assemblies <dir from verify --emit>]
    prowl-pkg runtime-bundle --out <dir> [--require-released]
    prowl-pkg add-dependencies <Prowl.Runtime.nupkg>
    prowl-pkg weave <assembly> --references <file listing references> [--unit <folder>] [--editor]
    prowl-pkg version <package>
    prowl-pkg list
    prowl-pkg engine
    prowl-pkg clear-hotfixes
    prowl-pkg index --rebuild --out <file> [--repository owner/name]
    All take --repo <path>; the default is found from the working directory.
    """;

var options = new Dictionary<string, string>();
var flags = new HashSet<string>();
var words = new List<string>();
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is "--out" or "--repo" or "--repository" or "--compile" or "--generators" or "--emit" or "--cache" or "--assemblies" or "--configuration" or "--references" or "--unit") options[args[i]] = args[++i];
    else if (args[i].StartsWith("--", StringComparison.Ordinal)) flags.Add(args[i]);
    else words.Add(args[i]);
}

if (options.TryGetValue("--configuration", out string? configuration)) PackageLibraries.Configuration = configuration;

try
{
    var repo = new PackageRepo(options.GetValueOrDefault("--repo") ?? FindRoot());
    string[] names = [.. words.Skip(1)];
    switch (words.FirstOrDefault())
    {
        case "verify":
            List<string> errors = Verifier.Verify(repo, flags.Contains("--strict"), names.Length > 0 ? names : null);
            if (options.TryGetValue("--compile", out string? references))
            {
                // A mismatch already found could stop the libraries from building.
                string[] engine = File.ReadAllLines(references);
                var known = engine.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                string[] libraries = errors.Count > 0 ? [] : [.. PackageLibraries.Build(repo)?.Assemblies().Where(l => !known.Contains(Path.GetFileName(l))) ?? []];
                string[] generators = options.TryGetValue("--generators", out string? listed) ? File.ReadAllLines(listed) : [];
                errors.AddRange(CompileCheck.Run(repo, [.. engine, .. libraries], generators, flags.Contains("--editor"),
                    options.GetValueOrDefault("--emit"), flags.Contains("--optimize"), options.GetValueOrDefault("--cache")));
            }
            foreach (string error in errors) Console.Error.WriteLine(error.Contains("): error ") ? error : $"error: {error}");
            return errors.Count == 0 ? 0 : 1;

        case "pack":
            RepoPackage package = repo.Packages().First(p => p.Info.Name == names[0]);
            PackedPackage packed = Packer.Pack(package, libraries: PackageLibraries.Build(repo));
            string zip = Path.Combine(options["--out"], $"{package.Info.Name}-{package.Info.Version}.zip");
            Directory.CreateDirectory(options["--out"]);
            File.WriteAllBytes(zip, packed.Archive);
            Console.WriteLine($"{zip} {packed.ArchiveHash}");
            return 0;

        case "weave":
            List<string> weaveErrors = PackageWeaving.WeaveFile(repo, names[0], File.ReadAllLines(options["--references"]),
                options.GetValueOrDefault("--unit") ?? repo.Root, flags.Contains("--editor"));
            foreach (string error in weaveErrors) Console.Error.WriteLine($"error: {error}");
            return weaveErrors.Count == 0 ? 0 : 1;

        case "version":
            Console.WriteLine(repo.Packages().First(p => p.Info.Name == names[0]).Info.Version);
            return 0;

        case "engine":
            Console.WriteLine(repo.EngineVersion());
            return 0;

        case "list":
            foreach (RepoPackage listed in repo.Packages()) Console.WriteLine(listed.Info.Name);
            return 0;

        case "clear-hotfixes":
            foreach (string name in repo.ClearHotfixes()) Console.WriteLine(name);
            return 0;

        case "bundle":
            PackageLibraries.Build(repo);
            BundleIndex bundle = Bundler.Bundle(repo, options["--out"], flags.Contains("--require-released"), assemblies: options.GetValueOrDefault("--assemblies"));
            Console.WriteLine($"Bundled {bundle.Packages.Count} packages into {options["--out"]}");
            return 0;

        case "runtime-bundle":
            PackageLibraries.Build(repo);
            Bundler.RuntimeBundle(repo, options["--out"], flags.Contains("--require-released"));
            return 0;

        case "add-dependencies":
            Bundler.AddDependencies(repo, names[0]);
            return 0;

        case "index" when flags.Contains("--rebuild"):
            ReleaseIndex index = await RebuildAsync(repo, options.GetValueOrDefault("--repository") ?? "ProwlEngine/Prowl");
            File.WriteAllText(options["--out"], IndexJson.Write(index));
            return 0;

        default:
            Console.Error.WriteLine(Usage);
            return 2;
    }
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or KeyNotFoundException or HttpRequestException or System.Text.Json.JsonException)
{
    Console.Error.WriteLine($"error: {ex.Message}");
    return 1;
}

static string FindRoot()
{
    for (var folder = new DirectoryInfo(Directory.GetCurrentDirectory()); folder != null; folder = folder.Parent)
        if (File.Exists(Path.Combine(folder.FullName, PackageRepo.FolderName, "defaults.json")))
            return folder.FullName;
    throw new InvalidOperationException("No Packages/defaults.json here or above. Pass --repo.");
}

// Every tag whose release carries the package's zip. A tag without one is a release that has not finished.
static async Task<ReleaseIndex> RebuildAsync(PackageRepo repo, string repository)
{
    var index = new ReleaseIndex();
    using var http = new HttpClient();
    string[] tags = (repo.Git("tag", "--list", "pkg/*") ?? throw new InvalidOperationException("git tag failed."))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (string tag in tags)
    {
        string[] parts = tag.Split('/');
        if (parts.Length != 3) continue;
        (string name, string version) = (parts[1], parts[2]);

        string? manifest = (repo.Git("ls-tree", "-r", "--name-only", tag, "--", PackageRepo.FolderName) ?? "")
            .Split('\n').FirstOrDefault(f => f.EndsWith($"/{name}/package.json", StringComparison.Ordinal));
        if (manifest == null) continue;
        PackageInfo info = PackageInfo.Parse(repo.Git("show", $"{tag}:{manifest}")!, repo.EngineVersion(tag));

        string releases = $"https://github.com/{repository}/releases";
        using HttpResponseMessage response = await http.GetAsync($"{releases}/download/{Uri.EscapeDataString(tag)}/{name}-{version}.zip");
        if (response.StatusCode == HttpStatusCode.NotFound) continue;
        response.EnsureSuccessStatusCode();

        if (!index.Packages.TryGetValue(name, out List<ReleaseEntry>? entries)) index.Packages[name] = entries = [];
        entries.Add(new ReleaseEntry
        {
            Version = version,
            Engine = info.Engine,
            Commit = repo.Commit(tag)!,
            Path = manifest[..^"/package.json".Length],
            ArchiveHash = Packer.Hash(await response.Content.ReadAsByteArrayAsync()),
            Notes = $"{releases}/tag/{tag}",
        });
    }
    return index;
}
