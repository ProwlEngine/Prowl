// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

/// <summary>A library a package's .build projects reference: a NuGet package's version, or a project in Anthology/.</summary>
public sealed record LibraryReference(string Id, string? Version, string? Project);

/// <summary>What a package ships for its libraries: assemblies it carries, and NuGet packages its users install.</summary>
public sealed class ResolvedLibraries
{
    /// <summary>Anthology libraries, which are not left to nuget.org: neither those carried nor those the engine ships.</summary>
    public HashSet<string> Projects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public SortedSet<string> Assemblies { get; } = new(StringComparer.Ordinal);
    /// <summary>The NuGet packages the carried assemblies need.</summary>
    public SortedDictionary<string, string> Packages { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The .nupkg files of every NuGet package needed, transitive ones included.</summary>
    public HashSet<string> Archives { get; } = [];
}

/// <summary>The NuGet libraries the packages depend on, built together away from the engine's own build.</summary>
public sealed class PackageLibraries
{
    private const string Name = "Prowl.Libraries", Framework = "net11.0";

    /// <summary>What the libraries are built as. Anything but Release shares the projects' own obj and bin with the engine's build.</summary>
    public static string Configuration { get; set; } = "Release";

    private readonly PackageRepo _repo;
    private readonly string _folder;
    private readonly string _configuration;
    private readonly JsonObject _targets, _libraries;
    private readonly string[] _packageFolders;
    private readonly Dictionary<string, HashSet<string>> _shipped = [];

    private PackageLibraries(PackageRepo repo, JsonObject assets)
    {
        _repo = repo;
        _folder = FolderOf(repo);
        _configuration = File.Exists(StampOf(_folder)) && File.ReadAllText(StampOf(_folder)).Trim() is { Length: > 0 } built ? built : "Release";
        _targets = assets["targets"]![Framework]!.AsObject();
        _libraries = assets["libraries"]!.AsObject();
        _packageFolders = [.. assets["packageFolders"]!.AsObject().Select(f => f.Key)];
    }

    private static string FolderOf(PackageRepo repo) => Path.Combine(repo.Root, "Build", "PackageShims", "libraries");

    private static string StampOf(string folder) => Path.Combine(folder, "built");

    private static string AssetsOf(string folder) => Path.Combine(folder, "obj", Name, "project.assets.json");

    /// <summary>Null when they have not been built, or no package has any.</summary>
    public static PackageLibraries? Load(PackageRepo repo)
        => AssetsOf(FolderOf(repo)) is var path && File.Exists(path) ? new(repo, JsonNode.Parse(File.ReadAllText(path))!.AsObject()) : null;

    /// <summary>The same, after building any that are out of date.</summary>
    public static PackageLibraries? Build(PackageRepo repo)
    {
        string folder = FolderOf(repo);
        LibraryReference[] references = [.. repo.Packages().SelectMany(References).Distinct()];
        if (references.Length == 0)
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            return null;
        }

        string project = new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup",
                new XElement("TargetFramework", Framework),
                new XElement("EnableDefaultItems", "false"),
                new XElement("CopyLocalLockFileAssemblies", "true")),
            new XElement("ItemGroup", references.Select(r => r.Project != null
                ? new XElement("ProjectReference", new XAttribute("Include", r.Project))
                : new XElement("PackageReference", new XAttribute("Include", r.Id), new XAttribute("Version", r.Version ?? ""))))).ToString();

        string file = Path.Combine(folder, Name + ".csproj"), stamp = StampOf(folder);
        bool current = File.Exists(stamp) && File.Exists(file) && File.ReadAllText(file) == project && File.ReadAllText(stamp) == Configuration
            && Newest(repo.Root, [.. references.Where(r => r.Project != null).Select(r => r.Project!)]) < File.GetLastWriteTimeUtc(stamp);
        if (!current)
        {
            // Restore only reads project files, so it has nothing to do while none of them changed since the last build.
            // Release restores to its own obj folders, so changing configuration needs one too.
            bool restore = !File.Exists(stamp) || File.ReadAllText(stamp) != Configuration || !File.Exists(AssetsOf(folder)) || !File.Exists(file) || File.ReadAllText(file) != project
                || Newest(repo.Root, [.. references.Where(r => r.Project != null).Select(r => r.Project!)], IsProjectFile) >= File.GetLastWriteTimeUtc(stamp);
            Directory.CreateDirectory(folder);
            File.WriteAllText(file, project);
            // Keeps this project's own output here whatever the configuration, and out of the repository's props.
            File.WriteAllText(Path.Combine(folder, "Directory.Build.props"), "<Project><PropertyGroup><ArtifactsPath>$(MSBuildThisFileDirectory)</ArtifactsPath></PropertyGroup></Project>");
            DateTime started = DateTime.UtcNow;
            Run(repo.Root, file, folder, restore);
            File.WriteAllText(stamp, Configuration);
            File.SetLastWriteTimeUtc(stamp, started);
        }
        return Load(repo);
    }

    // Release has its own ArtifactsPath, and the flags that make its assemblies the same on every machine.
    // Anything else builds where the engine's build already has, so there is little left to do.
    private static void Run(string root, string project, string folder, bool restore)
    {
        List<string> args = ["build", project, "-c", Configuration, "-v", "q", "-nologo", "-clp:ErrorsOnly", "-nodeReuse:false", "-p:QuillSkipShaderGen=true"];
        if (!restore) args.Add("--no-restore");
        if (Configuration == "Release")
            args.AddRange([$"-p:ArtifactsPath={folder}", $"-p:ProwlTargetFrameworks={Framework}", $"-p:ProwlTargetFrameworksCompat={Framework}",
                "-p:PackOnBuild=false", "-p:DebugType=none", "-p:EnableSourceLink=false", "-p:EmbedUntrackedSources=false", "-p:EmbedAllSources=false", "-p:IncludeSourceRevisionInInformationalVersion=false",
                $"-p:PathMap={root}=/_"]);
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = root, RedirectStandardOutput = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"The packages' NuGet libraries did not build.\n{output}");
    }

    // Only what MSBuild would rebuild from: the referenced projects' folders and the build files above them.
    private static bool IsProjectFile(string file)
        => Path.GetExtension(file) is ".csproj" or ".props" or ".targets" or ".json" or ".config";

    private static DateTime Newest(string root, IEnumerable<string> projects, Func<string, bool>? only = null)
    {
        var closure = new HashSet<string>(StringComparer.Ordinal);
        foreach (string project in projects) Add(project);
        string[] folders = [.. closure.Select(p => Path.GetDirectoryName(p)!)];
        folders = [.. folders.Where(f => !folders.Any(o => o.Length < f.Length && f.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.Ordinal)))];

        var times = new List<DateTime> { default };
        foreach (string folder in folders)
        {
            for (string? up = folder; up != null && up.StartsWith(root, StringComparison.Ordinal); up = Path.GetDirectoryName(up))
                foreach (string build in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
                    if (File.Exists(Path.Combine(up, build))) times.Add(File.GetLastWriteTimeUtc(Path.Combine(up, build)));
            times.Add(Newest(new DirectoryInfo(folder), only));
        }
        return times.Max();

        void Add(string project)
        {
            if (!File.Exists(project) || !closure.Add(project)) return;
            foreach (XElement reference in XDocument.Load(project).Descendants("ProjectReference"))
            {
                string include = ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/');
                if (!include.Contains("$(")) Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, include)));
            }
        }
    }

    private static DateTime Newest(DirectoryInfo folder, Func<string, bool>? only)
        => !folder.Exists ? default : folder.EnumerateFileSystemInfos()
            .Where(e => e.Name is not ("bin" or "obj") && !e.Name.StartsWith('.') && !e.Name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .Where(e => e is DirectoryInfo || only == null || only(e.FullName))
            .Select(e => e is DirectoryInfo child ? Newest(child, only) : e.LastWriteTimeUtc)
            .Append(default).Max();

    /// <summary>What a package's .build projects reference, other packages aside.</summary>
    public static IEnumerable<LibraryReference> References(RepoPackage package)
    {
        string folder = Path.Combine(package.Folder, ".build");
        if (!Directory.Exists(folder)) yield break;
        foreach (string shim in Directory.EnumerateFiles(folder, "*.csproj").Order(StringComparer.Ordinal))
        {
            XDocument document = XDocument.Load(shim);
            foreach (XElement reference in document.Descendants("PackageReference"))
                yield return new((string?)reference.Attribute("Include") ?? "", (string?)reference.Attribute("Version"), null);

            string root = Path.GetFullPath(Path.Combine(package.Folder, Path.GetRelativePath(package.Path, "."))) + Path.DirectorySeparatorChar;
            foreach (XElement reference in document.Descendants("ProjectReference"))
            {
                string include = ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/').Replace("$(ProwlRoot)", root);
                string path = Path.GetFullPath(Path.Combine(folder, include));
                if (path.StartsWith(Path.Combine(root, "Anthology") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    yield return new(Names(path).Id, null, path);
            }
        }
    }

    private static (string Id, string Assembly) Names(string project)
    {
        if (!File.Exists(project)) throw new InvalidOperationException($"{project} does not exist.");
        XDocument document = XDocument.Load(project);
        string name = Path.GetFileNameWithoutExtension(project);
        string assembly = document.Descendants("AssemblyName").FirstOrDefault()?.Value ?? name;
        string id = document.Descendants("PackageId").FirstOrDefault()?.Value ?? assembly;
        return (id.Replace("$(AssemblyName)", assembly).Replace("$(MSBuildProjectName)", name), assembly.Replace("$(MSBuildProjectName)", name));
    }

    /// <summary>The assemblies packages compile against beside the engine's.</summary>
    public IEnumerable<string> Assemblies()
        => Directory.EnumerateFiles(BinFolder, "*.dll").Where(f => Path.GetFileNameWithoutExtension(f) != Name).Order(StringComparer.Ordinal);

    private string BinFolder => Path.Combine(_folder, "bin", Name, _configuration.ToLowerInvariant());

    public ResolvedLibraries Resolve(RepoPackage package)
    {
        var resolved = new ResolvedLibraries();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string id in package.Info.NuGet.Keys) Visit(id, fromProject: false);
        return resolved;

        void Visit(string id, bool fromProject)
        {
            (string? key, JsonNode? node) = _targets.FirstOrDefault(t => t.Key.StartsWith(id + "/", StringComparison.OrdinalIgnoreCase));
            if (node == null) return;
            bool isProject = (string?)node["type"] == "project";
            string version = key[(id.Length + 1)..];
            if (!isProject && fromProject) resolved.Packages[id] = version;
            if (!seen.Add(id)) return;

            if (isProject)
            {
                resolved.Projects.Add(id);
                string project = Path.GetFullPath(Path.Combine(_folder, (string)_libraries[key]!["path"]!));
                if (Shipped(package.Info.Kind).Contains(project)) return;
                resolved.Assemblies.Add(Path.Combine(BinFolder, Names(project).Assembly + ".dll"));
            }
            else
            {
                string relative = Path.Combine((string)_libraries[key]!["path"]!, $"{id}.{version}.nupkg".ToLowerInvariant());
                resolved.Archives.Add(_packageFolders.Select(f => Path.Combine(f, relative)).FirstOrDefault(File.Exists)
                    ?? throw new InvalidOperationException($"NuGet's package folder has no {id} {version}."));
            }
            foreach ((string dependency, _) in node["dependencies"] as JsonObject ?? []) Visit(dependency, isProject);
        }
    }

    // The projects that come with the editor, or with the runtime when a package must work without the editor.
    private HashSet<string> Shipped(string kind)
    {
        if (_shipped.TryGetValue(kind, out HashSet<string>? known)) return known;
        string name = kind == PackageInfo.EditorKind ? "Prowl.Editor" : "Prowl.Runtime";
        var found = new HashSet<string>(StringComparer.Ordinal);
        Add(Path.Combine(_repo.Root, name, name + ".csproj"));
        return _shipped[kind] = found;

        void Add(string project)
        {
            if (!File.Exists(project) || !found.Add(project)) return;
            foreach (XElement reference in XDocument.Load(project).Descendants("ProjectReference"))
                if ((string?)reference.Attribute("ReferenceOutputAssembly") != "false")
                    Add(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, ((string?)reference.Attribute("Include") ?? "").Replace('\\', '/'))));
        }
    }
}
