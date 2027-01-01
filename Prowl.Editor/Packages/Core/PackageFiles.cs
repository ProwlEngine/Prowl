// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

public static class PackageFiles
{
    public sealed record Limits(int MaxFiles = 50_000, long MaxTotalBytes = 2L * 1024 * 1024 * 1024, long MaxFileBytes = 1L * 1024 * 1024 * 1024)
    {
        public static readonly Limits Default = new();
    }

    // Hidden entries are skipped before mapping, so a mapped name may be hidden. Returns how many files were written.
    public static int ExtractMapped(ZipArchive archive, string destination, Func<string, string?> map, Limits? limits = null, CancellationToken cancel = default)
    {
        limits ??= Limits.Default;
        string root = Path.GetFullPath(destination);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"'{root}' is not empty.");
        Directory.CreateDirectory(root);

        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        int files = 0;
        long total = 0;
        var seen = new PortableNames();

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancel.ThrowIfCancellationRequested();
            string path = Normalize(entry.FullName);
            if (path.EndsWith('/') || path.Length == 0) continue;
            if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(s => s.StartsWith('.'))) continue;

            string? mapped = map(path);
            if (string.IsNullOrEmpty(mapped)) continue;

            string[] segments = Normalize(mapped).Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.FirstOrDefault(s => s is "." or ".." || !IsPortableName(s)) is { } unusable)
                throw new InvalidDataException($"The package has a file or folder named '{unusable}' ({entry.FullName}), which can't be stored on every system, so it was refused.");

            string target = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
            if (!target.StartsWith(rootWithSeparator, StringComparison.Ordinal))
                throw new InvalidDataException($"The archive entry '{entry.FullName}' points outside the package and was refused.");

            seen.Claim(string.Join('/', segments));
            if (++files > limits.MaxFiles)
                throw new InvalidDataException($"The package has more than {limits.MaxFiles:N0} files.");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream input = entry.Open();
            using FileStream output = File.Create(target);
            total += CopyLimited(input, output, limits.MaxFileBytes, limits.MaxTotalBytes - total, entry.FullName, cancel);
        }

        if (files == 0) throw new InvalidDataException("The archive holds no files.");
        return files;
    }

    // Names differing only in case or Unicode form are one file on Windows and macOS, a file and a folder included.
    private sealed class PortableNames
    {
        private readonly HashSet<string> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

        public void Claim(string relative)
        {
            string key = relative.Normalize(NormalizationForm.FormC).ToUpperInvariant();
            if (_folders.Contains(key) || !_files.Add(key)) Refuse(relative);
            for (int slash = key.IndexOf('/'); slash > 0; slash = key.IndexOf('/', slash + 1))
            {
                if (_files.Contains(key[..slash])) Refuse(relative);
                _folders.Add(key[..slash]);
            }
        }

        private static void Refuse(string relative)
            => throw new InvalidDataException($"The package has two files or folders whose names differ only in case or accents ('{relative}'), which some systems can't store, so it was refused.");
    }

    // Counts what is written: a crafted archive can lie about its declared sizes.
    private static long CopyLimited(Stream input, Stream output, long maxFile, long remainingTotal, string name, CancellationToken cancel)
    {
        byte[] buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            written += read;
            if (written > maxFile) throw new InvalidDataException($"'{name}' is larger than {maxFile / (1024 * 1024):N0} MB.");
            if (written > remainingTotal) throw new InvalidDataException("The package is larger than the size limit.");
            output.Write(buffer, 0, read);
        }
        return written;
    }

    private static string Normalize(string entryName)
    {
        string path = entryName.Replace('\\', '/');
        while (path.StartsWith('/')) path = path[1..];
        return path;
    }

    internal static string CommonWrapperFolder(IEnumerable<string> paths)
    {
        string? first = null;
        foreach (string path in paths)
        {
            int slash = path.IndexOf('/');
            if (slash < 0) return "";
            string head = path[..(slash + 1)];
            if (first == null) first = head;
            else if (first != head) return "";
        }
        return first ?? "";
    }

    // Leaves out bookkeeping (.meta, the marker, .DS_Store...) and .git; a user's hidden file stays so editing it counts as a change.
    public static IEnumerable<string> ContentFiles(string folder, bool includeHidden = true, bool includeMeta = false)
    {
        if (!Directory.Exists(folder)) yield break;
        foreach (string file in FilesOutsideGit(folder))
        {
            string relative = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (IsBookkeeping(folder, relative) && !(includeMeta && relative.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))) continue;
            if (!includeHidden && relative.Split('/').Any(s => s.StartsWith('.'))) continue;
            yield return relative;
        }
    }

    // A .git may be a folder (a clone) or a file (a worktree or submodule).
    private static FileSystemEnumerable<string> FilesOutsideGit(string folder)
        => new(folder, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !entry.FileName.Equals(GitName, StringComparison.OrdinalIgnoreCase) && !FileLinks.IsLink(ref entry),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !entry.FileName.Equals(GitName, StringComparison.OrdinalIgnoreCase)
                && !FileLinks.IsLink(ref entry),
        };

    private const string GitName = ".git";

    // Windows refuses these as a file or folder name, with or without an extension.
    internal static readonly HashSet<string> s_reservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // ':' would name an alternate stream on Windows.
    private static bool IsPortableName(string segment)
    {
        if (segment.IndexOfAny([':', '*', '?', '"', '<', '>', '|', '\\']) >= 0 || segment.Any(char.IsControl)) return false;
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        int dot = segment.IndexOf('.');
        return !s_reservedNames.Contains(dot < 0 ? segment : segment[..dot]);
    }

    // Files no package ships, including a save in progress ("x.prefab.tmp" beside "x.prefab") and macOS's "._x" files.
    private static bool IsBookkeeping(string folder, string relative)
    {
        string name = relative[(relative.LastIndexOf('/') + 1)..];
        if (name.StartsWith("._", StringComparison.Ordinal)) return true;
        if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) && Path.HasExtension(name[..^4]) && IsSaveInProgress(folder, relative)) return true;
        return relative.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
            || relative.Equals(FolderLock.FileName, StringComparison.OrdinalIgnoreCase)
            || relative.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)
            || name.Equals(".DS_Store", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)
            || name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSaveInProgress(string folder, string relative) => File.Exists(Path.Combine(folder, relative[..^4]));

    // .meta files are left out (importing rewrites them) and text is hashed with CRLF as LF, so git's autocrlf is not a change.
    public static string ContentHash(string folder, CancellationToken cancel = default)
        => ContentHash(folder, ContentFiles(folder), cancel);

    public static string ContentHash(string folder, IEnumerable<string> files, CancellationToken cancel = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        foreach (string relative in files.Order(StringComparer.Ordinal))
        {
            cancel.ThrowIfCancellationRequested();
            hash.AppendData(Encoding.UTF8.GetBytes(relative));
            hash.AppendData([0]);
            using (FileStream stream = File.OpenRead(Path.Combine(folder, relative)))
                AppendContent(hash, stream, buffer, cancel);
            hash.AppendData([0]);
        }
        return "sha256:" + Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    // A NUL byte this early marks a file as binary, as git does.
    private const int TextSniffBytes = 8000;

    private static void AppendContent(IncrementalHash hash, Stream stream, byte[] buffer, CancellationToken cancel)
    {
        bool? text = null;
        bool pendingCr = false;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancel.ThrowIfCancellationRequested();
            text ??= buffer.AsSpan(0, Math.Min(read, TextSniffBytes)).IndexOf((byte)0) < 0;
            if (text == false)
            {
                hash.AppendData(buffer, 0, read);
                continue;
            }

            // A CR held back from the end of the last chunk is dropped when this one starts with its LF.
            int start = 0;
            if (pendingCr)
            {
                if (buffer[0] != (byte)'\n') hash.AppendData([(byte)'\r']);
                pendingCr = false;
            }
            for (int i = 0; i < read; i++)
            {
                if (buffer[i] != (byte)'\r') continue;
                if (i + 1 == read)
                {
                    hash.AppendData(buffer, start, i - start);
                    start = read;
                    pendingCr = true;
                }
                else if (buffer[i + 1] == (byte)'\n')
                {
                    hash.AppendData(buffer, start, i - start);
                    start = i + 1;
                }
            }
            if (start < read) hash.AppendData(buffer, start, read - start);
        }
        if (pendingCr) hash.AppendData([(byte)'\r']);
    }

    // A cheap stand-in for ContentHash, only comparable within one run of the editor.
    public static string QuickFingerprint(string folder)
    {
        long count = 0, size = 0, newest = 0, files = 0;
        foreach (string relative in ContentFiles(folder))
        {
            var info = new FileInfo(Path.Combine(folder, relative));
            count++;
            size += info.Length;
            newest = Math.Max(newest, info.LastWriteTimeUtc.Ticks);
            // Summed, so the order files are listed in doesn't matter.
            files += HashCode.Combine(relative, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        return $"{count}:{size}:{newest}:{files}";
    }

    public static void DeleteDirectory(string folder)
    {
        if (!Directory.Exists(folder)) return;
        // Git writes objects read only, and on Unix a read only folder keeps its contents, so attributes are cleared top down.
        ClearReadOnly(folder);
        var entries = new FileSystemEnumerable<string>(folder, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !FileLinks.IsLink(ref entry),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !FileLinks.IsLink(ref entry),
        };
        foreach (string entry in entries) ClearReadOnly(entry);
        Directory.Delete(folder, recursive: true);
    }

    internal static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) DeleteDirectory(path); else File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void ClearReadOnly(string file)
    {
        try
        {
            FileAttributes attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
    }

    // sourceMayStay: the source is scratch, so a cross-volume copy counts as done even if the source can't be deleted.
    public static void MoveDirectory(string from, string to, bool sourceMayStay = false)
    {
        if (!string.Equals(Path.GetPathRoot(Path.GetFullPath(from)), Path.GetPathRoot(Path.GetFullPath(to)), StringComparison.OrdinalIgnoreCase))
        {
            CopyThenRename(from, to, sourceMayStay);
            return;
        }
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Move(from, to);
                return;
            }
            // One drive letter can span volumes (junctions, mounts): a cross-volume rename (EXDEV elsewhere) falls back to a copy,
            // but a missing destination parent still fails as it does on Windows.
            catch (IOException ex) when ((ex.HResult == unchecked((int)0x80070011) || !OperatingSystem.IsWindows())
                && ex is not DirectoryNotFoundException && Directory.Exists(from) && !Directory.Exists(to)
                && Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(to))))
            {
                CopyThenRename(from, to, sourceMayStay);
                return;
            }
            // A virus scanner or indexer holding a file blocks the move on Windows only briefly.
            catch (Exception ex) when (OperatingSystem.IsWindows() && IsHeld(ex) && attempt < MoveAttempts && Directory.Exists(from) && !Directory.Exists(to))
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    /// <summary>Moves a finished temporary file over a path, waiting a moment when another program holds either one.</summary>
    public static void ReplaceFile(string temp, string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && IsHeld(ex) && attempt < ReplaceAttempts && !IsReadOnly(path))
            {
                Thread.Sleep(20 * attempt);
            }
        }
    }

    private static bool IsReadOnly(string path) => new FileInfo(path) is { Exists: true, IsReadOnly: true };

    private const int MoveAttempts = 3;
    private const int ReplaceAttempts = 6;

    private static bool IsHeld(Exception ex)
        => ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 0xFFFF) is 5 or 32 or 33;

    // Copied beside the destination and renamed in, so a partial copy never stands as the folder a roll back would trust.
    private static void CopyThenRename(string from, string to, bool sourceMayStay)
    {
        string partial = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(to))!, $".{Path.GetFileName(to)}.partial");
        if (Directory.Exists(partial)) DeleteDirectory(partial);
        try { CopyDirectory(from, partial); }
        catch
        {
            TryDelete(partial);
            throw;
        }
        try { Directory.Move(partial, to); }
        catch
        {
            TryDelete(partial);
            throw;
        }
        try { DeleteDirectory(from); }
        catch (Exception ex) when (sourceMayStay && ex is IOException or UnauthorizedAccessException) { }
    }

    public static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    public static void CopyDirectory(string source, string destination, bool includeMeta = true, CancellationToken cancel = default, Func<string, bool>? leaveOut = null,
        string? skipFolder = null)
    {
        Directory.CreateDirectory(destination);
        string? skip = skipFolder == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(skipFolder));
        // A linked file is copied as its target; a linked folder is left out, as it may loop back.
        var entries = new FileSystemEnumerable<(string Path, bool IsDirectory)>(source, (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !FileLinks.IsLink(ref entry)
                && (leaveOut == null || !leaveOut(entry.FileName.ToString()))
                && (skip == null || !string.Equals(entry.ToFullPath(), skip, PathComparison)),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !(entry.IsDirectory && FileLinks.IsLink(ref entry))
                && (leaveOut == null || !leaveOut(entry.FileName.ToString()))
                && (skip == null || !string.Equals(entry.ToFullPath(), skip, PathComparison)),
        };
        foreach ((string path, bool isDirectory) in entries)
        {
            cancel.ThrowIfCancellationRequested();
            string target = Path.Combine(destination, Path.GetRelativePath(source, path));
            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            if (!includeMeta && path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(path)) continue;
            File.Copy(path, target, overwrite: true);
            ClearReadOnly(target);
        }
    }

    public static bool IsGit(string name) => name.Equals(GitName, StringComparison.OrdinalIgnoreCase);

    // GUIDs come from the replaced version's .meta at the same path, else from name and path, so every machine agrees.
    // importerFor gives null for a file whose importer uses no .meta. Folders get none either.
    public static int SeedMetaFiles(string folder, string packageName, string? previous, Func<string, (string Importer, int Version)?> importerFor)
    {
        int written = 0;

        // The asset database leaves hidden files be, so they get no .meta.
        foreach (string relative in ContentFiles(folder, includeHidden: false).ToList())
        {
            if (AssemblyDefinitionDatabase.IsEmbedded(folder, relative)) continue;
            string file = Path.Combine(folder, relative);
            if (importerFor(Path.GetExtension(file)) is { } importer && Seed(file, relative, importer)) written++;
        }
        return written;

        bool Seed(string path, string relative, (string Importer, int Version) importer)
        {
            string metaPath = MetaFile.GetMetaPath(path);
            if (File.Exists(metaPath)) return false;

            if (previous != null)
            {
                string old = MetaFile.GetMetaPath(Path.Combine(previous, relative));
                if (File.Exists(old))
                {
                    File.Copy(old, metaPath);
                    ClearReadOnly(metaPath);
                    return true;
                }
            }

            MetaFile.Write(metaPath, new MetaFileData
            {
                Guid = StableGuid(packageName, relative),
                ImporterType = importer.Importer,
                ImporterVersion = importer.Version,
            });
            return true;
        }
    }

    public static Guid StableGuid(string packageName, string relativePath)
    {
        byte[] input = Encoding.UTF8.GetBytes($"prowl-package:{packageName}:{relativePath.Replace('\\', '/')}");
        byte[] hash = SHA1.HashData(input);
        byte[] bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }
}
