// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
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
    /// <summary> Nothing is kept once the migration finishes. </summary>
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
    /// Runs every pending step, then drops the import caches so everything reimports. If a step fails, every file is put
    /// back as it was. Unless backup is None, the original of each file that changes is kept in a new folder in the
    /// project's Backups folder, which can be copied back over the project.
    /// </summary>
    /// <remarks> A source-installed package's content files are left for its source to change; their .meta files are migrated. </remarks>
    /// <exception cref="InvalidOperationException"> The project is from a newer version, is already being migrated, or a step failed. </exception>
    public static void Migrate(Project project, MigrationBackupMethod backup = MigrationBackupMethod.Minimal)
    {
        using IDisposable migrationLock = Lock(project);
        UndoUnfinishedLocked(project);
        project.Reload(); // Another editor may have migrated it since it was opened

        if (project.IsFromNewerEngine)
            throw new InvalidOperationException($"'{project.Name}' was saved with {project.Version}, which is newer than {Project.CurrentVersion}.");

        List<(MigrationRelease Release, int Index)> pending = PendingSteps(project);
        if (pending.Count == 0)
        {
            project.MarkCurrent();
            return;
        }

        MigrationBackup originals = MigrationBackup.Start(project);
        var context = new MigrationContext(project, originals);
        try
        {
            foreach ((MigrationRelease release, int index) in pending)
            {
                MigrationStep step = release.Steps[index];
                int before = context.ChangedFiles.Count;
                step.Run(context);
                Debug.Log($"Migration {release.Version} '{step.Name}': {context.ChangedFiles.Count - before} files changed.");
            }

            DeleteDirectory(project.CachePath);
            DeleteDirectory(project.ThumbnailsPath);
            if (File.Exists(project.MetadataDbPath)) File.Delete(project.MetadataDbPath);

            project.MarkCurrent(); // Last, as this is what makes the migration count as finished
        }
        catch (Exception ex)
        {
            string reason = context.CurrentFile is { } file
                ? $"Could not migrate {Path.GetRelativePath(project.RootPath, file)}: {ex.Message.TrimEnd('.')}. Fix or remove that file, then migrate again."
                : $"Could not migrate '{project.Name}': {ex.Message.TrimEnd('.')}.";

            try { originals.Undo(); }
            catch (InvalidOperationException undoError) { throw new InvalidOperationException($"{reason} {undoError.Message}", ex); }
            originals.Finish(keep: false);
            project.Reload();
            throw new InvalidOperationException($"{reason} The project was left as it was.", ex);
        }

        bool keep = backup != MigrationBackupMethod.None;
        originals.Finish(keep);

        foreach ((string package, HashSet<string> files) in context.HeldPackages.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            Debug.LogWarning($"{package} is installed from a source, so its {files.Count} files in a format from before {Project.CurrentVersion} were left as they are. " +
                $"Update it to a version made for {Project.CurrentVersion}, or ask its author for one.");

        string kept = keep ? $" The originals of the files that changed are in {originals.Folder}." : "";
        Debug.Log($"Migrated '{project.Name}' to {Project.CurrentVersion}, {pending.Count} steps.{kept}");
    }

    /// <summary> Puts the project back as it was if its last migration was cut short, such as by the editor crashing. </summary>
    /// <exception cref="InvalidOperationException"> The project is being migrated by another editor, or some files could not be put back. </exception>
    internal static void UndoUnfinished(Project project)
    {
        if (!MigrationBackup.AnyUnfinished(project)) return;
        using IDisposable migrationLock = Lock(project);
        UndoUnfinishedLocked(project);
    }

    private static void UndoUnfinishedLocked(Project project)
    {
        foreach (MigrationBackup unfinished in MigrationBackup.FindUnfinished(project))
        {
            // It may have been cut short right after it finished changing the project
            if (!unfinished.IsProjectStillOld)
            {
                unfinished.Finish(keep: true);
                continue;
            }
            unfinished.Undo();
            unfinished.Finish(keep: false);
            Debug.LogWarning($"The last migration of '{project.Name}' was cut short, so the project was put back as it was before it.");
        }
    }

    /// <summary> Stops every other editor from migrating the project until the result is disposed. </summary>
    /// <exception cref="InvalidOperationException"> The project could not be locked, usually because it is already being migrated. </exception>
    internal static IDisposable Lock(Project project)
    {
        Directory.CreateDirectory(project.LibraryPath);
        // Never deleted, as another editor could then lock the deleted file while a third locks a new one.
        string path = Path.Combine(project.LibraryPath, "migration.lock");
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Could not lock '{project.Name}' for migration, so another editor may be migrating it. {ex.Message}", ex);
        }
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
/// the step is written.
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

    private readonly MigrationBackup? _backup;

    /// <param name="project"> The project to change. </param>
    /// <param name="backup"> Where the originals of the files that change go, or null to not keep them. </param>
    internal MigrationContext(Project project, MigrationBackup? backup = null)
    {
        Project = project;
        _backup = backup;
    }

    /// <summary> The file being worked on, or null between files. </summary>
    internal string? CurrentFile { get; private set; }

    // Goes through the files, keeping CurrentFile up to date. It keeps its value when a file fails, to report which one it was.
    private IEnumerable<string> Each(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            CurrentFile = path;
            yield return path;
        }
        CurrentFile = null;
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
        foreach (string metaPath in MetaFiles())
        {
            MetaFileData meta = MetaFile.Read(metaPath);
            string importer = ShortName(meta.ImporterType);
            bool binary = s_echoBinaryImporters.Contains(importer);
            if (!binary && !s_echoTextImporters.Contains(importer)) continue;

            string path = metaPath[..^".meta".Length];
            if (!File.Exists(path)) continue;

            CurrentFile = path;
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
        foreach (string path in Each(Directory.EnumerateFiles(Project.ProjectSettingsPath, "*.yaml")))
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

    /// <summary> Every asset with one of the extensions, like ".shader". </summary>
    public IEnumerable<string> AssetFiles(params string[] extensions)
        => Each(Project.EnumerateContent()
            .Where(path => extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))));

    private IEnumerable<string> MetaFiles()
        => Each(Project.EnumerateContent("*.meta").Order(StringComparer.Ordinal));

    /// <summary>
    /// Creates, changes or deletes a file for a step. Every change a step makes must go through here, or it can't be
    /// undone. A source-installed package's content file is left alone and noted against the package instead.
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

        string? outer = CurrentFile;
        CurrentFile = path;
        if (_backup != null) _backup.Write(path, write);
        else write();
        ChangedFiles.Add(path);
        CurrentFile = outer;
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
