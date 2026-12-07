// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

/// <summary>
/// Where a package lives in a git repository, for the generic git source: an address git fetches, a folder inside
/// it and an optional ref. A github.com address is turned into its https address, so git reaches it like any server.
/// </summary>
internal readonly record struct GitLocator(string Url, string? SubPath, string? Ref, string Identity)
{
    public static bool TryParse(string? text, out GitLocator locator, out string error)
    {
        locator = default;
        if (!GitHubLocator.TryParse(text, out GitHubLocator parsed, out error)) return false;
        string url = parsed.Url ?? $"https://github.com/{parsed.Owner}/{parsed.Repository}.git";
        locator = new GitLocator(url, parsed.SubPath, parsed.Ref, parsed.Identity);
        return true;
    }

    public string ToSpec()
        => Url + (string.IsNullOrEmpty(SubPath) ? "" : "?path=" + string.Join('/', SubPath.Split('/').Select(Uri.EscapeDataString)));
}

/// <summary>What git and GitHub sources share: packages in a repository folder, delivered as a zip with one wrapper folder.</summary>
public abstract class GitFamilySource : IPackageSource
{
    public abstract string Scheme { get; }
    public abstract string Normalize(string spec);
    public abstract string Identity(string spec);
    public virtual string? VersionIn(string spec) => null;
    public abstract Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel);
    public abstract Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel);
    public abstract Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    public PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package)
    {
        if (!File.Exists(Path.Combine(stagedFolder, PackageDescriptor.FileName)))
            throw new PackageException($"This repo is not a Prowl package: it has no {PackageDescriptor.FileName}.");
        PackageDescriptor d = PackageDescriptor.TryRead(stagedFolder, out string? error)
            ?? throw new PackageException($"This repo is not a Prowl package: {error}");
        return new PackageMetadata(d.Name, d.Version, d.DisplayName, d.Description, d.Author, d.License, d.DocumentationUrl, d.Keywords, d.Dependencies);
    }

    /// <summary>Drops the wrapper folder, and everything outside the spec's <c>?path=</c> folder.</summary>
    public string? MapEntry(ResolvedPackage package, string entryPath)
    {
        int slash = entryPath.IndexOf('/');
        if (slash < 0) return null;
        string inside = entryPath[(slash + 1)..];

        string? sub = SubPathOf(package.Spec);
        if (string.IsNullOrEmpty(sub)) return inside;
        return inside.StartsWith(sub + "/", StringComparison.Ordinal) ? inside[(sub.Length + 1)..] : null;
    }

    protected abstract string? SubPathOf(string spec);

    protected static string? PinOrDefault(string? pin) => string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();

    protected static IReadOnlyList<string> Newest(IEnumerable<string> tags) => [.. PackageVersion.NewestFirst(tags)];
}

/// <summary>Any git repository, reached with the git program. Never calls the GitHub API, even for a github.com address.</summary>
public sealed class GitSource(GitClient? git = null) : GitFamilySource
{
    private GitClient _git = git ?? new GitClient();

    /// <summary>Runs git from another program path or name.</summary>
    internal void UseGit(GitClient client) => _git = client;

    public override string Scheme => "git";

    private static GitLocator Parse(string spec)
        => GitLocator.TryParse(PackageSources.AddressOf(spec), out GitLocator locator, out string error)
            ? locator
            : throw new PackageException(error);

    public override string Normalize(string spec) => "git:" + Parse(spec).ToSpec();
    public override string Identity(string spec) => Parse(spec).Identity;
    public override string? VersionIn(string spec) => Parse(spec).Ref;
    protected override string? SubPathOf(string spec) => Parse(spec).SubPath;

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
        => Newest((await _git.ListTagsAsync(Parse(spec).Url, cancel)).Select(t => t.Name));

    public override async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        GitLocator locator = Parse(spec);
        string? reference = PinOrDefault(pin) ?? locator.Ref;
        string commit = await _git.ResolveCommitAsync(locator.Url, reference, cancel);
        return new ResolvedPackage(Scheme, Normalize(spec), commit, reference);
    }

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string work = Path.Combine(Path.GetTempPath(), "prowl-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var status = progress == null ? null : new Progress<string>(s => progress.Report((s, null)));
            await _git.DownloadArchiveAsync(Parse(package.Spec).Url, package.Resolved, work, archive, status, null, cancel);
        }
        finally
        {
            try { PackageFiles.DeleteDirectory(work); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>A repository on github.com, through GitHub's API and downloads, falling back to git for private repositories and rate limits.</summary>
public sealed class GitHubSource(GitHubClient? github = null, GitClient? git = null) : GitFamilySource, IReleaseBrowser, IRepositoryIndex, IPackageCatalog
{
    private GitHubClient? _github = github;
    private GitClient _git = git ?? new GitClient();

    /// <summary>Runs git from another program path or name, for the fallback.</summary>
    internal void UseGit(GitClient client) => _git = client;

    /// <summary>Whether a private repository, or the API's limit, is retried through git.</summary>
    internal bool FallBackToGit { get; set; } = true;

    public override string Scheme => "github";

    private GitHubClient Api => _github ??= new GitHubClient(null, GitHubClient.TokenFromEnvironment());

    private static GitHubLocator Parse(string spec)
    {
        if (!GitHubLocator.TryParse(PackageSources.AddressOf(spec), out GitHubLocator locator, out string error))
            throw new PackageException(error);
        if (!locator.IsGitHub)
            throw new PackageException($"'{PackageSources.AddressOf(spec)}' is not on github.com. Use git: for it.");
        return locator;
    }

    private string HttpsUrl(GitHubLocator l) => _git.GitHubUrl(l.Owner, l.Repository);

    public override string Normalize(string spec)
    {
        GitHubLocator l = Parse(spec);
        string sub = string.IsNullOrEmpty(l.SubPath) ? "" : "?path=" + string.Join('/', l.SubPath.Split('/').Select(Uri.EscapeDataString));
        return $"github:{l.Owner}/{l.Repository}{sub}";
    }

    public override string Identity(string spec) => Parse(spec).Identity;
    public override string? VersionIn(string spec) => Parse(spec).Ref;
    protected override string? SubPathOf(string spec) => Parse(spec).SubPath;

    // A private repository, or the API's limit, still works through git and its credential helpers.
    private bool ShouldFallBack(Exception ex) => FallBackToGit && ex is GitHubAccessException or PackageRateLimitException;

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        GitHubLocator l = Parse(spec);
        try { return Newest((await Api.ListTagsAsync(l.Owner, l.Repository, cancel)).Select(t => t.Name)); }
        catch (Exception ex) when (ShouldFallBack(ex)) { return Newest((await _git.ListTagsAsync(HttpsUrl(l), cancel)).Select(t => t.Name)); }
    }

    public override async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        GitHubLocator l = Parse(spec);
        string? reference = PinOrDefault(pin) ?? l.Ref;
        string commit;
        try { commit = await Api.ResolveCommitAsync(l.Owner, l.Repository, reference, cancel); }
        catch (Exception ex) when (ShouldFallBack(ex)) { commit = await _git.ResolveCommitAsync(HttpsUrl(l), reference, cancel); }
        return new ResolvedPackage(Scheme, Normalize(spec), commit, reference);
    }

    // Kept for the session: they count against GitHub's rate limit.
    private readonly Dictionary<string, IReadOnlyList<ReleaseInfo>> _releases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<string>> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Releases newest first, then the tags that have no release (marked <c>IsTag</c>).</summary>
    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel)
    {
        GitHubLocator l = Parse(spec);
        string key = $"{l.Owner}/{l.Repository}";
        lock (_releases)
            if (_releases.TryGetValue(key, out IReadOnlyList<ReleaseInfo>? known)) return known;

        IReadOnlyList<GitHubRelease> releases;
        try { releases = await Api.ListReleasesAsync(l.Owner, l.Repository, cancel); }
        catch (GitHubAccessException) { releases = []; }

        IReadOnlyList<string> tags = await ListVersionsAsync(spec, cancel);
        var result = new List<ReleaseInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (GitHubRelease r in releases)
        {
            if (seen.Add(r.Tag)) result.Add(new ReleaseInfo(r.Tag, string.IsNullOrWhiteSpace(r.Name) ? r.Tag : r.Name, r.Body, r.Published, r.PreRelease, IsTag: false));
        }
        foreach (string tag in tags)
            if (seen.Add(tag)) result.Add(new ReleaseInfo(tag, tag, "", null, PackageVersion.ParseOrNull(tag)?.IsPreRelease ?? false, IsTag: true));

        lock (_releases) _releases[key] = result;
        return result;
    }

    /// <summary>Searches GitHub repositories by text, most starred first. An empty query lists the popular ones that mention Prowl.</summary>
    public async Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel)
    {
        string q = string.IsNullOrWhiteSpace(query) ? "prowl in:name,description,topics" : query.Trim();
        IReadOnlyList<GitHubRepository> found = await Api.SearchRepositoriesAsync(q + " archived:false", skip, take, cancel);
        return [.. found.Select(r => new CatalogEntry($"github:{r.Owner}/{r.Name}", r.Name, r.Description, "", r.Owner, null, r.AvatarUrl, r.Stars))];
    }

    /// <summary>The folders of the repository that hold a package.json, for picking one in a monorepo.</summary>
    public async Task<IReadOnlyList<string>> FindPackageFoldersAsync(string spec, string? pin, CancellationToken cancel)
    {
        GitHubLocator l = Parse(spec);
        string key = $"{l.Owner}/{l.Repository}@{pin}";
        lock (_folders)
            if (_folders.TryGetValue(key, out IReadOnlyList<string>? known)) return known;

        IReadOnlyList<string> folders = await Api.ListPackageFoldersAsync(l.Owner, l.Repository, PinOrDefault(pin) ?? l.Ref, cancel);
        lock (_folders) _folders[key] = folders;
        return folders;
    }

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        GitHubLocator l = Parse(package.Spec);
        try
        {
            await Api.DownloadArchiveAsync(l.Owner, l.Repository, package.Resolved, archive, null, cancel);
        }
        catch (Exception ex) when (ShouldFallBack(ex))
        {
            archive.SetLength(0);
            await new GitSource(_git).FetchAsync(package with { Spec = "git:" + HttpsUrl(l) + (string.IsNullOrEmpty(l.SubPath) ? "" : "?path=" + l.SubPath) }, archive, progress, cancel);
        }
    }
}

/// <summary>Options of the generic git source.</summary>
[PackageSource("Git", Order = 10)]
public sealed class GitSourceSettings : PackageSourceSettings
{
    [Tooltip("The git program to run: its name when it is on the PATH, or the full path to it.")]
    public string Executable = "git";

    public override IPackageSource CreateSource() => new GitSource();

    public override void Apply(IPackageSource source)
    {
        var client = new GitClient(string.IsNullOrWhiteSpace(Executable) ? "git" : Executable.Trim());
        if (source is GitSource git) git.UseGit(client);
        if (PackageSources.Find("github") is GitHubSource github) github.UseGit(client);
    }
}

/// <summary>Options of the GitHub source.</summary>
[PackageSource("GitHub", Order = 20)]
public sealed class GitHubSourceSettings : PackageSourceSettings
{
    [Tooltip("When GitHub's API says no (a private repository, or its rate limit), try again with git, which can use your own sign-in.")]
    public bool FallBackToGit = true;

    public override IPackageSource CreateSource() => new GitHubSource();

    public override void Apply(IPackageSource source)
    {
        if (source is GitHubSource github) github.FallBackToGit = FallBackToGit;
    }
}
