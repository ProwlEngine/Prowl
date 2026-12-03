// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Prowl.Editor.Packages;

/// <summary>
/// One change to the project's packages, made completely or not at all. Before a file or folder is changed its old
/// state is put aside and written down in a journal, so a failure part way rolls everything back, and so does the
/// next start when the editor did not live to finish.
/// </summary>
/// <remarks>
/// Folders are moved rather than copied, so putting one aside and back costs nothing however big it is. A folder whose
/// old files are to be kept is put aside straight into its backup place, so committing moves nothing and a crash at
/// any point leaves those files either back where they were or in the backup. Deleting the journal is the step of
/// <see cref="Commit"/> after which the change stands.
/// </remarks>
internal sealed class PackageTransaction : IDisposable
{
    private const string JournalName = "journal.json";

    /// <summary>
    /// The file a change writes into a folder before moving it into place, holding <see cref="FolderRecord.Token"/>: the
    /// folder carries the proof that it is the change's own, so nothing outside it (a staged copy, a work folder that
    /// may be tidied away) has to survive for a roll back to tell it from one that appeared.
    /// </summary>
    internal const string PlacingTokenName = ".prowl-placing";

    private sealed class FileRecord
    {
        public string Path { get; set; } = "";

        /// <summary>Where the file's old content was put, or null when there was no file.</summary>
        public string? Copy { get; set; }

        /// <summary>
        /// What was at <see cref="Path"/> when putting it back failed, as a hash ("" for no file), so trying again
        /// leaves a file someone changed since: theirs is newer than anything the journal holds.
        /// </summary>
        public string? Left { get; set; }
    }

    private sealed class FolderRecord
    {
        public string Target { get; set; } = "";

        /// <summary>Where the folder that was at <see cref="Target"/> went, or null when there was none.</summary>
        public string? Backup { get; set; }

        /// <summary>Whether <see cref="Backup"/> is kept once committed, for files the user may want back, rather than deleted.</summary>
        public bool Kept { get; set; }

        /// <summary>
        /// Where the folder was put aside first, when it was then moved on to <see cref="Backup"/> to be kept: a crash
        /// between the two finds it here.
        /// </summary>
        public string? Aside { get; set; }

        /// <summary>
        /// Where the folder now at <see cref="Target"/> was moved from, for a folder moved whole rather than replaced
        /// (see <see cref="MoveFolder"/>): rolling back moves it back there.
        /// </summary>
        public string? MovedFrom { get; set; }

        /// <summary>
        /// A value written into the folder the change moves to <see cref="Target"/> (as <see cref="PlacingTokenName"/>),
        /// and here, before the move. It stays in the folder until the change commits: <see cref="Target"/> holding it
        /// is what makes what is there the change's to take away. Nothing else is taken for it, whatever the journal
        /// managed to write: a folder there otherwise appeared while the change ran, or is the old one a roll back
        /// already put back, and is the user's.
        /// </summary>
        public string? Token { get; set; }
    }

    // Whether the folder at the record's target is the one the change placed. A token that is there but can't be read
    // is not guessed at: the error stops this folder's roll back, which is tried again.
    private static bool PlacedByChange(FolderRecord record)
    {
        if (record.Token == null) return false;
        string path = Path.Combine(record.Target, PlacingTokenName);
        return File.Exists(path) && File.ReadAllText(path).Trim() == record.Token;
    }

    private sealed class Journal
    {
        public List<FileRecord> Files { get; set; } = [];
        public List<FolderRecord> Folders { get; set; } = [];
        public List<string> CreatedFolders { get; set; } = [];
    }

    private static readonly JsonSerializerOptions s_options = new() { WriteIndented = true };

    private readonly string _root;
    private readonly string? _scope;
    private readonly Journal _journal = new();
    private readonly Action<string>? _warn;
    private bool _finished;
    private bool _beginning;

    /// <summary>Called once, when the change has stood or been rolled back.</summary>
    public Action? Ended { get; set; }

    private PackageTransaction(string root, string? scope, Action<string>? warn)
    {
        _root = root;
        _scope = scope;
        _warn = warn;
    }

    private string JournalPath => Path.Combine(_root, JournalName);

    /// <summary>Whether a change with its journal in <paramref name="root"/> was started and never finished or rolled back.</summary>
    public static bool HasUnfinished(string root) => HoldsChange(Path.Combine(root, JournalName));

    // A journal emptied because it couldn't be deleted (see Undo) stands for a change that went back whole. One that
    // can't be read is taken for unfinished, as it may be.
    private static bool HoldsChange(string journalPath)
    {
        try
        {
            var info = new FileInfo(journalPath);
            if (!info.Exists) return false;
            if (info.Length > 512) return true;
            // "null" counts as empty, as RecoverIfInterrupted takes it.
            return JsonSerializer.Deserialize<Journal>(File.ReadAllText(journalPath), s_options)
                is { } journal && (journal.Files.Count > 0 || journal.Folders.Count > 0 || journal.CreatedFolders.Count > 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return true;
        }
    }

    /// <summary>True once the change was rolled back, whether by <see cref="Rollback"/> or by disposing without committing.</summary>
    public bool RolledBack { get; private set; }

    /// <summary>
    /// Starts a change, with its journal in <paramref name="root"/>, and puts aside <paramref name="files"/> (the
    /// manifest, the lock file and the like) straight away. Every path the change touches must be inside
    /// <paramref name="scope"/> (the project) when that is given. <paramref name="warn"/> hears of anything a roll
    /// back could not put back.
    /// </summary>
    public static PackageTransaction Begin(string root, IEnumerable<string> files, Action<string>? warn = null, string? scope = null)
    {
        if (HoldsChange(Path.Combine(root, JournalName)))
            throw new PackageException("An earlier package change did not finish and could not be rolled back. Press Try Again in the Package Manager, or reopen the project.");
        if (Directory.Exists(root)) PackageFiles.DeleteDirectory(root); // what a committed change left to clean up

        Directory.CreateDirectory(root);
        var transaction = new PackageTransaction(root, scope, warn) { _beginning = true };
        try
        {
            // The journal is written once everything is put aside: until then nothing has changed, so a start that
            // fails part way leaves no journal to be followed later, over files changed since.
            foreach (string file in files) transaction.Snapshot(file);
            transaction._beginning = false;
            transaction.Save();
        }
        catch
        {
            try { PackageFiles.DeleteDirectory(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // copies only; cleared by the next Begin
            throw;
        }
        return transaction;
    }

    /// <summary>Puts aside the file at <paramref name="path"/> as it is now, before it is written or deleted.</summary>
    public void Snapshot(string path)
    {
        ThrowIfFinished();
        string full = InScope(path);
        if (_journal.Files.Any(f => f.Path.Equals(full, StringComparison.OrdinalIgnoreCase))) return;

        string? copy = null;
        if (File.Exists(full))
        {
            copy = Path.Combine(_root, "files", _journal.Files.Count.ToString());
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            // On disk before the journal that names it, as the journal itself is: after a power cut it must not point at
            // an empty copy. Its time and read-only mark are the file's, as a plain copy keeps them, to go back with it.
            using (var from = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var to = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                from.CopyTo(to);
                to.Flush(flushToDisk: true);
            }
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(full));
            File.SetAttributes(copy, File.GetAttributes(full));
        }
        _journal.Files.Add(new FileRecord { Path = full, Copy = copy });
        if (!_beginning) Save();
    }

    /// <summary>Creates <paramref name="folder"/> and its parents if missing; rolling back takes away the ones it made, if they are empty.</summary>
    public void EnsureFolder(string folder)
    {
        ThrowIfFinished();
        var missing = new List<string>();
        for (string? f = Path.GetFullPath(folder); f != null && !Directory.Exists(f); f = Path.GetDirectoryName(f))
            missing.Add(f);
        if (missing.Count == 0) return;

        _journal.CreatedFolders.AddRange(missing);
        Save();
        Directory.CreateDirectory(folder);
    }

    /// <summary>
    /// Moves <paramref name="staged"/> to <paramref name="target"/>. A folder already there is put aside, and kept
    /// at <paramref name="keepOldAs"/> once committed when that is given.
    /// </summary>
    /// <param name="keepIf">
    /// Asked, once the old folder is put aside and nothing writes to it any more, where to keep it, or null to let it
    /// go with the change. Throwing stops the change, which puts the old folder back.
    /// </param>
    /// <param name="isNew">
    /// Whether nothing should be at <paramref name="target"/>. None is looked for, so nothing that appears there can be
    /// taken for an old folder and put aside: the move fails instead, and the roll back leaves what appeared alone.
    /// </param>
    public void ReplaceFolder(string staged, string target, string? keepOldAs = null, Func<string, string?>? keepIf = null, bool isNew = false)
    {
        ThrowIfFinished();
        string full = InScope(target);
        EnsureFolder(Path.GetDirectoryName(full)!);

        // The token goes in first: the folder at the target is known for the change's own by what it holds, whatever
        // happens to the staged folder, the work folder around it or the journal. It stays there until Commit.
        string token = Guid.NewGuid().ToString("N");
        WriteToken(staged, token);
        FolderRecord record = isNew ? Recorded(new FolderRecord { Target = full, Token = token }) : PutAside(full, keepOldAs, token);
        try
        {
            // The staged folder is the change's scratch: one left behind by a copy across volumes is tidied with the rest.
            PackageFiles.MoveDirectory(staged, full, sourceMayStay: true);
        }
        catch
        {
            // Put the old folder straight back, so the rest of the roll back finds things as the journal says. Should
            // that fail too, the roll back tries again from the journal, and the first failure is the one told.
            try
            {
                if (record.Backup != null && Directory.Exists(record.Backup) && !Directory.Exists(full))
                    PackageFiles.MoveDirectory(record.Backup, full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        KeepIfAsked(record, keepIf);
    }

    /// <summary>
    /// Moves the folder at <paramref name="from"/> to <paramref name="to"/>, where nothing may be. Rolling back moves it
    /// back. It carries a token while it moves, as a placed folder does, so a roll back takes back only the change's own.
    /// </summary>
    public void MoveFolder(string from, string to)
    {
        ThrowIfFinished();
        string source = InScope(from);
        string full = InScope(to);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"'{source}' isn't there, so it wasn't moved.");
        if (Directory.Exists(full) || File.Exists(full)) throw new IOException($"'{full}' is there already, so nothing was moved onto it.");
        EnsureFolder(Path.GetDirectoryName(full)!);

        string token = Guid.NewGuid().ToString("N");
        WriteToken(source, token);
        Recorded(new FolderRecord { Target = full, MovedFrom = source, Token = token });
        // Within the project, a rename; across volumes a copy whose source a failure part way leaves, the roll back
        // taking away the copy by its token.
        PackageFiles.MoveDirectory(source, full);
    }

    // Once the change stands the token says nothing more. One that can't be deleted (a virus scanner holding it) stays,
    // which is harmless: it is bookkeeping, never counted as a file of the package, no later change has its value, and
    // the Package Manager drops one left in a package the project commits.
    private static void RemoveToken(string folder)
    {
        string path = Path.Combine(folder, PlacingTokenName);
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                if (!File.Exists(path)) return;
                File.SetAttributes(path, FileAttributes.Normal); // a locked package's files are marked read only
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 3) System.Threading.Thread.Sleep(20 * attempt);
            }
        }
    }

    // Everything but the token first, so a delete cut short leaves what is left still known for the change's own.
    private static void DeletePlaced(string folder)
    {
        string token = Path.Combine(folder, PlacingTokenName);
        PackageFiles.SetReadOnly(folder, false);
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            if (entry.Equals(token, StringComparison.OrdinalIgnoreCase)) continue;
            // A link inside is taken away itself, never what it points at, as a recursive delete does.
            if (File.GetAttributes(entry).HasFlag(FileAttributes.Directory)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        Directory.Delete(folder, recursive: true);
    }

    // On disk before the move it vouches for, as the journal is: after a power cut the folder must not stand there
    // with an empty token, taken for one that appeared.
    private static void WriteToken(string folder, string token)
    {
        using var stream = new FileStream(Path.Combine(folder, PlacingTokenName), FileMode.Create, FileAccess.Write, FileShare.None);
        stream.Write(System.Text.Encoding.UTF8.GetBytes(token));
        stream.Flush(flushToDisk: true);
    }

    private FolderRecord Recorded(FolderRecord record)
    {
        _journal.Folders.Add(record);
        Save();
        return record;
    }

    /// <summary>
    /// Takes <paramref name="target"/> away, keeping it at <paramref name="keepAs"/> once committed when that is given,
    /// or where <paramref name="keepIf"/> says once it is put aside (see <see cref="ReplaceFolder"/>).
    /// </summary>
    public void RemoveFolder(string target, string? keepAs = null, Func<string, string?>? keepIf = null)
    {
        ThrowIfFinished();
        string full = InScope(target);
        if (!Directory.Exists(full)) return;
        KeepIfAsked(PutAside(full, keepAs, token: null), keepIf);
    }

    // Whether to keep a folder is decided once it is out of the way, so an edit saved while the change was prepared
    // counts: judged at its old place, the folder could change between the judging and the move.
    private void KeepIfAsked(FolderRecord record, Func<string, string?>? keepIf)
    {
        if (keepIf == null || record.Kept || record.Backup is not { } aside || !Directory.Exists(aside)) return;
        if (keepIf(aside) is not { } keepAs) return;
        string keep = InScope(keepAs);
        if (Directory.Exists(keep))
            throw new PackageException($"The backup folder '{keep}' already exists, so the old files were not moved there.");

        // Written down before the move, as every move is: a crash between the two finds the folder where it was put aside.
        record.Aside = aside;
        record.Backup = keep;
        record.Kept = true;
        Save();
        Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
        PackageFiles.MoveDirectory(aside, keep);
    }

    private FolderRecord PutAside(string target, string? keepAs, string? token)
    {
        bool exists = Directory.Exists(target);
        // A folder to keep goes straight to where it is kept, outside the journal folder, so tidying the journal away
        // can never take it along.
        string? keep = exists && keepAs != null ? InScope(keepAs) : null;
        if (keep != null && Directory.Exists(keep))
            throw new PackageException($"The backup folder '{keep}' already exists, so the old files were not moved there.");
        var record = new FolderRecord
        {
            Target = target,
            Backup = !exists ? null : keep ?? Path.Combine(_root, "folders", _journal.Folders.Count.ToString()),
            Kept = keep != null,
            Token = token,
        };

        // Written down before the move, so a crash between the two still knows where the folder went.
        _journal.Folders.Add(record);
        Save();
        if (record.Backup != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(record.Backup)!);
            PackageFiles.MoveDirectory(target, record.Backup);
        }
        return record;
    }

    /// <summary>
    /// Makes the change stand: the journal goes, and with it what was put aside, except the folders kept as backups,
    /// which are in their place already.
    /// </summary>
    /// <returns>Problems tidying up, which do not undo the change.</returns>
    public IReadOnlyList<string> Commit()
    {
        ThrowIfFinished();
        File.Delete(JournalPath);
        _finished = true;

        var problems = new List<string>();
        try
        {
            foreach (FolderRecord record in _journal.Folders)
            {
                // The journal is gone, so nothing needs the token in a folder the change placed.
                if (record.Token != null && Directory.Exists(record.Target)) RemoveToken(record.Target);
                if (!record.Kept || record.Backup == null || !Directory.Exists(record.Backup)) continue;
                // A locked package's files were read only; its backup is the user's to open and change.
                try { PackageFiles.SetReadOnly(record.Backup, false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    string kept = _scope != null && IsInside(record.Backup, _scope) ? Path.GetRelativePath(_scope, record.Backup).Replace('\\', '/') : record.Backup;
                    problems.Add($"The old files are kept in {kept}, but some are still read only: {ex.Message}");
                }
            }

            try { PackageFiles.DeleteDirectory(_root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // cleared by the next Begin
        }
        finally { End(); }
        return problems;
    }

    private void End()
    {
        Action? ended = Ended;
        Ended = null;
        ended?.Invoke();
    }

    /// <summary>
    /// Puts every file and folder back as it was before the change. Never throws, since it runs while another failure
    /// is on its way out: what could not be put back is reported, and the journal stays so the next start tries again.
    /// </summary>
    public void Rollback()
    {
        if (_finished) return;
        _finished = true;
        RolledBack = true;
        try
        {
            Undo(_root, _journal, _warn, _scope);
        }
        catch (AggregateException ex)
        {
            _warn?.Invoke($"{ex.Message} {string.Join(" ", ex.InnerExceptions.Select(e => e.Message))}");
        }
        catch (Exception ex)
        {
            // What could not be put back is still in the journal, which the next start rolls back.
            _warn?.Invoke(ex.Message);
        }
        finally { End(); }
    }

    public void Dispose()
    {
        if (!_finished) Rollback();
    }

    /// <summary>
    /// Rolls back a change the editor did not live to finish, if <paramref name="root"/> holds one. Returns true when
    /// there was one. <paramref name="note"/> hears of files left as they are, as changed since the roll back failed.
    /// </summary>
    /// <param name="allowed">Every path a change may touch, when given: a journal naming another is not followed.</param>
    /// <param name="allowedTarget">
    /// The folders a change may place or take away, when given: a roll back deletes what it placed, so a journal naming
    /// another (Assets/Packages itself, say) is not followed.
    /// </param>
    public static bool RecoverIfInterrupted(string root, string? scope = null, Action<string>? note = null, Func<string, bool>? allowed = null,
        Func<string, bool>? allowedTarget = null)
    {
        string journalPath = Path.Combine(root, JournalName);
        if (!File.Exists(journalPath))
        {
            if (Directory.Exists(root))
            {
                try { PackageFiles.DeleteDirectory(root); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return false;
        }

        Journal journal;
        try
        {
            journal = JsonSerializer.Deserialize<Journal>(File.ReadAllText(journalPath), s_options) ?? new Journal();
        }
        catch (JsonException ex)
        {
            throw new PackageException($"The record of an unfinished package change can't be read ({ex.Message}). Check Packages/manifest.json, its lock file and the package folders, then delete '{root}'.");
        }

        // Emptied because it couldn't be deleted once everything went back (see Undo): nothing was left to roll back.
        if (journal.Files.Count == 0 && journal.Folders.Count == 0 && journal.CreatedFolders.Count == 0)
        {
            try { PackageFiles.DeleteDirectory(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return false;
        }

        // The journal is a file on disk like any other: one naming a path outside the project, or one no package change
        // touches (a project zipped with its Library brings its journal along), is never followed.
        List<string> named = [.. journal.Files.SelectMany(f => new[] { f.Path, f.Copy })
            .Concat(journal.Folders.SelectMany(f => new[] { f.Target, f.Backup, f.Aside, f.MovedFrom })).OfType<string>()
            .Concat(journal.CreatedFolders)];
        // A folder put aside is only ever beside the journal (its own folders, or the backups next to it): one naming a
        // place elsewhere, as another package's folder, would move that onto the target.
        string aside = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))!;
        if (scope != null && named.Any(p => !IsInside(p, scope)) || allowed != null && named.Any(p => !allowed(p))
            || allowedTarget != null && journal.Folders.Any(f => !allowedTarget(f.Target) || f.MovedFrom != null && !allowedTarget(f.MovedFrom))
            || journal.Folders.SelectMany(f => new[] { f.Backup, f.Aside }).OfType<string>().Any(p => !IsInside(p, aside)))
            throw new PackageException($"The record of an unfinished package change in '{journalPath}' names files outside the project, or that no package change touches, so it was not followed. Check the project, then delete that folder.");

        Undo(root, journal, note, scope);
        return true;
    }

    internal static bool IsInside(string path, string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string within = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(within, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(within + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private string InScope(string path)
    {
        string full = Path.GetFullPath(path);
        if (_scope != null && !IsInside(full, _scope))
            throw new PackageException($"'{full}' is outside the project, so a package change may not touch it.");
        return full;
    }

    // Beside the backups (Library/PackageManager/Backups), named for the folder and the time.
    private static string AppearedFolder(string root, string target)
    {
        string stem = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)))!, "Backups",
            $"{Path.GetFileName(target)}-appeared-{DateTime.Now:yyyyMMdd-HHmmss}");
        string path = stem;
        for (int i = 2; Directory.Exists(path); i++) path = $"{stem}-{i}";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    /// <param name="note">
    /// Hears, as it happens, of what was left or kept rather than put back: a file changed by someone else since an
    /// earlier try failed, a folder that appeared meanwhile. Told even when something else then fails to go back.
    /// </param>
    /// <param name="scope">The project, when known: places told are said within it.</param>
    private static void Undo(string root, Journal journal, Action<string>? note, string? scope)
    {
        var errors = new List<Exception>();
        // What could not be put back. The journal is written again with just that, so trying again redoes nothing that
        // already went back, such as a manifest written by hand since.
        var remaining = new Journal();

        // Progress is written down as it is made, so a roll back cut short and run again redoes less. It is only that:
        // what is at a target is the change's by its token alone, so a run again over a step whose write failed finds
        // the old folder back without the token, and leaves it.
        string journalPath = Path.Combine(root, JournalName);
        void WriteDown()
        {
            try { WriteJournal(journalPath, journal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        // Newest first, so each step finds things as the one after it left them. An older step at a target whose newer
        // one failed waits with it: run now, it would find the target not as the newer step left it.
        var stuck = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = journal.Folders.Count - 1; i >= 0; i--)
        {
            FolderRecord record = journal.Folders[i];
            if (stuck.Contains(Path.GetFullPath(record.Target)))
            {
                remaining.Folders.Insert(0, record);
                continue;
            }
            try
            {
                if (record.MovedFrom is { } movedFrom)
                {
                    // Moved whole: back where it came from, unless it never got there, or a copy part way did and the
                    // source is still there.
                    if (Directory.Exists(record.Target) && PlacedByChange(record))
                    {
                        if (Directory.Exists(movedFrom)) DeletePlaced(record.Target);
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(movedFrom))!);
                            PackageFiles.MoveDirectory(record.Target, movedFrom, sourceMayStay: true);
                        }
                    }
                    if (Directory.Exists(movedFrom) && record.Token != null && File.Exists(Path.Combine(movedFrom, PlacingTokenName))
                        && File.ReadAllText(Path.Combine(movedFrom, PlacingTokenName)).Trim() == record.Token)
                        RemoveToken(movedFrom);
                    journal.Folders.RemoveAt(i);
                    WriteDown();
                    continue;
                }

                // Where the old folder went, if anywhere: a backup that is not there was never moved, and the old
                // folder is still at Target.
                string? from = record.Backup != null && Directory.Exists(record.Backup) ? record.Backup
                    : record.Aside is { } asideAt && Directory.Exists(asideAt) ? asideAt : null;
                if (Directory.Exists(record.Target))
                {
                    if (PlacedByChange(record))
                        DeletePlaced(record.Target);
                    // Not the change's: it appeared while the change ran (a copy by hand, a save that made its folder
                    // again). Left as it is, unless the old folder has to go back there, when it is kept by the backups.
                    else if (from != null)
                    {
                        string kept = AppearedFolder(root, record.Target);
                        PackageFiles.MoveDirectory(record.Target, kept);
                        string told = scope != null && IsInside(kept, scope) ? Path.GetRelativePath(scope, kept).Replace('\\', '/') : kept;
                        note?.Invoke($"'{Path.GetFileName(record.Target)}' appeared while the change ran, so it was kept in {told} as the old folder went back.");
                    }
                }
                if (from != null)
                {
                    // Its parent may have gone meanwhile (Assets/Packages deleted by hand): it is made again for the folder to go back into.
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(record.Target))!);
                    // Across volumes the source may stay once its copy is in place: the record leaves the journal next,
                    // so it is not moved again. Should that write fail, a run again keeps what went back beside the backups.
                    PackageFiles.MoveDirectory(from, record.Target, sourceMayStay: true);
                }
                // Done with: a run after this one leaves what is there alone.
                journal.Folders.RemoveAt(i);
                WriteDown();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
                remaining.Folders.Insert(0, record);
                stuck.Add(Path.GetFullPath(record.Target));
            }
        }

        for (int i = journal.Files.Count - 1; i >= 0; i--)
        {
            FileRecord record = journal.Files[i];

            // Not put back the first time, and changed since, as by a pull: what is there now is kept.
            if (record.Left != null && ContentOf(record.Path) is { } now && now != record.Left)
            {
                note?.Invoke($"{record.Path} changed after it could not be put back, so it was left as it is now.");
                journal.Files.RemoveAt(i);
                WriteDown();
                continue;
            }
            try
            {
                if (record.Copy != null && File.Exists(record.Copy))
                {
                    if (File.Exists(record.Path)) File.SetAttributes(record.Path, FileAttributes.Normal);
                    Directory.CreateDirectory(Path.GetDirectoryName(record.Path)!);
                    File.Copy(record.Copy, record.Path, overwrite: true);
                }
                else if (record.Copy == null && File.Exists(record.Path))
                {
                    File.SetAttributes(record.Path, FileAttributes.Normal);
                    File.Delete(record.Path);
                }
                // Done with, as a folder is: a run after this one never copies the old file over one changed since.
                journal.Files.RemoveAt(i);
                WriteDown();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
                record.Left = ContentOf(record.Path) ?? record.Left;
                remaining.Files.Insert(0, record);
            }
        }

        // Deepest first; only the empty ones, so nothing the change did not make is lost.
        foreach (string folder in journal.CreatedFolders.OrderByDescending(f => f.Length))
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
            }
        }

        if (errors.Count > 0)
        {
            // A folder the change made that is still there, as one holding a folder that did not go back, is looked at again too.
            remaining.CreatedFolders.AddRange(journal.CreatedFolders.Where(Directory.Exists));
            try { WriteJournal(journalPath, remaining); }
            // The journal as last written stays: its steps done are redone harmlessly, as each folder's token says what is the change's.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw new AggregateException("Some of a package change could not be put back. It is tried again with Try Again, or the next time the project opens.", errors);
        }

        // Everything is back. The journal goes first, on its own, as in Commit: one left behind would be followed again
        // later, over files changed since. If it can't be deleted, it is emptied, which counts as finished.
        try { File.Delete(journalPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { WriteJournal(journalPath, new Journal()); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
                throw new PackageException($"Everything went back, but the record of the change, '{journalPath}', couldn't be deleted or emptied ({again.Message}). Delete it, then press Try Again.", again);
            }
        }
        try { PackageFiles.DeleteDirectory(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // what was put aside; cleared by the next Begin
    }

    // What a file holds, as a hash: "" for no file, null when it can't be read.
    private static string? ContentOf(string path)
    {
        try
        {
            if (!File.Exists(path)) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(_root);
        WriteJournal(JournalPath, _journal);
    }

    // A journal write can meet the moment a virus scanner or sync client has the file open: it is tried again shortly.
    private static void WriteJournal(string path, Journal journal)
    {
        string text = JsonSerializer.Serialize(journal, s_options);
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                PackageJson.WriteAtomic(path, text);
                return;
            }
            catch (Exception ex) when (attempt < 3 && ex is IOException or UnauthorizedAccessException)
            {
                System.Threading.Thread.Sleep(50 * attempt);
            }
        }
    }

    private void ThrowIfFinished()
    {
        if (_finished) throw new InvalidOperationException("This package change has already finished.");
    }
}
