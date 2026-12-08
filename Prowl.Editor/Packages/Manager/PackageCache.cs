// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace Prowl.Editor.Packages;

/// <summary>
/// Per-user store of package archives exactly as downloaded, named by SHA-256, with an index from
/// (scheme, spec, resolved) to that hash. Not the source of truth: the lock file and its hashes are.
/// </summary>
internal sealed class PackageCache
{
    public const string EnvironmentVariable = "PROWL_PACKAGE_CACHE";

    /// <summary>The most the cache keeps. Older archives go first, never ones the open project's lock names.</summary>
    public const long DefaultMaxBytes = 50L * 1024 * 1024 * 1024;

    private readonly string _archives;
    private readonly string _index;

    public PackageCache(string root)
    {
        Root = root;
        _archives = Path.Combine(root, "archives");
        _index = Path.Combine(root, "index");
    }

    public string Root { get; }

    public static string DefaultRoot()
    {
        string? overridden = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(overridden)) return Path.GetFullPath(overridden);
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Prowl", "PackageCache");
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Caches", "Prowl", "PackageCache");
        // A relative XDG_CACHE_HOME is not valid and is ignored.
        string? xdg = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        string baseDir = string.IsNullOrWhiteSpace(xdg) || !Path.IsPathFullyQualified(xdg) ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache") : xdg;
        return Path.Combine(baseDir, "prowl", "package-cache");
    }

    /// <summary>The cache <see cref="PrivateFolder"/> makes its folders in; <see cref="DefaultRoot"/> when null.</summary>
    public static string? PrivateRoot { get; set; }

    private const string FallbackPrefix = "prowl-";
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly Lazy<string> s_fallbackRoot = new(MakeFallbackRoot);
    private static int s_fallbacksSwept;

    // This run's own folder for when the cache can't have one, deleted when the run ends.
    private static string MakeFallbackRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), FallbackPrefix + Guid.NewGuid().ToString("N"));
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { PackageFiles.DeleteDirectory(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
        return root;
    }

    /// <summary>Deletes the user's fallback folders that nothing has written to for over a day, left by earlier runs.</summary>
    internal static void DeleteOldFallbackFolders()
    {
        DateTime old = DateTime.UtcNow.AddDays(-1);
        string? own = s_fallbackRoot.IsValueCreated ? s_fallbackRoot.Value : null;
        try
        {
            foreach (DirectoryInfo folder in new DirectoryInfo(Path.GetTempPath()).EnumerateDirectories(FallbackPrefix + "*"))
            {
                if (!Guid.TryParseExact(folder.Name[FallbackPrefix.Length..], "N", out _) || folder.FullName == own) continue;
                try
                {
                    if (NewestWrite(folder) < old && OwnedByUser(folder)) PackageFiles.DeleteDirectory(folder.FullName);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // A folder still in use has something under it written to lately, such as a checkout.
    private static DateTime NewestWrite(DirectoryInfo folder)
        => folder.EnumerateDirectories("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
            .Select(d => d.LastWriteTimeUtc).Append(folder.LastWriteTimeUtc).Max();

    private static bool OwnedByUser(DirectoryInfo folder)
    {
        if (OperatingSystem.IsWindows())
            return WindowsIdentity.GetCurrent().User is { } user && user.Equals(folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier)));
        // Only a folder's owner may set its mode.
        try
        {
            File.SetUnixFileMode(folder.FullName, OwnerOnly);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// A folder under the cache that only the user can open, made if missing. Where the cache can't have one (it can't
    /// be written, or its disk can't limit who opens a folder), the folder is made in one of this run's own instead.
    /// </summary>
    public static string PrivateFolder(params string[] path)
    {
        if (Interlocked.Exchange(ref s_fallbacksSwept, 1) == 0) DeleteOldFallbackFolders();
        string root = PrivateRoot ?? DefaultRoot();
        try { return MakePrivate(Path.Combine([root, .. path])); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            try { return MakePrivate(Path.Combine([s_fallbackRoot.Value, .. path])); }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                throw new PackageException($"Prowl couldn't make a folder of its own in {root}: {ex.Message}");
            }
        }
    }

    private static string MakePrivate(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            OpenOnlyToTheUser(Directory.CreateDirectory(folder));
            return folder;
        }
        Directory.CreateDirectory(folder, OwnerOnly);
        // Only a folder's owner may set its mode, so setting it every time also refuses a folder another user made.
        File.SetUnixFileMode(folder, OwnerOnly);
        if (File.GetUnixFileMode(folder) != OwnerOnly) throw new IOException($"{folder} can't be limited to its owner.");
        return folder;
    }

    [SupportedOSPlatform("windows")]
    private static void OpenOnlyToTheUser(DirectoryInfo folder)
    {
        SecurityIdentifier user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current user has no security identifier.");
        if (!user.Equals(folder.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))) throw new IOException($"{folder.FullName} belongs to another user.");
        if (OpenOnlyTo(folder, user)) return;

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
        if (!OpenOnlyTo(folder, user)) throw new IOException($"{folder.FullName} can't be limited to its owner.");
    }

    [SupportedOSPlatform("windows")]
    private static bool OpenOnlyTo(DirectoryInfo folder, SecurityIdentifier user)
    {
        DirectorySecurity security = folder.GetAccessControl();
        AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        return security.AreAccessRulesProtected && rules.Count > 0 && rules.Cast<FileSystemAccessRule>().All(r => user.Equals(r.IdentityReference));
    }

    /// <summary>
    /// The cached archive for a resolved package, or null. An archive whose bytes no longer match its hash is dropped, and
    /// so is a different archive than <paramref name="expectedHash"/>.
    /// </summary>
    public string? TryGet(ResolvedPackage package, string? expectedHash = null, string scope = "")
    {
        string indexFile = IndexFile(package, scope);
        if (!File.Exists(indexFile)) return null;

        string hash;
        try { hash = File.ReadAllText(indexFile).Trim(); }
        catch (IOException) { return null; }
        if (!IsHash(hash))
        {
            TryDelete(indexFile);
            return null;
        }

        string path = ArchivePath(hash);
        // Another archive than the one expected is only forgotten for this package: other packages may share it.
        if (!File.Exists(path) || (expectedHash != null && !HashEquals(hash, expectedHash)))
        {
            TryDelete(indexFile);
            return null;
        }
        if (!HashEquals(HashFile(path), hash))
        {
            TryDelete(path);
            TryDelete(indexFile);
            return null;
        }

        try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); }
        catch (IOException) { }
        return path;
    }

    /// <summary>Forgets a resolved package and deletes its archive, for one that turned out to be unreadable.</summary>
    public void Remove(ResolvedPackage package, string scope = "")
    {
        string indexFile = IndexFile(package, scope);
        try
        {
            if (File.Exists(indexFile) && File.ReadAllText(indexFile).Trim() is var hash && IsHash(hash)) TryDelete(ArchivePath(hash));
        }
        catch (IOException) { }
        TryDelete(indexFile);
    }

    /// <summary>Moves a finished download in. Returns its hash ("sha256:...") and its path in the cache.</summary>
    public (string Hash, string Path) Add(ResolvedPackage package, string downloadedFile, string scope = "")
    {
        string hex = HashFile(downloadedFile);
        Directory.CreateDirectory(_archives);
        Directory.CreateDirectory(_index);

        string path = ArchivePath(hex);
        // An archive already under this name is kept only while its bytes still are what the name says.
        if (File.Exists(path) && HashEquals(HashFile(path), hex)) File.Delete(downloadedFile);
        else
        {
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.Move(downloadedFile, temp);
            try { File.Move(temp, path, overwrite: true); }
            catch { TryDelete(temp); throw; }
        }

        string indexFile = IndexFile(package, scope);
        string tempIndex = indexFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(tempIndex, hex);
        File.Move(tempIndex, indexFile, overwrite: true);
        return ("sha256:" + hex, path);
    }

    /// <summary>Removes least recently used archives until the cache fits, never one in <paramref name="keep"/>.</summary>
    public void Evict(long maxBytes, ISet<string>? keep = null)
    {
        if (!Directory.Exists(_archives)) return;
        var files = new DirectoryInfo(_archives).GetFiles("*.zip").OrderBy(f => f.LastAccessTimeUtc).ToList();
        long total = files.Sum(f => f.Length);
        foreach (FileInfo file in files)
        {
            if (total <= maxBytes) break;
            string hash = Path.GetFileNameWithoutExtension(file.Name);
            if (keep != null && keep.Any(k => HashEquals(hash, k))) continue;
            total -= file.Length;
            TryDelete(file.FullName);
        }
        DropDanglingIndex();
    }

    /// <summary>The hash of the archive cached for a package, or null when none is.</summary>
    public string? CachedHash(ResolvedPackage package, string scope = "")
    {
        try { return File.Exists(IndexFile(package, scope)) ? File.ReadAllText(IndexFile(package, scope)).Trim() : null; }
        catch (IOException) { return null; }
    }

    public void Clear()
    {
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    public static string HashFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private void DropDanglingIndex()
    {
        if (!Directory.Exists(_index)) return;
        foreach (string file in Directory.GetFiles(_index, "*.idx"))
        {
            try
            {
                string hash = File.ReadAllText(file).Trim();
                if (!IsHash(hash) || !File.Exists(ArchivePath(hash))) File.Delete(file);
            }
            catch (IOException) { }
        }
    }

    private string ArchivePath(string hash) => Path.Combine(_archives, StripPrefix(hash) + ".zip");

    // The scope, such as the feeds a package was taken from, is part of the key only when there is one.
    private string IndexFile(ResolvedPackage p, string scope)
    {
        string key = scope.Length == 0 ? $"{p.Scheme}\n{p.Spec}\n{p.Resolved}" : $"{p.Scheme}\n{p.Spec}\n{p.Resolved}\n{scope}";
        return Path.Combine(_index, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".idx");
    }

    // An index file only ever holds a SHA-256 in hex; anything else could lead a path out of the cache.
    private static bool IsHash(string hash) => hash.Length == 64 && hash.All(char.IsAsciiHexDigit);

    private static string StripPrefix(string hash) => hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? hash[7..] : hash;
    private static bool HashEquals(string a, string b) => string.Equals(StripPrefix(a), StripPrefix(b), StringComparison.OrdinalIgnoreCase);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
    }
}
