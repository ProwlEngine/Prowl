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

namespace Prowl.Editor.Packages;

/// <summary>
/// File work for packages: unpacking an archive safely, fingerprinting a package's contents, its write protection
/// on disk, and the .meta files that give its assets the same GUIDs on every machine.
/// </summary>
public static class PackageFiles
{
    /// <summary>Caps on what one archive may unpack to, so a hostile or broken archive cannot fill the disk.</summary>
    public sealed record Limits(int MaxFiles = 50_000, long MaxTotalBytes = 2L * 1024 * 1024 * 1024, long MaxFileBytes = 1L * 1024 * 1024 * 1024)
    {
        public static readonly Limits Default = new();
    }

    // ================================================================
    //  Archives
    // ================================================================

    /// <summary>
    /// Unpacks the package inside <paramref name="archive"/> into <paramref name="destination"/>, which must be empty or
    /// absent. A single folder wrapping everything (as in a GitHub archive) is looked through, and only what is under
    /// <paramref name="subPath"/> is taken when one is given. Hidden files and folders (a leading '.') are left out, as
    /// the asset database ignores them too. Returns how many files were written.
    /// </summary>
    /// <exception cref="InvalidDataException">The archive escapes the destination, is over the limits, or has nothing at <paramref name="subPath"/>.</exception>
    public static int ExtractPackage(ZipArchive archive, string destination, string? subPath, Limits? limits = null, CancellationToken cancel = default)
    {
        limits ??= Limits.Default;
        string root = Path.GetFullPath(destination);
        if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
            throw new IOException($"'{root}' is not empty.");
        Directory.CreateDirectory(root);

        List<(ZipArchiveEntry Entry, string Path)> entries = [.. archive.Entries.Select(e => (e, Normalize(e.FullName)))];
        string wrapper = CommonWrapperFolder(entries.Select(e => e.Path));

        string prefix = wrapper;
        if (!string.IsNullOrEmpty(subPath))
            prefix += subPath.Trim('/') + "/";

        int files = 0;
        long total = 0;
        var seen = new PortableNames();
        string rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;

        foreach ((ZipArchiveEntry entry, string path) in entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) continue;

            string relative = path[prefix.Length..];
            if (relative.Length == 0) continue;

            string[] segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(s => s.StartsWith('.'))) continue; // .github, .gitignore, .git...
            if (segments.FirstOrDefault(s => !IsPortableName(s)) is { } unusable)
                throw new InvalidDataException($"The package has a file or folder named '{unusable}' ({entry.FullName}), which can't be stored on every system, so it was refused.");

            bool isDirectory = path.EndsWith('/');
            string target = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
            if (!target.StartsWith(rootWithSeparator, StringComparison.Ordinal) && target != root)
                throw new InvalidDataException($"The archive entry '{entry.FullName}' points outside the package and was refused.");

            if (isDirectory)
            {
                Directory.CreateDirectory(target);
                continue;
            }

            seen.Claim(string.Join('/', segments));

            if (++files > limits.MaxFiles)
                throw new InvalidDataException($"The package has more than {limits.MaxFiles:N0} files.");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using Stream input = entry.Open();
            using FileStream output = File.Create(target);
            total += CopyLimited(input, output, limits.MaxFileBytes, limits.MaxTotalBytes - total, entry.FullName, cancel);
        }

        if (files == 0)
        {
            throw new InvalidDataException(string.IsNullOrEmpty(subPath)
                ? "The archive holds no files."
                : $"The repository has no files under '{subPath}'. Check the ?path= part of the URL.");
        }
        return files;
    }

    /// <summary>
    /// Unpacks <paramref name="archive"/> into <paramref name="destination"/> (empty or absent), putting each entry where
    /// <paramref name="map"/> says or dropping it on null. Archive entries with a hidden segment are skipped before
    /// mapping; a mapped name may be hidden. Returns how many files were written.
    /// </summary>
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

    /// <summary>Unpacks one archive entry to <paramref name="target"/>, refusing it past <paramref name="maxBytes"/>. Returns the bytes written.</summary>
    public static long ExtractFile(ZipArchiveEntry entry, string target, long maxBytes, CancellationToken cancel = default)
    {
        string name = entry.FullName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        if (!IsPortableName(name) || !IsPortableName(Path.GetFileName(target)))
            throw new InvalidDataException($"The package has a file named '{name}' ({entry.FullName}), which can't be stored on every system, so it was refused.");
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using Stream input = entry.Open();
        using FileStream output = File.Create(target);
        return CopyLimited(input, output, maxBytes, maxBytes, entry.FullName, cancel);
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

    // Counts what is written rather than trusting the archive's declared sizes, which a crafted archive can lie about.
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

    /// <summary>The one folder everything sits in (with its trailing slash), or empty when there is none.</summary>
    internal static string CommonWrapperFolder(IEnumerable<string> paths)
    {
        string? first = null;
        foreach (string path in paths)
        {
            int slash = path.IndexOf('/');
            if (slash < 0) return ""; // a file at the top level
            string head = path[..(slash + 1)];
            if (first == null) first = head;
            else if (first != head) return "";
        }
        return first ?? "";
    }

    // ================================================================
    //  Content
    // ================================================================

    /// <summary>
    /// The files of a package relative to its folder, with forward slashes. What the editor, the package manager or the
    /// system writes there is left out (.meta files, the install marker and .gitignore, .DS_Store and the like), and so
    /// is a clone's .git, which is git's, not walked at all; a hidden file the user added is kept unless
    /// <paramref name="includeHidden"/> is false, so a change to it counts as an edit.
    /// </summary>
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

    // Every file under folder but those of a .git (a clone's folder, or a worktree's or submodule's file), as
    // Directory.EnumerateFiles lists them otherwise.
    private static FileSystemEnumerable<string> FilesOutsideGit(string folder)
        => new(folder, (ref FileSystemEntry entry) => entry.ToFullPath(),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => !entry.FileName.Equals(GitName, StringComparison.OrdinalIgnoreCase),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory && !entry.FileName.Equals(GitName, StringComparison.OrdinalIgnoreCase),
        };

    private const string GitName = ".git";

    private static readonly HashSet<string> s_reservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    // A name every system can store: no characters Windows refuses (':' would name an alternate stream there), no
    // device name, no trailing dot or space.
    private static bool IsPortableName(string segment)
    {
        if (segment.IndexOfAny([':', '*', '?', '"', '<', '>', '|', '\\']) >= 0 || segment.Any(char.IsControl)) return false;
        if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
        int dot = segment.IndexOf('.');
        return !s_reservedNames.Contains(dot < 0 ? segment : segment[..dot]);
    }

    // Files no package ships: written beside its own by the asset database, the package manager or the system, as
    // well as the temporary file of a save in progress ("x.prefab.tmp" beside "x.prefab") and macOS's "._x" companions.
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

    /// <summary>
    /// A hash of the package's content files, their paths and bytes. .meta files are left out, since importing rewrites
    /// them. Text files are hashed with CRLF read as LF, so a checkout that converts line endings (git's autocrlf) does
    /// not count as a change. Two folders with the same hash hold the same package content.
    /// </summary>
    public static string ContentHash(string folder, CancellationToken cancel = default)
        => ContentHash(folder, ContentFiles(folder), cancel);

    /// <summary>The content hash of <paramref name="files"/>, paths relative to <paramref name="folder"/>.</summary>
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

    // How far into a file to look for a NUL byte, which marks it as binary, as git does.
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

    /// <summary>
    /// A cheap stand-in for <see cref="ContentHash"/>: it changes whenever a file is added, removed, renamed, resized or
    /// rewritten. Only comparable within one run of the editor.
    /// </summary>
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

    // ================================================================
    //  Deleting
    // ================================================================

    /// <summary>Deletes a folder, read only files and folders included (git writes its objects read only).</summary>
    public static void DeleteDirectory(string folder)
    {
        if (!Directory.Exists(folder)) return;
        // A read only folder keeps what is in it from being deleted on Unix, so folders are cleared first, from the top.
        ClearReadOnly(folder);
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            ClearReadOnly(entry);
        Directory.Delete(folder, recursive: true);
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

    /// <summary>Moves a folder, in one step on the same drive (so a file in use fails it cleanly), else by copying and deleting.</summary>
    /// <param name="sourceMayStay">
    /// Whether the source is scratch, tidied later anyway: a copy across volumes that is in place then counts as the
    /// move done, even if the source can't be deleted (a virus scanner holding a fresh file, say).
    /// </param>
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
            // A junction or a mounted folder can put two paths with the same drive letter on different volumes. Windows
            // says so by its code; elsewhere a failed rename (EXDEV across mounts) is tried as a copy, which fails cleanly
            // in turn if the trouble was something else.
            // A destination whose parent is missing fails here as it does on Windows, rather than becoming a copy that makes it.
            catch (IOException ex) when ((ex.HResult == unchecked((int)0x80070011) || !OperatingSystem.IsWindows())
                && ex is not DirectoryNotFoundException && Directory.Exists(from) && !Directory.Exists(to)
                && Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(to))))
            {
                CopyThenRename(from, to, sourceMayStay);
                return;
            }
            // Windows refuses to move a folder while anything inside it is open. A virus scanner or the search indexer
            // lets go in a moment, so it's tried again shortly.
            catch (Exception ex) when (OperatingSystem.IsWindows() && IsHeld(ex) && attempt < MoveAttempts && Directory.Exists(from) && !Directory.Exists(to))
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    private const int MoveAttempts = 3;

    // Access denied, a sharing or a lock violation: what a rename meets when something has a file or folder inside open.
    private static bool IsHeld(Exception ex)
        => ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 0xFFFF) is 5 or 32 or 33;

    // Across volumes a move is a copy: made beside the destination and renamed into place, so a copy that fails part
    // way never stands as the folder (a roll back would take it for whole), and the source goes only once the copy is.
    private static void CopyThenRename(string from, string to, bool sourceMayStay)
    {
        string partial = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(to))!, $".{Path.GetFileName(to)}.partial");
        if (Directory.Exists(partial)) DeleteDirectory(partial);
        try { CopyDirectory(from, partial); }
        catch
        {
            // Not left beside the destination, where nothing else would tidy it.
            try { if (Directory.Exists(partial)) DeleteDirectory(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        try { Directory.Move(partial, to); }
        catch
        {
            try { if (Directory.Exists(partial)) DeleteDirectory(partial); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
        try { DeleteDirectory(from); }
        catch (Exception ex) when (sourceMayStay && ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>How paths compare on this system: without case on Windows and macOS, whose file systems ignore it.</summary>
    public static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>Copies a folder's files and subfolders (hidden ones included, but for <paramref name="leaveOut"/>) into <paramref name="destination"/>, writable.</summary>
    /// <param name="leaveOut">
    /// Names of files and folders not copied, a folder's content included, which isn't even walked: <see cref="IsGit"/>
    /// for a clone's history, say. Everything is copied without.
    /// </param>
    /// <param name="skipFolder">A folder under <paramref name="source"/> not copied, such as a project kept inside a package repository.</param>
    public static void CopyDirectory(string source, string destination, bool includeMeta = true, CancellationToken cancel = default, Func<string, bool>? leaveOut = null,
        string? skipFolder = null)
    {
        Directory.CreateDirectory(destination);
        string? skip = skipFolder == null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(skipFolder));
        // Breadth first, so each folder is listed, and made, before what is in it.
        // A linked file is copied as the file it points at; a linked folder is left out, as it may loop back.
        var entries = new FileSystemEnumerable<(string Path, bool IsDirectory)>(source, (ref FileSystemEntry entry) => (entry.ToFullPath(), entry.IsDirectory),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref FileSystemEntry entry) => (entry.Attributes & FileAttributes.ReparsePoint) == 0
                && (leaveOut == null || !leaveOut(entry.FileName.ToString()))
                && (skip == null || !string.Equals(entry.ToFullPath(), skip, PathComparison)),
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !(entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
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
            if (!File.Exists(path)) continue; // a link to nothing
            File.Copy(path, target, overwrite: true);
            ClearReadOnly(target);
        }
    }

    /// <summary>Whether a file or folder name is a .git: a clone's history, or a worktree's or submodule's pointer to it.</summary>
    public static bool IsGit(string name) => name.Equals(GitName, StringComparison.OrdinalIgnoreCase);

    // ================================================================
    //  Meta files
    // ================================================================

    /// <summary>
    /// Gives every file and folder of a freshly unpacked package a .meta, unless the package shipped one. The GUID comes
    /// from <paramref name="previous"/> (the version being replaced) when it had the same path, so references survive an
    /// update; otherwise it is derived from the package name and path, so every machine that installs the package gives
    /// its assets the same GUIDs and references to them hold across a team.
    /// </summary>
    /// <param name="importerFor">The importer type name and version the asset database uses for an extension.</param>
    public static int SeedMetaFiles(string folder, string packageName, string? previous, Func<string, (string Importer, int Version)> importerFor)
    {
        int written = 0;
        foreach (string dir in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(folder, dir).Replace('\\', '/');
            if (relative.Split('/').Any(s => s.StartsWith('.'))) continue;
            if (Seed(dir, relative, ("DefaultImporter", 1))) written++;
        }

        // The asset database leaves hidden files be, so they get no .meta.
        foreach (string relative in ContentFiles(folder, includeHidden: false).ToList())
        {
            string file = Path.Combine(folder, relative);
            if (Seed(file, relative, importerFor(Path.GetExtension(file)))) written++;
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

    /// <summary>A name based (version 5 style) GUID for a path inside a package: the same inputs give the same GUID on every machine.</summary>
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
