// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

using Prowl.Echo;
using Prowl.Editor.Projects;
using Prowl.Runtime;

namespace Prowl.Editor.Migration;

/// <summary>
/// Brings a project saved with an older engine version up to <see cref="Project.CurrentVersion"/>.
/// Every format change is a <see cref="MigrationStep"/> listed by the <see cref="MigrationRelease"/> it shipped in,
/// and the steps run in version order, so a project from any older version walks up one step at a time.
/// </summary>
public static class ProjectMigration
{
    private static MigrationRelease[]? s_releases;

    /// <summary> Every release with migration steps, oldest first. </summary>
    public static IReadOnlyList<MigrationRelease> Releases => s_releases ??= [.. typeof(MigrationRelease).Assembly.GetTypes()
        .Where(t => t.IsSubclassOf(typeof(MigrationRelease)) && !t.IsAbstract)
        .Select(t => (MigrationRelease)Activator.CreateInstance(t)!)
        .OrderBy(r => r.Version)];

    /// <summary> How many steps the release for this exact version has, zero when it has none. </summary>
    public static int StepCount(EngineVersion version) => Releases.FirstOrDefault(r => r.Version == version)?.Steps.Length ?? 0;

    /// <summary> The steps a project still needs, in the order they run. </summary>
    public static List<(MigrationRelease Release, int Index)> PendingSteps(Project project)
    {
        var pending = new List<(MigrationRelease, int)>();
        foreach (MigrationRelease release in Releases)
        {
            if (release.Version < project.Version || release.Version > Project.CurrentVersion) continue;
            int start = release.Version == project.Version ? project.AppliedSteps : 0;
            for (int i = start; i < release.Steps.Length; i++)
                pending.Add((release, i));
        }
        return pending;
    }

    /// <summary>
    /// Backs the project up, runs every pending step, then drops the import caches so everything reimports.
    /// The project records each step as it finishes, so a failed migration resumes from the step that failed.
    /// </summary>
    /// <remarks>
    /// The content files of a package from a repository are left as they are: they are its source's to change, and an
    /// update would put them back anyway. The packages that had files to change are returned, to be told about. Their
    /// .meta files are migrated all the same, being this project's (an update keeps them). A package of the project's own
    /// is migrated whether locked or not.
    /// A file that can't be written stops the migration once the step has tried every other file, with that step not
    /// recorded, so opening the project again, once the file can be written, runs the step again.
    /// </remarks>
    /// <exception cref="IOException">
    /// Files couldn't be written, or the package manifest or lock file couldn't be read, so which packages to leave
    /// alone isn't known; the message says which.
    /// </exception>
    public static MigrationResult Migrate(Project project)
    {
        if (project.IsFromNewerEngine)
            throw new InvalidOperationException($"'{project.Name}' was saved with {project.Version}, which is newer than {Project.CurrentVersion}.");

        List<(MigrationRelease Release, int Index)> pending = PendingSteps(project);
        var context = new MigrationContext(project);
        if (pending.Count > 0)
        {
            // Before anything is written: a migration that can't tell the packages apart would write into a repository's
            // files, or leave the project's own unmigrated for good.
            try { context.ReadPackageLocks(); }
            catch (IOException ex)
            {
                throw new IOException($"{ex.Message} The migration needs it to tell which packages to leave as they are. Fix it and open the project again.", ex);
            }

            string backup = Backup(project);
            Debug.Log($"Backed up '{project.Name}' to {backup}");

            foreach ((MigrationRelease release, int index) in pending)
            {
                MigrationStep step = release.Steps[index];
                int before = context.ChangedFiles.Count;
                step.Run(context);
                if (context.FailedFiles.Count > 0) throw new IOException(FailureMessage(project, step, context.FailedFiles));
                project.MarkMigrated(release.Version, index + 1);
                Debug.Log($"Migration {release.Version} '{step.Name}': {context.ChangedFiles.Count - before} files changed.");
            }

            DeleteDirectory(project.CachePath);
            DeleteDirectory(project.ThumbnailsPath);
            if (File.Exists(project.MetadataDbPath)) File.Delete(project.MetadataDbPath);
        }

        foreach ((string package, HashSet<string> files) in context.HeldPackages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            Debug.LogWarning($"{package} is installed from a repository, so its {files.Count} files in a format from before {Project.CurrentVersion} were left as they are. " +
                $"Update it to a version made for {Project.CurrentVersion}, or ask its author for one.");

        project.MarkCurrent();
        Debug.Log($"Migrated '{project.Name}' to {Project.CurrentVersion}, {pending.Count} steps.");
        return new MigrationResult([.. context.HeldPackages.Keys.Order(StringComparer.OrdinalIgnoreCase)]);
    }

    private static string FailureMessage(Project project, MigrationStep step, List<(string Path, string Error)> failed)
    {
        const int shown = 5;
        IEnumerable<string> lines = failed.Take(shown).Select(f => $"{Path.GetRelativePath(project.RootPath, f.Path)}: {f.Error}");
        if (failed.Count > shown) lines = lines.Append($"and {failed.Count - shown} more");
        return $"{failed.Count} files couldn't be written, so the migration stopped at '{step.Name}': {string.Join("; ", lines)}. " +
            "Make them writable and open the project again; the migration goes on from that step.";
    }

    /// <summary> Zips everything a migration can touch into the project's Backups folder and returns the zip path. </summary>
    public static string Backup(Project project)
    {
        Directory.CreateDirectory(project.BackupsPath);
        string version = project.Version.IsUnknown ? "unknown" : project.Version.ToString();
        string stem = Path.Combine(project.BackupsPath, $"{project.Name}_{version}_{DateTime.Now:yyyyMMdd_HHmmss}");
        // A migration tried again within the second, once a file it stopped at can be written, keeps both backups.
        string zipPath = stem + ".zip";
        for (int n = 2; File.Exists(zipPath); n++) zipPath = $"{stem}_{n}.zip";

        using ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        // What's hidden, a clone's .git in a package say, no migration touches.
        foreach (string folder in new[] { project.AssetsPath, project.ProjectSettingsPath, project.PackagesPath })
            if (Directory.Exists(folder))
                foreach (string file in Project.EnumerateVisible(folder))
                    zip.CreateEntryFromFile(file, Path.GetRelativePath(project.RootPath, file).Replace('\\', '/'));

        foreach (string file in Directory.EnumerateFiles(project.RootPath, "*.prowl").Append(Path.Combine(project.RootPath, "Directory.Build.props")))
            if (File.Exists(file))
                zip.CreateEntryFromFile(file, Path.GetFileName(file));

        return zipPath;
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }
}

/// <summary> The format changes one engine release made, in the order they were made. </summary>
public abstract class MigrationRelease
{
    private EngineVersion? _version;

    /// <summary> The release these steps shipped in, like "1.0" or "1.1a". </summary>
    public abstract string Name { get; }
    public EngineVersion Version => _version ??= EngineVersion.Parse(Name);

    /// <summary> Append only. A step that has shipped is never edited, reordered or removed. </summary>
    public abstract MigrationStep[] Steps { get; }
}

/// <summary>
/// One format change. It works on raw files and Echo trees, never on engine types, since those keep changing after
/// the step is written. It may run again on files it already converted when a migration is resumed.
/// </summary>
public sealed record MigrationStep(string Name, Action<MigrationContext> Run);

/// <summary> What a migration left: the packages from a repository with files it would have changed, by name. </summary>
public sealed record MigrationResult(IReadOnlyList<string> HeldPackages);

/// <summary> What a step works on, and helpers that walk the project's files for it. </summary>
public sealed class MigrationContext
{
    // Importers whose source file is Echo text or binary. Old meta files name them with their namespace.
    private static readonly HashSet<string> s_echoTextImporters =
    [
        "MaterialImporter", "PrefabImporter", "SceneImporter", "CustomAssetImporter", "InputActionMapImporter",
        "AudioMixerImporter", "TerrainDataImporter", "RenderTextureImporter", "MeshImporter",
    ];
    private static readonly HashSet<string> s_echoBinaryImporters = ["NavMeshDataImporter"];

    public Project Project { get; }
    public HashSet<string> ChangedFiles { get; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Packages from a repository, by name, with the content files of theirs a step would have changed but left as
    /// they are.
    /// </summary>
    public Dictionary<string, HashSet<string>> HeldPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary> Files a step changed but couldn't write, with why. </summary>
    public List<(string Path, string Error)> FailedFiles { get; } = [];

    private Packages.PackageManager.PackageLocks? _locks;

    public MigrationContext(Project project) => Project = project;

    /// <summary> Which packages are locked, read once on first need. </summary>
    /// <exception cref="IOException">The package manifest or lock file couldn't be read.</exception>
    internal Packages.PackageManager.PackageLocks ReadPackageLocks() => _locks ??= Packages.PackageManager.LockedPackages(Project);

    /// <summary> Runs convert on every Echo asset file, every meta file's import settings and every project settings file. Convert returns null to leave one alone. </summary>
    public void RewriteEcho(Func<EchoObject, EchoObject?> convert)
    {
        RewriteEchoAssets(convert);
        RewriteMetaSettings(convert);
        RewriteProjectSettings(convert);
    }

    public void RewriteEchoAssets(Func<EchoObject, EchoObject?> convert) => RewriteEchoAssets((_, echo) => convert(echo));

    /// <summary> Runs convert on every Echo asset file with the asset's GUID. Convert returns null to leave one alone. </summary>
    public void RewriteEchoAssets(Func<Guid, EchoObject, EchoObject?> convert)
    {
        foreach (string metaPath in MetaFiles())
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            string importer = ShortName(meta.ImporterType);
            bool binary = s_echoBinaryImporters.Contains(importer);
            if (!binary && !s_echoTextImporters.Contains(importer)) continue;

            string path = metaPath[..^".meta".Length];
            if (!File.Exists(path)) continue;

            EchoObject echo = binary ? EchoObject.ReadFromBinary(new FileInfo(path)) : EchoObject.ReadFromString(File.ReadAllText(path));
            if (convert(meta.Guid, echo) is not { } result) continue;

            if (binary) Write(path, () => result.WriteToBinary(new FileInfo(path)));
            else Write(path, () => File.WriteAllText(path, result.WriteToString()));
        }
    }

    public void RewriteMetaSettings(Func<EchoObject, EchoObject?> convert)
    {
        foreach (string metaPath in MetaFiles())
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            if (meta.Settings == null || convert(meta.Settings) is not { } settings) continue;
            meta.Settings = settings;
            Write(metaPath, () => MetaFile.Write(metaPath, meta));
        }
    }

    /// <summary>
    /// The settings of every meta whose importer has the short name <paramref name="importer"/>, with the asset's path.
    /// A meta written without settings gets an empty compound, so it is not skipped.
    /// </summary>
    public void RewriteImporterSettings(string importer, Func<string, EchoObject, EchoObject?> convert)
    {
        foreach (string metaPath in MetaFiles())
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            if (ShortName(meta.ImporterType) != importer) continue;
            if (convert(metaPath[..^".meta".Length], meta.Settings ?? EchoObject.NewCompound()) is not { } settings) continue;
            meta.Settings = settings;
            Write(metaPath, () => MetaFile.Write(metaPath, meta));
        }
    }

    public void RewriteProjectSettings(Func<EchoObject, EchoObject?> convert)
    {
        if (!Directory.Exists(Project.ProjectSettingsPath)) return;
        foreach (string path in Directory.EnumerateFiles(Project.ProjectSettingsPath, "*.yaml"))
        {
            if (convert(EchoObject.ReadFromYaml(File.ReadAllText(path))) is not { } result) continue;
            Write(path, () => File.WriteAllText(path, result.WriteToYaml()));
        }
    }

    /// <summary> Runs convert on the text of every asset with one of the extensions, like ".shader". </summary>
    public void RewriteText(Func<string, string> convert, params string[] extensions)
    {
        foreach (string path in AssetFiles(extensions))
        {
            string source = File.ReadAllText(path);
            string result = convert(source);
            if (result == source) continue;
            Write(path, () => File.WriteAllText(path, result));
        }
    }

    /// <summary>
    /// Writes a file a step changed. A content file of a package from a repository is left as it is and noted against
    /// the package, its source's to change. Its .meta files are this project's (an update keeps them), and a locked
    /// package of the project's own is the project's: both are written, read-only mark and all. One that can't be
    /// written is noted, and the step goes on with the rest.
    /// </summary>
    public void Write(string path, Action write)
    {
        bool unlock = false;
        if (PackageOf(path) is { } package)
        {
            Packages.PackageManager.PackageLocks locks = ReadPackageLocks();
            bool meta = path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
            if (locks.FromRepository.Contains(package) && !meta)
            {
                if (!HeldPackages.TryGetValue(package, out HashSet<string>? files))
                    HeldPackages[package] = files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                files.Add(path);
                return;
            }
            // The package manager's read-only marks, never one of an unlocked package's, which may be a checkout's.
            unlock = locks.FromRepository.Contains(package) || locks.Own.Contains(package);
        }
        try
        {
            bool wasReadOnly = unlock && File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly);
            if (wasReadOnly) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            try { write(); }
            finally
            {
                if (wasReadOnly && File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
            }
            ChangedFiles.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.LogError($"Migration couldn't write {path}: {ex.Message}");
            FailedFiles.Add((path, ex.Message));
        }
    }

    // The package a file is in, its folder's own .meta included; null for any other file.
    private string? PackageOf(string path)
    {
        if (Project.GetAssetPath(path) is not { } assetPath) return null;
        const string prefix = PackageFolders.FolderName + "/";
        if (!assetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rest = assetPath[prefix.Length..];
        int slash = rest.IndexOf('/');
        string name = slash >= 0 ? rest[..slash] : rest.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ? rest[..^".meta".Length] : rest;
        return name.Length > 0 ? name : null;
    }

    /// <summary> Every asset with one of the extensions, like ".shader". </summary>
    public IEnumerable<string> AssetFiles(params string[] extensions)
        => Project.EnumerateAssetFiles("*.*")
            .Where(path => extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    private IEnumerable<string> MetaFiles() => Project.EnumerateAssetFiles("*.meta");

    private static string ShortName(string typeName) => typeName[(typeName.LastIndexOf('.') + 1)..];
}

/// <summary>
/// An engine release like "1.0-preview.5", "1.0", "1.1" or the hotfix "1.1a". Previews sort before their release,
/// hotfixes after it. The default value is the unknown version of a project saved before versions were written.
/// </summary>
public readonly partial record struct EngineVersion : IComparable<EngineVersion>
{
    [GeneratedRegex(@"^(\d+)\.(\d+)([a-z]*)(?:-preview\.([1-9]\d*))?$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^preview-([1-9]\d*)$")]
    private static partial Regex LegacyPreview();


    private readonly string? _hotfix;

    public int Major { get; }
    public int Minor { get; }
    /// <summary> The hotfix letters, empty for the release itself. </summary>
    public string Hotfix => _hotfix ?? "";
    /// <summary> The preview number, zero for the release itself. </summary>
    public int Preview { get; }

    public EngineVersion(int major, int minor, string hotfix = "", int preview = 0)
    {
        Major = major;
        Minor = minor;
        _hotfix = hotfix.Length > 0 ? hotfix : null;
        Preview = preview;
    }

    public bool IsUnknown => this == default;

    public static EngineVersion Parse(string text)
        => TryParse(text, out EngineVersion version) ? version : throw new FormatException($"'{text}' is not an engine version.");

    /// <summary> Empty text and the "0.0.1" older editors always wrote are the unknown version. The old "preview-5" style reads as "1.0-preview.5". </summary>
    public static bool TryParse(string? text, out EngineVersion version)
    {
        version = default;
        if (string.IsNullOrEmpty(text) || text == "0.0.1") return true;

        if (LegacyPreview().Match(text) is { Success: true } legacy)
        {
            version = new EngineVersion(1, 0, "", int.Parse(legacy.Groups[1].Value));
            return true;
        }

        Match match = VersionPattern().Match(text);
        if (!match.Success) return false;
        version = new EngineVersion(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value), match.Groups[3].Value,
            match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 0);
        return true;
    }

    public int CompareTo(EngineVersion other)
    {
        if (Major != other.Major) return Major.CompareTo(other.Major);
        if (Minor != other.Minor) return Minor.CompareTo(other.Minor);
        if (Hotfix.Length != other.Hotfix.Length) return Hotfix.Length.CompareTo(other.Hotfix.Length);
        int hotfix = string.CompareOrdinal(Hotfix, other.Hotfix);
        if (hotfix != 0) return hotfix;
        return PreviewRank.CompareTo(other.PreviewRank);
    }

    private int PreviewRank => Preview == 0 ? int.MaxValue : Preview;

    public static bool operator <(EngineVersion a, EngineVersion b) => a.CompareTo(b) < 0;
    public static bool operator >(EngineVersion a, EngineVersion b) => a.CompareTo(b) > 0;
    public static bool operator <=(EngineVersion a, EngineVersion b) => a.CompareTo(b) <= 0;
    public static bool operator >=(EngineVersion a, EngineVersion b) => a.CompareTo(b) >= 0;

    public override string ToString() => IsUnknown ? "" : $"{Major}.{Minor}{Hotfix}" + (Preview > 0 ? $"-preview.{Preview}" : "");
}
