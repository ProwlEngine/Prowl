// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Reads package.json from a staged folder, for the sources that ship a plain package.</summary>
internal static class StagedDescriptor
{
    public static PackageMetadata Read(string folder, string what)
    {
        PackageDescriptor d = PackageDescriptor.TryRead(folder, out string? error)
            ?? throw new PackageException($"{what} is not a Prowl package: {error}");
        return new PackageMetadata(d.Name, d.Version, d.DisplayName, d.Description, d.Author, d.License, d.DocumentationUrl, d.Keywords, d.Dependencies);
    }
}

/// <summary>A package in a folder on this computer. It is pinned by a hash of the folder, so a change in it is an update.</summary>
public sealed class FolderSource : IPackageSource
{
    public string Scheme => "folder";

    public string Normalize(string spec)
    {
        string path = PackageSources.AddressOf(spec).Trim();
        if (path.Length == 0) throw new PackageException("Name a folder, such as folder:C:/packages/tool.");
        return "folder:" + PackageSources.PortablePath(path);
    }

    private static string FolderOf(string spec) => PackageSources.LocalPath(PackageSources.AddressOf(spec));

    public Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        string folder = FolderOf(Normalize(spec));
        if (!Directory.Exists(folder)) throw new PackageException($"The folder '{folder}' does not exist.");
        string hash = PackageFiles.ContentHash(folder, Shipped(folder), cancel);
        PackageDescriptor? d = PackageDescriptor.TryRead(folder, out _);
        return Task.FromResult(new ResolvedPackage(Scheme, Normalize(spec), hash, d?.Version));
    }

    public Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string folder = FolderOf(package.Spec);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true);
        foreach (string relative in Shipped(folder).Order(StringComparer.Ordinal))
        {
            cancel.ThrowIfCancellationRequested();
            zip.CreateEntryFromFile(Path.Combine(folder, relative), relative, CompressionLevel.Fastest);
        }
        return Task.CompletedTask;
    }

    // What a folder package ships, .meta files included, and so what its version hash covers.
    private static IEnumerable<string> Shipped(string folder) => PackageFiles.ContentFiles(folder, includeHidden: false, includeMeta: true);

    public PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package) => StagedDescriptor.Read(stagedFolder, package.Spec);
}

/// <summary>
/// A package in a zip file, on this computer or at an http(s) address. It is pinned by the zip's SHA-256; a single
/// wrapper folder around everything is looked through, and recorded in the resolved id after a bar.
/// </summary>
public sealed class ZipSource : IPackageSource
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, string> _downloads = new(StringComparer.Ordinal);

    public ZipSource(HttpClient? http = null)
    {
        _http = http ?? PackageHttp.Create();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteDownloads();
    }

    /// <summary>How long one download may take before it is given up.</summary>
    internal TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromMinutes(15);

    public string Scheme => "zip";

    public string Normalize(string spec)
    {
        string address = PackageSources.AddressOf(spec).Trim();
        if (address.Length == 0) throw new PackageException("Name a zip file or address, such as zip:https://example.test/tool.zip.");
        if (IsUrl(address) && HoldsSecret(address))
            throw new PackageException("This zip address carries a password or token, and Packages/manifest.json, where it is written, is shared. Add it again from an address without one.");
        return "zip:" + (IsUrl(address) ? address : PackageSources.PortablePath(address));
    }

    private static readonly string[] s_secretParameters = ["token", "access_token", "private_token", "key", "api_key", "api-key", "apikey", "x-api-key", "access_key", "sig", "signature",
        "password", "secret", "client_secret", "credential", "auth", "jwt", "code"];
    private static readonly string[] s_secretPrefixes = ["X-Amz-", "X-Goog-"];

    // A sign-in in the address, or a query or fragment parameter that carries one, as a signed download link does.
    private static bool HoldsSecret(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)) return false;
        if (uri.UserInfo.Length > 0) return true;
        return (uri.Query.TrimStart('?') + '&' + uri.Fragment.TrimStart('#')).Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => Uri.UnescapeDataString(p.Split('=')[0]))
            .Any(name => s_secretParameters.Contains(name, StringComparer.OrdinalIgnoreCase) || s_secretPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsUrl(string address) => address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || address.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel) => Task.FromResult<IReadOnlyList<string>>([]);

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        string normalized = Normalize(spec);
        await using FileStream file = await OpenAsync(PackageSources.AddressOf(normalized), null, cancel);
        string hash = Convert.ToHexStringLower(SHA256.HashData(file));
        file.Position = 0;

        using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
        string wrapper = PackageFiles.CommonWrapperFolder(zip.Entries.Select(e => e.FullName.Replace('\\', '/')).Where(e => !e.EndsWith('/') && !IsFinderMetadata(e) && !e.Split('/').Any(seg => seg.StartsWith('.'))));
        return new ResolvedPackage(Scheme, normalized, wrapper.Length == 0 ? hash : hash + "|" + wrapper, null);
    }

    public async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        await using FileStream source = await OpenAsync(PackageSources.AddressOf(package.Spec), package.Resolved.Split('|')[0], cancel);
        await source.CopyToAsync(archive, cancel);
    }

    public string? MapEntry(ResolvedPackage package, string entryPath)
    {
        if (IsFinderMetadata(entryPath)) return null;
        int bar = package.Resolved.IndexOf('|');
        if (bar < 0) return entryPath;
        string wrapper = package.Resolved[(bar + 1)..];
        return entryPath.StartsWith(wrapper, StringComparison.Ordinal) ? entryPath[wrapper.Length..] : null;
    }

    public PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package) => StagedDescriptor.Read(stagedFolder, package.Spec);

    private static bool IsFinderMetadata(string entryPath) => entryPath.StartsWith("__MACOSX/", StringComparison.Ordinal);

    // An address is downloaded again on each resolve, and a fetch reuses that download while its hash still matches.
    // Opened while the download list is held, and shared for deleting, so a newer download can replace the file under a reader.
    private static FileStream OpenShared(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    // Another editor clearing old downloads may remove one between looking and opening, which is then downloaded again.
    private static FileStream? TryOpenShared(string path)
    {
        try { return OpenShared(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private async Task<FileStream> OpenAsync(string address, string? hash, CancellationToken cancel)
    {
        if (!IsUrl(address))
        {
            string file = PackageSources.LocalPath(address);
            if (!File.Exists(file)) throw new PackageException($"The zip file '{file}' does not exist.");
            FileStream local = OpenShared(file);
            if (hash != null && HashOf(local) != hash)
            {
                local.Dispose();
                throw Changed(address);
            }
            return local;
        }

        string? previous;
        lock (_downloads)
        {
            _downloads.TryGetValue(address, out previous);
            if (hash != null && previous != null && TryOpenShared(previous) is { } kept)
            {
                if (HashOf(kept) == hash) return kept;
                kept.Dispose();
            }
        }

        string temp = Path.Combine(DownloadFolder(), Guid.NewGuid().ToString("N") + ".zip");
        using CancellationTokenSource timeout = GitHubClient.Timeout(DownloadTimeout, cancel);
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new PackageException($"{address} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            await using (FileStream output = File.Create(temp))
                await GitHubClient.CopyLimitedAsync(response, output, GitHubClient.MaxArchiveBytes, address, null, timeout.Token, cancel);
        }
        catch (Exception ex)
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            if (ex is OperationCanceledException && !cancel.IsCancellationRequested)
                throw new PackageException($"{address} did not answer in time. Check the connection and try again.");
            throw;
        }

        FileStream opened = OpenShared(temp);
        if (hash != null && HashOf(opened) != hash)
        {
            opened.Dispose();
            try { File.Delete(temp); }
            catch (IOException) { }
            throw Changed(address);
        }

        lock (_downloads)
        {
            // The download this one replaces is whichever is listed now: another resolve may have finished meanwhile.
            string? replaced = _downloads.GetValueOrDefault(address);
            _downloads[address] = temp;
            if (replaced != null)
                try { File.Delete(replaced); }
                catch (IOException) { }
            return opened;
        }
    }

    // Downloads are kept for the session, for the fetch that follows a resolve, and removed when the editor closes.
    private void DeleteDownloads()
    {
        lock (_downloads)
            foreach (string file in _downloads.Values)
                try { File.Delete(file); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string HashOf(FileStream file)
    {
        string hash = Convert.ToHexStringLower(SHA256.HashData(file));
        file.Position = 0;
        return hash;
    }

    private static PackageException Changed(string address)
        => new($"{address} has changed since it was resolved, so it is not the zip the project pinned. Add it again to take the new one.");

    private static int s_swept;

    // Downloads live in a folder of the user's own, and those an earlier run of the editor left there are cleared on the first one.
    private static string DownloadFolder()
    {
        string folder = PackageCache.PrivateFolder("zip-downloads");
        if (Interlocked.Exchange(ref s_swept, 1) == 0)
        {
            foreach (string old in Directory.EnumerateFiles(folder))
            {
                try { if (File.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddDays(-1)) File.Delete(old); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return folder;
    }
}
