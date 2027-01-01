// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Packages Prowl releases itself, from the editor's bundle first and GitHub releases after.</summary>
public sealed class ProwlSource(HttpMessageHandler? handler = null) : IPackageSource, IReleaseBrowser, IPackageCatalog
{
    public const string Prefix = "prowl:";
    public const string Repository = "ProwlEngine/Prowl";
    private const string IndexUrl = $"https://raw.githubusercontent.com/{Repository}/package-index/index.json";

    private readonly HttpClient _http = PackageHttp.Create(handler);
    private ReleaseIndex? _released;
    private DateTime _releasedAt;
    private bool _offline;

    public string Scheme => "prowl";

    public string Normalize(string spec)
    {
        string name = PackageSources.AddressOf(spec).Trim().ToLowerInvariant();
        return PackageDescriptor.IsValidName(name, out string error) ? Prefix + name : throw new PackageException($"'{spec}': {error}");
    }

    private static string NameOf(string spec) => PackageSources.AddressOf(spec).Trim().ToLowerInvariant();

    public bool Satisfies(string resolved, string range) => !SemRange.TryParse(range, out _) || SemRange.Allows(range, resolved);

    public string? Reconcile(string? a, string? b) => a == null ? b : b == null || a == b ? a : null;

    private static bool IsTimeout(Exception ex, CancellationToken cancel) => ex is OperationCanceledException && !cancel.IsCancellationRequested;

    private static bool NoConnection(Exception ex, CancellationToken cancel) => ex is HttpRequestException { StatusCode: null } || IsTimeout(ex, cancel);

    private static PackageException Offline(string name, string version)
        => new($"{name} {version} has to be downloaded, and there is no connection. Connect to the internet and try again"
            + (BundledPackages.Current?.Find(name) is { } bundled && BundledPackages.SupportsEngine(bundled.Engine) && bundled.Version != version
                ? $", or change it to {bundled.Version} in the Package Manager, which this editor already has." : "."));

    // What the index lists, or nothing when it can't be reached: the bundle still serves.
    private async Task<IReadOnlyList<ReleaseEntry>> ReleasedAsync(string name, CancellationToken cancel)
    {
        if (_released == null || DateTime.UtcNow - _releasedAt > TimeSpan.FromMinutes(5))
        {
            try
            {
                using CancellationTokenSource timeout = PackageHttp.Timeout(PackageHttp.ApiTimeout, cancel);
                _released = IndexJson.Read<ReleaseIndex>(await _http.GetStringAsync(IndexUrl, timeout.Token));
                _releasedAt = DateTime.UtcNow;
                _offline = false;
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || IsTimeout(ex, cancel)) { _offline = NoConnection(ex, cancel); }
        }
        // Released packages may differ in case from how a spec spells them.
        return _released?.Packages.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? [];
    }

    public async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        string name = NameOf(spec);
        IEnumerable<string> versions = (await ReleasedAsync(name, cancel)).Where(r => BundledPackages.SupportsEngine(r.Engine)).Select(r => r.Version);
        if (BundledPackages.Current?.Find(name) is { } bundled && BundledPackages.SupportsEngine(bundled.Engine)) versions = versions.Append(bundled.Version);
        return [.. PackageVersion.NewestFirst(versions.Distinct())];
    }

    public Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel) => ResolveAsync(spec, pin, [], cancel);

    // The bundled version is taken where the ranges allow it, so a restore needs no network. Updates ask for newer ones.
    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, IReadOnlyList<string> ranges, CancellationToken cancel)
    {
        string name = NameOf(spec);
        BundleEntry? bundled = BundledPackages.Current?.Find(name);
        bool Fits(string version) => ranges.All(r => Satisfies(version, r));

        string? version = pin?.Trim();
        if (version == null && bundled != null && BundledPackages.SupportsEngine(bundled.Engine) && Fits(bundled.Version))
            version = bundled.Version;
        version ??= (await ListVersionsAsync(spec, cancel)).FirstOrDefault(Fits)
            ?? throw new PackageException($"No version of {name} fits {(ranges.Count > 0 ? string.Join(" and ", ranges) : "this engine")}. "
                + $"This editor is engine {BundledPackages.EngineVersion}.");

        return new ResolvedPackage(Scheme, Normalize(spec), version, version);
    }

    // The bundle carries dlls built against this editor, so it wins over a copy of that version from anywhere else.
    public string? LocalArchive(ResolvedPackage package)
        => BundledPackages.Current is { } bundle && bundle.Find(NameOf(package.Spec)) is { } bundled && bundled.Version == package.Resolved
            ? Path.Combine(bundle.Root, bundled.Archive)
            : null;

    // Each editor's bundle is built by that editor, so the same version's bytes differ between editors.
    public bool ChecksLockHashes => false;

    public async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string name = NameOf(package.Spec);
        if (LocalArchive(package) is { } local)
        {
            await using FileStream file = File.OpenRead(local);
            await file.CopyToAsync(archive, cancel);
            return;
        }

        ReleaseEntry released = (await ReleasedAsync(name, cancel)).FirstOrDefault(r => r.Version == package.Resolved)
            ?? throw (_offline ? Offline(name, package.Resolved) : new PackageException($"{name} {package.Resolved} is not bundled with this editor, and the package index does not list it."));

        string url = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString($"pkg/{name}/{package.Resolved}")}/{name}-{package.Resolved}.zip";
        using CancellationTokenSource timeout = PackageHttp.Timeout(PackageHttp.DownloadTimeout, cancel);
        byte[] data;
        try { data = await _http.GetByteArrayAsync(url, timeout.Token); }
        catch (Exception ex) when (NoConnection(ex, cancel)) { throw Offline(name, package.Resolved); }
        catch (HttpRequestException ex) { throw new PackageException($"{name} {package.Resolved} could not be downloaded: {ex.Message}"); }
        if (released.ArchiveHash != null && Packer.Hash(data) != released.ArchiveHash)
            throw new PackageVerificationException($"The download of {name} {package.Resolved} does not match the package index.");
        await archive.WriteAsync(data, cancel);
    }

    /// <summary>Searches the default packages this editor carries.</summary>
    public Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel)
        => Task.Run<IReadOnlyList<CatalogEntry>>(() =>
        {
            string q = query.Trim();
            bool Has(string text) => text.Contains(q, StringComparison.OrdinalIgnoreCase);
            return [.. (BundledPackages.Current?.Catalog ?? []).Where(e => Has(e.Spec[Prefix.Length..]) || Has(e.Title) || Has(e.Description)).Skip(skip).Take(take)];
        }, cancel);

    public PackageDescriptor ReadManifest(string stagedFolder, ResolvedPackage package) => StagedDescriptor.Read(stagedFolder, package.Spec);

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel)
    {
        IReadOnlyList<ReleaseEntry> released = await ReleasedAsync(NameOf(spec), cancel);
        return [.. (await ListVersionsAsync(spec, cancel)).Select(v => new ReleaseInfo(v, v,
            released.FirstOrDefault(r => r.Version == v)?.Notes ?? "", null, PackageVersion.ParseOrNull(v)?.IsPreRelease ?? false, IsTag: false))];
    }
}
