using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Migration;
using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Projects;

/// <summary>
/// Represents a Prowl project on disk.
/// A project is a folder containing an Assets/ directory and a .prowl marker file.
/// </summary>
public class Project
{
    /// <summary> The engine version projects are saved with. A project from an older version is migrated when opened. </summary>
    public static readonly EngineVersion CurrentVersion = EngineVersion.Parse("1.0");

    /// <summary> Gets the currently active project, or null if no project is open. </summary>
    public static Project? Current { get; private set; }

    /// <summary> Gets the project name. </summary>
    public string Name { get; private set; }
    /// <summary> Gets the absolute root path of the project. </summary>
    public string RootPath { get; private set; }
    /// <summary> The engine version the project was last saved with. </summary>
    public EngineVersion Version { get; private set; } = CurrentVersion;
    /// <summary> How many of the migration steps of <see cref="Version"/> the project has been through. </summary>
    public int AppliedSteps { get; private set; } = ProjectMigration.StepCount(CurrentVersion);

    public bool IsFromNewerEngine => Version > CurrentVersion || (Version == CurrentVersion && AppliedSteps > ProjectMigration.StepCount(CurrentVersion));
    public bool NeedsMigration => !IsFromNewerEngine && ProjectMigration.PendingSteps(this).Count > 0;

    // Standard directories
    public string AssetsPath => Path.Combine(RootPath, "Assets");
    public string LibraryPath => Path.Combine(RootPath, "Library");
    public string CachePath => Path.Combine(RootPath, "Library", "cache");
    public string ThumbnailsPath => Path.Combine(RootPath, "Library", "thumbnails");
    public string ProjectSettingsPath => Path.Combine(RootPath, "ProjectSettings");
    public string BackupsPath => Path.Combine(RootPath, "Backups");
    public string PackagesPath => Path.Combine(RootPath, "Packages");
    public string TempPath => Path.Combine(RootPath, "Temp");
    public string LogsPath => Path.Combine(RootPath, "Logs");
    public string ProwlFilePath => Path.Combine(RootPath, $"{Name}.prowl");
    public string MetadataDbPath => Path.Combine(LibraryPath, "metadata.db");
    public string EditorStatePath => Path.Combine(LibraryPath, "EditorState.json");

    // Build
    public string BuildTempPath => Path.Combine(TempPath, "PlayerBuild");

    // Script compilation
    public string ScriptAssemblyPath => Path.Combine(LibraryPath, "ScriptAssemblies");
    public string GameAssemblyPath => Path.Combine(ScriptAssemblyPath, $"{Name}.Game.dll");
    public string EditorAssemblyPath => Path.Combine(ScriptAssemblyPath, $"{Name}.Editor.dll");
    public string GameCsprojPath => Path.Combine(RootPath, $"{Name}.Game.csproj");
    public string EditorCsprojPath => Path.Combine(RootPath, $"{Name}.Editor.csproj");
    public string ProjectSolutionPath => Path.Combine(RootPath, $"{Name}.slnx");

    /// <summary> Asset paths under the Packages folder start with this, like a drive letter: Packages:/name/file.png. </summary>
    public const string PackagesPrefix = "Packages:";

    /// <summary> A folder under Packages/ is a package only if it has a package.json or a lock marker. </summary>
    public static bool IsPackageFolder(string absoluteFolder)
        => File.Exists(Path.Combine(absoluteFolder, "package.json")) || File.Exists(Path.Combine(absoluteFolder, FolderLock.FileName));

    /// <summary> The package folders under Packages/, by name, so every machine sees them in the same order. Other files and folders there are not assets. </summary>
    public IEnumerable<string> PackageFolders()
    {
        if (!Directory.Exists(PackagesPath)) return [];
        return Directory.EnumerateDirectories(PackagesPath)
            .Where(dir => !Path.GetFileName(dir).StartsWith('.') && IsPackageFolder(dir))
            .Order(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary> Assets and each package folder: everything the asset database and the compiler look in. </summary>
    public IEnumerable<string> ContentFolders()
    {
        yield return AssetsPath;
        foreach (string package in PackageFolders()) yield return package;
    }

    public IEnumerable<string> EnumerateContent(string pattern = "*", bool directories = false)
        => ContentFolders().SelectMany(folder => EnumerateVisible(folder, directories, pattern, skipEmbedded: folder != AssetsPath));

    /// <summary> The folders that hold assets, each with the asset path prefix that names it. </summary>
    public IEnumerable<(string Folder, string AssetPath)> AssetRoots()
    {
        yield return (AssetsPath, "");
        yield return (PackagesPath, PackagesPrefix);
    }

    /// <summary> Whether the asset database keeps a file at this asset path: anywhere in Assets, or inside a package folder. </summary>
    public bool KeepsAssetPath(string assetPath)
    {
        if (!IsPackagePath(assetPath) && Path.IsPathRooted(assetPath)) return false;
        // Resolved first, so a ".." anywhere in the path can't lead out of the folder it names.
        string full = Path.GetFullPath(GetAbsolutePath(assetPath));
        if (GetAssetPath(full) is not { } resolved || IsHidden(resolved) || IsEmbedded(full)) return false;
        // A name the file system spells another way (trailing dots or spaces on Windows) would be indexed twice.
        if (!resolved.Equals(ResolveDots(NormalizePrefix(assetPath.Replace('\\', '/').TrimEnd('/'))), PackageFiles.PathComparison)) return false;
        return IsInside(full, AssetsPath, PackageFiles.PathComparison) || PackageFolders().Any(f => IsInside(full, f, PackageFiles.PathComparison));
    }

    public static bool IsInside(string path, string folder, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
        => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, comparison);

    // A path that leads out of the project, or into neither asset root, comes back unchanged for the caller to refuse.
    public static string ResolveDots(string assetPath)
    {
        bool package = IsPackagePath(assetPath);
        string rest = package ? assetPath[PackagesPrefix.Length..] : assetPath;
        string[] segments = rest.Split('/', '\\');
        if (!segments.Any(s => s is "." or "..")) return assetPath;
        if (!package && Path.IsPathRooted(assetPath)) return assetPath;

        var parts = new List<string> { package ? "Packages" : "Assets" };
        foreach (string segment in segments)
        {
            if (segment is "" or ".") continue;
            if (segment != "..") parts.Add(segment);
            else if (parts.Count == 0) return assetPath;
            else parts.RemoveAt(parts.Count - 1);
        }
        if (parts.Count == 0) return assetPath;

        string inside = string.Join('/', parts.Skip(1));
        if (string.Equals(parts[0], "Assets", PackageFiles.PathComparison)) return inside;
        if (string.Equals(parts[0], "Packages", PackageFiles.PathComparison)) return inside.Length == 0 ? PackagesPrefix : PackagesPrefix + "/" + inside;
        return assetPath;
    }

    /// <summary> True for the Packages: root itself and anything under it, in any letter case. "Packages:x" is not one. </summary>
    public static bool IsPackagePath(string assetPath)
        => assetPath.StartsWith(PackagesPrefix, StringComparison.OrdinalIgnoreCase)
            && (assetPath.Length == PackagesPrefix.Length || assetPath[PackagesPrefix.Length] is '/' or '\\');

    /// <summary> The asset path with its Packages: prefix spelled the one way, so every lookup and lock check agrees. </summary>
    public static string NormalizePrefix(string assetPath)
        => IsPackagePath(assetPath) && !assetPath.StartsWith(PackagesPrefix, StringComparison.Ordinal)
            ? PackagesPrefix + assetPath[PackagesPrefix.Length..]
            : assetPath;

    /// <summary> True for the Packages: root, or anything under it outside a package folder (the manifest, a loose file). </summary>
    public bool IsOutsidePackage(string assetPath)
    {
        assetPath = ResolveDots(assetPath);
        if (PackageNameOf(assetPath) is not { } package) return IsPackagePath(assetPath);
        return package.StartsWith('.') || !IsPackageFolder(Path.Combine(PackagesPath, package));
    }

    /// <summary> The first folder name under Packages: in an asset path, or null for the root and non-package paths. </summary>
    public static string? PackageNameOf(string assetPath)
    {
        if (!IsPackagePath(assetPath)) return null;
        string rest = assetPath[PackagesPrefix.Length..].TrimStart('/', '\\');
        int slash = rest.IndexOfAny(['/', '\\']);
        return slash >= 0 ? rest[..slash] : rest.Length > 0 ? rest : null;
    }

    public string GetAbsolutePath(string assetPath)
    {
        if (!IsPackagePath(assetPath)) return Path.Combine(AssetsPath, assetPath);
        string rest = assetPath.Substring(PackagesPrefix.Length).TrimStart('/', '\\');
        return rest.Length == 0 ? PackagesPath : Path.Combine(PackagesPath, rest);
    }

    /// <summary> The asset path of a file or folder, or null when it is under neither asset root. </summary>
    public string? GetAssetPath(string absolutePath)
    {
        string full = Path.GetFullPath(absolutePath);
        foreach ((string folder, string prefix) in AssetRoots())
        {
            string root = Path.GetFullPath(folder);
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase)) return prefix;
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            string relative = Path.GetRelativePath(root, full).Replace('\\', '/');
            // A name with a colon could read as a root ("Packages:"), so it is never an asset path.
            if (relative.Contains(':')) return null;
            return prefix.Length == 0 ? relative : prefix + "/" + relative;
        }
        return null;
    }

    /// <summary> True when any segment of an asset path starts with a dot. Such paths are never assets. </summary>
    public static bool IsHidden(string assetPath)
    {
        foreach (string segment in assetPath.Split('/', '\\'))
            if (segment.Length > 0 && segment[0] == '.') return true;
        return false;
    }

    /// <summary> Whether a file is one a package compiles into its assembly, and so not an asset. </summary>
    public bool IsEmbedded(string absolutePath)
        => IsInside(absolutePath, PackagesPath, PackageFiles.PathComparison)
            && AssemblyDefinitionDatabase.IsEmbedded(PackagesPath, Path.GetRelativePath(PackagesPath, absolutePath));

    /// <summary> Every file (or folder) under a folder, without walking into hidden folders or folder links (symlinks, junctions). </summary>
    public static IEnumerable<string> EnumerateVisible(string folder, bool directories = false, string pattern = "*", bool skipEmbedded = false)
    {
        if (!Directory.Exists(folder)) yield break;
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true, AttributesToSkip = 0 };
        var stack = new Stack<string>();
        stack.Push(folder);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            foreach (string dir in Directory.EnumerateDirectories(current, "*", options))
            {
                if (!IsVisibleName(Path.GetFileName(dir)) || new DirectoryInfo(dir).LinkTarget != null) continue;
                if (skipEmbedded && AssemblyDefinitionDatabase.IsEmbeddedFolder(dir)) continue;
                stack.Push(dir);
                if (directories && FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(dir))) yield return dir;
            }

            if (directories) continue;
            foreach (string file in Directory.EnumerateFiles(current, pattern, options))
                if (IsVisibleName(Path.GetFileName(file))) yield return file;
        }
    }

    // Hidden names are skipped, and so are names with a colon, which an asset path can't hold.
    private static bool IsVisibleName(string name) => !name.StartsWith('.') && !name.Contains(':');

    private Project(string rootPath, string name)
    {
        RootPath = Path.GetFullPath(rootPath);
        Name = name;
    }

    /// <summary> Creates a new project in a subfolder of parentFolder. Throws InvalidOperationException if the target directory already exists and is not empty. </summary>
    public static Project Create(string parentFolder, string projectName)
    {
        string rootPath = Path.Combine(parentFolder, projectName);

        if (Directory.Exists(rootPath) && Directory.GetFileSystemEntries(rootPath).Length > 0)
            throw new InvalidOperationException($"Directory '{rootPath}' already exists and is not empty.");

        var project = new Project(rootPath, projectName);
        project.EnsureDirectories();
        project.WriteProwlFile();
        project.WriteDefaultManifest();

        // Create a default .gitignore
        string gitignore = Path.Combine(rootPath, ".gitignore");
        if (!File.Exists(gitignore))
            File.WriteAllText(gitignore, GitIgnoreTemplate.ReplaceLineEndings());

        // Non-destructive MSBuild customization surface. The generated .csproj files are rewritten on
        // every recompile, so this checked-in file is where users add their own references.
        string buildProps = Path.Combine(rootPath, "Directory.Build.props");
        if (!File.Exists(buildProps))
            File.WriteAllText(buildProps, DirectoryBuildPropsTemplate);

        return project;
    }

    private void WriteDefaultManifest()
    {
        if (Packages.BundledPackages.Current is not { } bundle) return;
        var manifest = new Packages.ProjectManifest();
        foreach ((string name, Packages.PackageDependency dependency) in bundle.NewProjectDependencies())
            manifest.Dependencies[name] = dependency;
        manifest.OfferedDefaults.UnionWith(bundle.Index.Packages.Select(p => p.Name));
        manifest.Save(Path.Combine(PackagesPath, "manifest.json"));
    }

    /// <summary>
    /// Open an existing project from a root folder or .prowl file path.
    /// </summary>
    public static Project Open(string path)
    {
        string rootPath;

        if (File.Exists(path) && path.EndsWith(".prowl", StringComparison.OrdinalIgnoreCase))
        {
            rootPath = Path.GetDirectoryName(path)!;
        }
        else if (Directory.Exists(path))
        {
            rootPath = path;
        }
        else
        {
            throw new DirectoryNotFoundException($"Project path not found: {path}");
        }

        rootPath = Path.GetFullPath(rootPath);

        // Validate the project has an Assets/ folder
        string assetsDir = Path.Combine(rootPath, "Assets");
        if (!Directory.Exists(assetsDir))
            throw new InvalidOperationException($"Not a valid Prowl project: missing Assets/ folder in '{rootPath}'");

        (string? name, string versionText, int? appliedSteps) = ReadProwlFile(rootPath);
        if (!EngineVersion.TryParse(versionText, out EngineVersion version))
            throw new InvalidOperationException($"'{rootPath}' was saved with an unrecognized engine version '{versionText}'");

        var project = new Project(rootPath, name ?? Path.GetFileName(rootPath))
        {
            Version = version,
            AppliedSteps = appliedSteps ?? ProjectMigration.StepCount(version),
        };
        project.EnsureDirectories();

        // Write .prowl file if missing
        if (name == null)
            project.WriteProwlFile();

        return project;
    }

    /// <summary> The version a project folder was last saved with, without opening it. </summary>
    public static string ReadVersion(string rootPath) => ReadProwlFile(rootPath).Version;

    // A project without a .prowl file, or one that predates versions, is from before versions were written.
    // Without appliedSteps, the project went through every step of its version.
    private static (string? Name, string Version, int? AppliedSteps) ReadProwlFile(string rootPath)
    {
        string[] prowlFiles = Directory.Exists(rootPath) ? Directory.GetFiles(rootPath, "*.prowl") : [];
        if (prowlFiles.Length == 0) return (null, "", null);

        string name = Path.GetFileName(rootPath);
        string version = "";
        int? appliedSteps = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(prowlFiles[0]));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (doc.RootElement.TryGetProperty("name", out JsonElement nameProp))
                name = nameProp.GetString() ?? name;
            if (doc.RootElement.TryGetProperty("version", out JsonElement versionProp))
                version = versionProp.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("appliedSteps", out JsonElement stepsProp) && stepsProp.TryGetInt32(out int steps))
                appliedSteps = steps;
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"'{prowlFiles[0]}' cannot be read. Restore it from version control or a backup before opening the project.");
        }
        return (name, version, appliedSteps);
    }

    /// <summary> Records that the project is now in the current version's format. </summary>
    public void MarkCurrent() => MarkMigrated(CurrentVersion, ProjectMigration.StepCount(CurrentVersion));

    /// <summary> Records that the project has been through the first appliedSteps steps of version. </summary>
    public void MarkMigrated(EngineVersion version, int appliedSteps)
    {
        Version = version;
        AppliedSteps = appliedSteps;
        WriteProwlFile();
    }

    /// <summary>
    /// Set this project as the currently active project.
    /// </summary>
    /// <param name="addToRecent">
    /// When true (default) the project is added to the user's recent-projects list. Tests and other
    /// non-interactive callers pass false to avoid polluting that list.
    /// </param>
    public void SetActive(bool addToRecent = true)
    {
        if (Version < CurrentVersion && !NeedsMigration)
            MarkCurrent();

        Current = this;
        if (addToRecent)
            RecentProjects.AddRecent(RootPath, Name);
        Runtime.Debug.Log($"Opened project: {Name} at {RootPath}");
    }

    /// <summary>
    /// Clears the active project (<see cref="Current"/> becomes null). Used when closing a project
    /// or tearing down a test environment.
    /// </summary>
    public static void CloseCurrent() => Current = null;

    /// <summary>
    /// Check if a directory looks like a valid Prowl project.
    /// </summary>
    public static bool IsValidProject(string path)
    {
        if (!Directory.Exists(path)) return false;
        return Directory.Exists(Path.Combine(path, "Assets"));
    }

    private void EnsureDirectories()
    {
        Directory.CreateDirectory(AssetsPath);
        Directory.CreateDirectory(LibraryPath);
        Directory.CreateDirectory(CachePath);
        Directory.CreateDirectory(ThumbnailsPath);
        Directory.CreateDirectory(ProjectSettingsPath);
        Directory.CreateDirectory(PackagesPath);
        Directory.CreateDirectory(TempPath);
        Directory.CreateDirectory(LogsPath);
        Directory.CreateDirectory(ScriptAssemblyPath);
    }

    private const string PackageMigrationsKey = "packageMigrations";

    private JsonObject ReadProwlJson() => (File.Exists(ProwlFilePath) ? TryParse(File.ReadAllText(ProwlFilePath)) : null) ?? [];

    private void SaveProwlJson(JsonObject data)
        => File.WriteAllText(ProwlFilePath, data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    /// <summary> The version of a package the project's files were last migrated to, or null when they never were. </summary>
    internal string? MigratedPackageVersion(string package) => (ReadProwlJson()[PackageMigrationsKey] as JsonObject)?[package]?.ToString();

    /// <summary> Records that the project's files are in a version of a package's format. </summary>
    internal void MarkPackageMigrated(string package, string version)
    {
        JsonObject data = ReadProwlJson();
        if (data[PackageMigrationsKey] is not JsonObject packages) data[PackageMigrationsKey] = packages = [];
        packages[package] = version;
        SaveProwlJson(data);
    }

    private void WriteProwlFile()
    {
        JsonObject data = ReadProwlJson();
        data["name"] = Name;
        data["engine"] = "Prowl";
        data["version"] = Version.ToString();
        data["appliedSteps"] = AppliedSteps;
        data["created"] ??= DateTime.UtcNow.ToString("o");

        SaveProwlJson(data);
    }

    private static JsonObject? TryParse(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    // The contents of .gitignore when creating a new project.
    internal const string GitIgnoreTemplate =
        """
        # Generated by the Prowl editor
        Library/
        Temp/
        Logs/
        Backups/
        Builds/

        # Generated script projects (regenerated on every recompile)
        /*.csproj
        /*.sln
        /*.slnx
        bin/
        obj/

        # IDEs
        .vs/
        .idea/
        .vscode/
        *.user
        *.suo

        # OS
        .DS_Store
        Thumbs.db

        """;

    private const string DirectoryBuildPropsTemplate =
        """
        <Project>

          <!--
            Directory.Build.props (Prowl user MSBuild customization)

            This is where you add NuGet packages for your game. Prowl regenerates the .csproj files on
            every recompile, but never touches this file, and MSBuild imports it into every generated
            user project automatically (editor script assemblies and the shipped player build). Add
            PackageReference, ProjectReference, analyzers, or any other MSBuild here.

            Packages in the default group below are available to your scripts in the editor AND bundled
            into player builds. To keep a package out of player builds (editor tooling only), put it in
            the editor group, which is scoped to the *.Editor assembly by name.
          -->

          <!-- Available everywhere: editor scripts, runtime scripts, and shipped player builds. -->
          <ItemGroup>
            <!-- <PackageReference Include="Newtonsoft.Json" Version="13.0.3" /> -->
            <!-- <ProjectReference Include="..\Shared\Shared.csproj" /> -->
          </ItemGroup>

          <!-- Editor only: never shipped in a player build. -->
          <ItemGroup Condition="$(MSBuildProjectName.EndsWith('.Editor'))">
            <!-- <PackageReference Include="ImGui.NET" Version="1.91.6.1" /> -->
          </ItemGroup>

        </Project>
        """;
}
