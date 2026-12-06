using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Migration;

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

    /// <summary>Assets/Packages, where a package kept in Assets is.</summary>
    public string AssetPackagesPath => Path.Combine(AssetsPath, PackageFolders.FolderName);

    /// <summary>Where each source package's folder is: in <see cref="PackagesPath"/>, or kept in <see cref="AssetPackagesPath"/>.</summary>
    public PackageFolders PackageFolders { get; }

    private Project(string rootPath, string name)
    {
        RootPath = Path.GetFullPath(rootPath);
        Name = name;
        PackageFolders = new PackageFolders(PackagesPath, AssetPackagesPath);
    }

    // ================================================================
    //  Asset paths
    // ================================================================

    /// <summary>
    /// The file or folder on disk that <paramref name="assetPath"/> names. Asset paths are relative to Assets, and
    /// <c>Packages/&lt;name&gt;/…</c> is a package's wherever its folder is (see <see cref="PackageFolders"/>).
    /// </summary>
    public string GetAbsolutePath(string assetPath)
    {
        string path = assetPath.Replace('\\', '/');
        const string prefix = PackageFolders.FolderName + "/";
        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string rest = path[prefix.Length..];
            int slash = rest.IndexOf('/');
            string first = slash < 0 ? rest : rest[..slash];
            // The package folder's own .meta sits beside it.
            string name = slash < 0 && first.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? first[..^5] : first;
            if (PackageFolders.IsOutside(name)) return Path.Combine(PackagesPath, rest.Replace('/', Path.DirectorySeparatorChar));
        }
        return Path.Combine(AssetsPath, assetPath);
    }

    /// <summary>
    /// The asset path of a file or folder on disk, or null when it is in neither Assets nor a package folder outside
    /// it (manifest.json, say, beside the packages), or is hidden (see <see cref="IsHidden"/>).
    /// </summary>
    public string? GetAssetPath(string absolutePath)
        => FindAssetPath(absolutePath) is { } assetPath && !IsHidden(assetPath) ? assetPath : null;

    /// <summary>
    /// Whether an asset path is in a hidden file or folder, one whose name starts with a dot: a clone's .git, an IDE's
    /// .vs. Nothing hidden is an asset, so a git clone in a package folder, say, is left to git.
    /// </summary>
    public static bool IsHidden(string assetPath)
    {
        foreach (string part in assetPath.Split('/', '\\'))
            if (part.StartsWith('.') && part is not "." and not "..") return true;
        return false;
    }

    private string? FindAssetPath(string absolutePath)
    {
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absolutePath)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }

        string assets = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AssetsPath));
        if (full.Equals(assets, StringComparison.OrdinalIgnoreCase)) return "";
        if (full.StartsWith(assets + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return full[(assets.Length + 1)..].Replace('\\', '/');

        string packages = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PackagesPath));
        if (!full.StartsWith(packages + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        string rest = full[(packages.Length + 1)..].Replace('\\', '/');
        int slash = rest.IndexOf('/');
        string first = slash < 0 ? rest : rest[..slash];
        bool meta = slash < 0 && first.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
        string name = meta ? first[..^5] : first;
        if (!PackageFolders.IsPackageName(name)) return null;

        if (!PackageFolders.IsOutside(name))
        {
            // One of the same name in Assets is the package; this folder is left out of the project.
            if (Directory.Exists(Path.Combine(AssetPackagesPath, name))) return null;
            string folder = Path.Combine(PackagesPath, name);
            if (Directory.Exists(folder))
            {
                // A package folder new since the last look; a folder there that isn't a package is no asset.
                PackageFolders.Refresh();
                if (!PackageFolders.IsOutside(name)) return null;
            }
            // Beside the packages, a file that is not a package folder's .meta isn't one: manifest.json, say. Deeper in,
            // it's a package's, even one just deleted, so its going is seen.
            else if (slash < 0) return null;
        }
        return PackageFolders.FolderName + "/" + rest;
    }

    /// <summary>The folders asset files are in: Assets, as "", then each package folder outside it, as Packages/&lt;name&gt;.</summary>
    public IEnumerable<(string Folder, string AssetPath)> AssetRoots()
    {
        yield return (AssetsPath, "");
        foreach (string name in PackageFolders.Outside)
            yield return (Path.Combine(PackagesPath, name), PackageFolders.FolderName + "/" + name);
    }

    /// <summary>
    /// Every file in Assets and in the package folders outside it that matches <paramref name="pattern"/>, with its
    /// full path; with those folders' own .meta files, beside them. Hidden files and folders are left out, as a .git.
    /// </summary>
    public IEnumerable<string> EnumerateAssetFiles(string pattern = "*")
    {
        foreach ((string folder, string assetPath) in AssetRoots())
        {
            if (!Directory.Exists(folder)) continue;
            if (assetPath.Length > 0)
            {
                string meta = folder + ".meta";
                if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(meta)) && File.Exists(meta))
                    yield return meta;
            }
            foreach (string file in EnumerateVisible(folder, pattern: pattern))
                yield return file;
        }
    }

    /// <summary>
    /// The files under <paramref name="folder"/>, at any depth, whose names match <paramref name="pattern"/>, or its
    /// folders with <paramref name="directories"/>; never a hidden one or anything in one (see <see cref="IsHidden"/>),
    /// which isn't even walked, so a clone's .git costs nothing. A folder that can't be read throws, as
    /// <see cref="Directory.EnumerateFiles(string, string, SearchOption)"/> does, rather than its files going unlisted
    /// and so taken for deleted.
    /// </summary>
    public static IEnumerable<string> EnumerateVisible(string folder, bool directories = false, string pattern = "*")
        => new System.IO.Enumeration.FileSystemEnumerable<string>(folder,
            (ref System.IO.Enumeration.FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => !entry.FileName.StartsWith('.'),
            ShouldIncludePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) => entry.IsDirectory == directories
                && !entry.FileName.StartsWith('.')
                && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, entry.FileName),
        };

    /// <summary>Whether <paramref name="absolutePath"/> is in Assets or in a package folder outside it.</summary>
    public bool IsAssetFile(string absolutePath) => GetAssetPath(absolutePath) is { Length: > 0 };

    /// <summary>The asset path of <paramref name="absolutePath"/>; for a path in neither, its path relative to Assets.</summary>
    public string ToAssetPath(string absolutePath) =>
        GetAssetPath(absolutePath) ?? Path.GetRelativePath(AssetsPath, absolutePath).Replace('\\', '/');

    /// <summary> Creates a new project in a subfolder of parentFolder. Throws InvalidOperationException if the target directory already exists and is not empty. </summary>
    public static Project Create(string parentFolder, string projectName)
    {
        string rootPath = Path.Combine(parentFolder, projectName);

        if (Directory.Exists(rootPath) && Directory.GetFileSystemEntries(rootPath).Length > 0)
            throw new InvalidOperationException($"Directory '{rootPath}' already exists and is not empty.");

        var project = new Project(rootPath, projectName);
        project.EnsureDirectories();
        project.WriteProwlFile();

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
            if (doc.RootElement.TryGetProperty("name", out JsonElement nameProp))
                name = nameProp.GetString() ?? name;
            if (doc.RootElement.TryGetProperty("version", out JsonElement versionProp))
                version = versionProp.GetString() ?? "";
            if (doc.RootElement.TryGetProperty("appliedSteps", out JsonElement stepsProp) && stepsProp.TryGetInt32(out int steps))
                appliedSteps = steps;
        }
        catch { }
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
        PackageFolders.Refresh();
    }

    private void WriteProwlFile()
    {
        JsonObject data = (File.Exists(ProwlFilePath) ? TryParse(File.ReadAllText(ProwlFilePath)) : null) ?? [];
        data["name"] = Name;
        data["engine"] = "Prowl";
        data["version"] = Version.ToString();
        data["appliedSteps"] = AppliedSteps;
        data["created"] ??= DateTime.UtcNow.ToString("o");

        File.WriteAllText(ProwlFilePath, data.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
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

    internal const string DirectoryBuildPropsTemplate =
        """
        <Project>

          <!--
            Directory.Build.props (Prowl user MSBuild customization)

            This is where you add NuGet packages for your game. Prowl regenerates the .csproj files on
            every recompile but leaves this file alone, and MSBuild imports it into every generated
            user project automatically (editor script assemblies and the shipped player build). Add
            PackageReference, ProjectReference, analyzers, or any other MSBuild here.

            The Package Manager (Window > Package Manager) adds, changes and removes PackageReference
            items in the two groups below for you, and keeps everything else in this file as it is.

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
