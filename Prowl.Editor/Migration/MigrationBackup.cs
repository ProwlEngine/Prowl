// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

using Prowl.Editor.Packages;
using Prowl.Editor.Projects;
using Prowl.Runtime;

namespace Prowl.Editor.Migration;

/// <summary> The originals of the files a migration changes, which can be put back if it doesn't finish. </summary>
internal sealed class MigrationBackup
{
    // Lists the files the migration writes, and is deleted once it ends, so a backup that still has one is of a migration
    // that was cut short. Each line is "created" or "changed", the hash of what was written and the file's path.
    internal const string JournalName = "unfinished-migration.journal";

    // The hash is empty while the file is being written, and for a file that was deleted.
    private readonly Dictionary<string, (bool Created, string Hash)> _written = [];
    private readonly Project _project;
    private readonly string _journalPath;

    /// <summary> Where the originals are, by their path in the project. </summary>
    public string Folder { get; }

    private MigrationBackup(Project project, string folder)
    {
        _project = project;
        Folder = folder;
        _journalPath = Path.Combine(folder, JournalName);
    }

    /// <summary> Starts an empty backup in a new folder in the project's Backups folder. </summary>
    public static MigrationBackup Start(Project project)
    {
        string version = project.Version.IsUnknown ? "unknown" : project.Version.ToString();
        var backup = new MigrationBackup(project, Path.Combine(project.BackupsPath, string.Create(CultureInfo.InvariantCulture, $"{project.Name}_{version}_{DateTime.Now:yyyyMMdd_HHmmss_fff}")));
        Directory.CreateDirectory(backup.Folder);
        foreach (string file in Directory.EnumerateFiles(project.RootPath, "*.prowl")) backup.Copy(file);
        File.WriteAllText(backup._journalPath, "");
        return backup;
    }

    /// <summary> Whether a migration of the project was cut short, or is still running in another editor. </summary>
    public static bool AnyUnfinished(Project project)
        => Directory.Exists(project.BackupsPath) && Directory.EnumerateDirectories(project.BackupsPath).Any(folder => File.Exists(Path.Combine(folder, JournalName)));

    /// <summary> The backups of the project's migrations that were cut short, such as by the editor crashing. Only call this while holding the migration lock. </summary>
    public static List<MigrationBackup> FindUnfinished(Project project)
    {
        var unfinished = new List<MigrationBackup>();
        if (!Directory.Exists(project.BackupsPath)) return unfinished;

        foreach (string folder in Directory.EnumerateDirectories(project.BackupsPath))
        {
            var backup = new MigrationBackup(project, folder);
            if (!File.Exists(backup._journalPath)) continue;
            backup.ReadJournal();
            unfinished.Add(backup);
        }
        return unfinished;
    }

    private void ReadJournal()
    {
        // The last item is empty, or a line that was only partly written, whose file had not been touched yet.
        foreach (string line in File.ReadAllText(_journalPath).Split('\n')[..^1])
        {
            if (line.Split('|', 3) is [string kind, string hash, string file])
                _written[file] = (kind == "created", hash);
        }
    }

    /// <summary> Whether the project still has the version it had when the migration started. A migration changes it last. </summary>
    public bool IsProjectStillOld
    {
        get
        {
            (_, _, string oldVersion, int? oldSteps) = Project.ReadProwlFile(Folder);
            (_, _, string version, int? steps) = Project.ReadProwlFile(_project.RootPath);
            return version == oldVersion && steps == oldSteps;
        }
    }

    /// <summary> Runs write, which creates, changes or deletes the file, so that <see cref="Undo"/> can put the file back. </summary>
    public void Write(string path, Action write)
    {
        string file = Path.GetRelativePath(_project.RootPath, path);
        bool created;
        if (_written.TryGetValue(file, out (bool Created, string Hash) entry))
        {
            created = entry.Created; // An earlier step wrote the file, and its original is already kept
        }
        else
        {
            created = !File.Exists(path);
            if (!created) Copy(path);
        }

        Record(file, created, "");
        try { write(); }
        finally { Record(file, created, HashFile(path)); }
    }

    private void Copy(string path)
    {
        string copy = Path.Combine(Folder, Path.GetRelativePath(_project.RootPath, path));
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.Copy(path, copy);
        File.SetAttributes(copy, FileAttributes.Normal); // A read-only file would make the backup awkward to delete
    }

    private void Record(string file, bool created, string hash)
    {
        _written[file] = (created, hash);
        File.AppendAllText(_journalPath, $"{(created ? "created" : "changed")}|{hash}|{file}\n");
    }

    /// <summary>
    /// Puts every file back as it was before the migration. A file that something else changed since the migration wrote
    /// it is copied to a folder beside the backup first.
    /// </summary>
    /// <exception cref="InvalidOperationException"> Some files could not be put back, in which case undo can be tried again, or the backup lists a file outside the project. </exception>
    public void Undo()
    {
        // Checked before changing anything, as the project may have come from someone else
        if (_written.Keys.FirstOrDefault(file => !Project.IsInside(Path.Combine(_project.RootPath, file), _project.RootPath, PackageFiles.PathComparison)) is { } outside)
            throw new InvalidOperationException($"The last migration of '{_project.Name}' can not be undone, as {Folder} lists a file outside the project: {outside}. Move that folder out of the project to open it without undoing the migration.");

        string editedFolder = Folder + "_edited";
        var failed = new List<string>();
        int edited = 0;
        foreach ((string file, (bool created, string writtenHash)) in _written)
        {
            string path = Path.Combine(_project.RootPath, file);
            string original = Path.Combine(Folder, file);
            try
            {
                string hash = HashFile(path);
                if (created ? hash == "" : hash == HashFile(original) && hash != "") continue;

                if (hash != "" && hash != writtenHash)
                {
                    KeepEdited(path, Path.Combine(editedFolder, file));
                    edited++;
                }

                if (created) File.Delete(path);
                else Restore(original, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(file);
                Debug.LogError($"Could not put {file} back as it was before the migration: {ex.Message}");
            }
        }

        if (edited > 0)
            Debug.LogWarning($"{edited} files may have been edited since the migration of '{_project.Name}' was cut short, so they were copied to {editedFolder} before being put back.");
        if (failed.Count > 0)
            throw new InvalidOperationException($"{failed.Count} files could not be put back as they were before the migration, such as {failed[0]}. Check that they are not read-only or in use, then open the project again to retry. The originals are in {Folder}.");
    }

    // Never replaces a copy kept by an earlier try, as the file may only have been partly put back since.
    private static void KeepEdited(string path, string copy)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        string free = copy;
        for (int i = 2; File.Exists(free); i++)
            free = Path.Combine(Path.GetDirectoryName(copy)!, string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(copy)} ({i}){Path.GetExtension(copy)}"));
        File.Copy(path, free);
    }

    // Renamed into place, so that being cut short never leaves part of a file.
    private static void Restore(string original, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        try
        {
            File.Copy(original, temp, overwrite: true);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary> Ends the migration, after which it can no longer be undone automatically. The originals are deleted unless keep is true. </summary>
    public void Finish(bool keep)
    {
        try
        {
            File.Delete(_journalPath);
            if (keep) return;
            Directory.Delete(Folder, recursive: true);
            if (!Directory.EnumerateFileSystemEntries(_project.BackupsPath).Any()) Directory.Delete(_project.BackupsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"Could not clean up {Folder}: {ex.Message}");
        }
    }

    // Empty when there is no file.
    private static string HashFile(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
