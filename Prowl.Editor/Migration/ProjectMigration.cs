// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

using Prowl.Echo;
using Prowl.Editor.Projects;
using Prowl.Runtime;

namespace Prowl.Editor.Migration;

/// <summary> What a migration keeps of the files it changes. </summary>
public enum MigrationBackupMethod
{
    /// <summary> The original of each file that changes is kept in the project's Backups folder. </summary>
    [InspectorName("Minimal", LocalizationKey = "launcher.migrate_backup_minimal")]
    Minimal,
    /// <summary> Nothing is kept. </summary>
    [InspectorName("None", LocalizationKey = "launcher.migrate_backup_none")]
    None,
}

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
    /// Runs every pending step, then drops the import caches so everything reimports. Unless backup is None, the
    /// original of each file a step changes is kept in a new folder in the project's Backups folder, which can be copied
    /// back over the project. The project records each step as it finishes, so a failed migration resumes from the step
    /// that failed. To undo a migration that was resumed, copy back the backup of every attempt, newest first.
    /// </summary>
    /// <remarks> A source-installed package's content files are left for its source to change; their .meta files are migrated. </remarks>
    /// <exception cref="InvalidOperationException"> The project is from a newer version, is already being migrated, or a step failed. </exception>
    public static void Migrate(Project project, MigrationBackupMethod backup = MigrationBackupMethod.Minimal)
    {
        using IDisposable migrationLock = Lock(project);
        project.Reload(); // Another editor may have migrated it since it was opened

        if (project.IsFromNewerEngine)
            throw new InvalidOperationException($"'{project.Name}' was saved with {project.Version}, which is newer than {Project.CurrentVersion}.");

        List<(MigrationRelease Release, int Index)> pending = PendingSteps(project);
        var context = new MigrationContext(project);
        if (pending.Count > 0)
        {
            string? backupPath = backup == MigrationBackupMethod.Minimal ? context.StartBackup() : null;
            if (backupPath != null)
                Debug.Log($"Backing up the files that change in '{project.Name}' to {backupPath}");

            try
            {
                foreach ((MigrationRelease release, int index) in pending)
                {
                    MigrationStep step = release.Steps[index];
                    int before = context.ChangedFiles.Count;
                    context.BeginStep(release.Version, index);
                    step.Run(context);
                    context.EndStep();
                    project.MarkMigrated(release.Version, index + 1);
                    Debug.Log($"Migration {release.Version} '{step.Name}': {context.ChangedFiles.Count - before} files changed.");
                }
            }
            catch (Exception ex)
            {
                string originals = backupPath != null ? $" The originals of the files changed so far are in {backupPath}." : "";
                throw new InvalidOperationException($"{ex.Message.TrimEnd('.')}. '{project.Name}' may be partly migrated. Migrate it again to continue from where it stopped.{originals}", ex);
            }

            DeleteDirectory(project.CachePath);
            DeleteDirectory(project.ThumbnailsPath);
            if (File.Exists(project.MetadataDbPath)) File.Delete(project.MetadataDbPath);
        }

        foreach ((string package, HashSet<string> files) in context.HeldPackages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            Debug.LogWarning($"{package} is installed from a source, so its {files.Count} files in a format from before {Project.CurrentVersion} were left as they are. " +
                $"Update it to a version made for {Project.CurrentVersion}, or ask its author for one.");

        project.MarkCurrent();
        Debug.Log($"Migrated '{project.Name}' to {Project.CurrentVersion}, {pending.Count} steps.");
    }

    /// <summary> Stops every other editor from migrating the project until the result is disposed. </summary>
    /// <exception cref="InvalidOperationException"> The project is already being migrated. </exception>
    internal static IDisposable Lock(Project project)
    {
        Directory.CreateDirectory(project.LibraryPath);
        // Never deleted, as another editor could then lock the deleted file while a third locks a new one.
        string path = Path.Combine(project.LibraryPath, "migration.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new InvalidOperationException($"'{project.Name}' is already being migrated by another editor.", ex); }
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

    /// <summary> Packages installed from a source, by name, with the content files of theirs a step would have changed but left. </summary>
    public Dictionary<string, HashSet<string>> HeldPackages { get; } = new(StringComparer.OrdinalIgnoreCase);

    public MigrationContext(Project project) => Project = project;

    // Null when nothing is backed up.
    private string? _backupPath;

    /// <summary> Starts keeping the original of every file that is changed from here on, and returns the folder they go in. </summary>
    internal string StartBackup()
    {
        string version = Project.Version.IsUnknown ? "unknown" : Project.Version.ToString();
        // A resumed migration gets a folder of its own, so it can't mix with the originals from the earlier attempt.
        _backupPath = Path.Combine(Project.BackupsPath, string.Create(CultureInfo.InvariantCulture, $"{Project.Name}_{version}_{DateTime.Now:yyyyMMdd_HHmmss_fff}"));
        Directory.CreateDirectory(_backupPath);
        foreach (string file in Directory.EnumerateFiles(Project.RootPath, "*.prowl")) Backup(file);
        // The journal of a failed step says which files are already converted, which is still true of the copies kept here.
        foreach (string file in Directory.EnumerateFiles(Project.LibraryPath, "migration-*.journal")) Backup(file);
        return _backupPath;
    }

    /// <summary> Keeps a copy of the file as it is now in the backup, unless it already has one. Does nothing if no backup was started or the file does not exist. </summary>
    private void Backup(string path)
    {
        if (_backupPath == null || !File.Exists(path)) return;
        string copy = Path.Combine(_backupPath, Path.GetRelativePath(Project.RootPath, path));
        if (File.Exists(copy)) return; // An earlier step changed the file, and its original is already kept
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(path, copy);
        File.SetAttributes(copy, FileAttributes.Normal); // A read-only file would make the backup awkward to delete
    }

    // Files a step already converted before it failed, so resuming it does not convert them twice. Each has the passes
    // that wrote it, since one step may rewrite a file in several, and the hash of what the last of them wrote. A file
    // that no longer matches its hash was changed since, such as by restoring a backup, and has to be converted again.
    private readonly Dictionary<string, (HashSet<int> Passes, string Hash)> _resumed = [];
    private string? _journalPath;
    private int _pass;

    internal void BeginStep(EngineVersion version, int index)
    {
        _journalPath = Path.Combine(Project.LibraryPath, $"migration-{version}-{index}.journal");
        _pass = 0;
        _resumed.Clear();
        if (!File.Exists(_journalPath)) return;

        foreach (string line in File.ReadLines(_journalPath))
        {
            if (line.Split('|', 3) is not [string hash, string passText, string file] || !int.TryParse(passText, CultureInfo.InvariantCulture, out int pass)) continue;
            HashSet<int> passes = _resumed.TryGetValue(file, out (HashSet<int> Passes, string Hash) entry) ? entry.Passes : [];
            passes.RemoveWhere(p => p > pass); // The file was converted from the start again, so later passes no longer count
            passes.Add(pass);
            _resumed[file] = (passes, hash);
        }
    }

    internal void EndStep()
    {
        if (_journalPath != null && File.Exists(_journalPath)) File.Delete(_journalPath);
        _journalPath = null;
    }

    private bool Converted(string path)
        => _journalPath != null && _resumed.TryGetValue(Path.GetRelativePath(Project.RootPath, path), out (HashSet<int> Passes, string Hash) entry)
            && entry.Passes.Contains(_pass) && entry.Hash == HashFile(path);

    private void Record(string path)
    {
        ChangedFiles.Add(path);
        if (_journalPath == null) return;
        Directory.CreateDirectory(Project.LibraryPath);
        File.AppendAllText(_journalPath, string.Create(CultureInfo.InvariantCulture, $"{HashFile(path)}|{_pass}|{Path.GetRelativePath(Project.RootPath, path)}\n"));
    }

    // Empty for a file the step deleted.
    private static string HashFile(string path)
    {
        if (!File.Exists(path)) return "";
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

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
        _pass++;
        foreach (string metaPath in MetaFiles())
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            string importer = ShortName(meta.ImporterType);
            bool binary = s_echoBinaryImporters.Contains(importer);
            if (!binary && !s_echoTextImporters.Contains(importer)) continue;

            string path = metaPath[..^".meta".Length];
            if (!File.Exists(path) || Converted(path)) continue;

            EchoObject echo = binary ? EchoObject.ReadFromBinary(new FileInfo(path)) : EchoObject.ReadFromString(File.ReadAllText(path));
            if (convert(meta.Guid, echo) is not { } result) continue;

            if (binary) Write(path, () => result.WriteToBinary(new FileInfo(path)));
            else Write(path, () => File.WriteAllText(path, result.WriteToString()));
        }
    }

    public void RewriteMetaSettings(Func<EchoObject, EchoObject?> convert)
    {
        _pass++;
        foreach (string metaPath in MetaFiles())
        {
            if (Converted(metaPath)) continue;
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
        _pass++;
        foreach (string metaPath in MetaFiles())
        {
            if (Converted(metaPath)) continue;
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
        _pass++;
        foreach (string path in Directory.EnumerateFiles(Project.ProjectSettingsPath, "*.yaml"))
        {
            if (Converted(path)) continue;
            if (convert(EchoObject.ReadFromYaml(File.ReadAllText(path))) is not { } result) continue;
            Write(path, () => File.WriteAllText(path, result.WriteToYaml()));
        }
    }

    /// <summary> Runs convert on the text of every asset with one of the extensions, like ".shader". </summary>
    public void RewriteText(Func<string, string> convert, params string[] extensions)
    {
        _pass++;
        foreach (string path in AssetFiles(extensions))
        {
            if (Converted(path)) continue;
            string source = File.ReadAllText(path);
            string result = convert(source);
            if (result == source) continue;
            Write(path, () => File.WriteAllText(path, result));
        }
    }

    /// <summary> Every asset with one of the extensions, like ".shader". </summary>
    public IEnumerable<string> AssetFiles(params string[] extensions)
        => Project.EnumerateContent()
            .Where(path => extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    private IEnumerable<string> MetaFiles()
        => Project.EnumerateContent("*.meta").Order(StringComparer.Ordinal);

    /// <summary>
    /// Changes or deletes a file for a step, keeping its original in the backup. Every change a step makes must go through
    /// here. A source-installed package's content file is left alone and noted against the package instead.
    /// </summary>
    public void Write(string path, Action write)
    {
        if (SourcePackageOf(path) is { } package && !path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
        {
            if (!HeldPackages.TryGetValue(package, out HashSet<string>? files))
                HeldPackages[package] = files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            files.Add(path);
            return;
        }
        Backup(path);
        write();
        Record(path);
    }

    private string? SourcePackageOf(string path)
        => Project.PackageNameOf(Project.GetAssetPath(path) ?? "") is { } name
            && Packages.PackageMarker.Read(Path.Combine(Project.PackagesPath, name)) != null ? name : null;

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
            version = new EngineVersion(1, 0, "", int.Parse(legacy.Groups[1].Value, CultureInfo.InvariantCulture));
            return true;
        }

        Match match = VersionPattern().Match(text);
        if (!match.Success) return false;
        version = new EngineVersion(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture), match.Groups[3].Value,
            match.Groups[4].Success ? int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture) : 0);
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
