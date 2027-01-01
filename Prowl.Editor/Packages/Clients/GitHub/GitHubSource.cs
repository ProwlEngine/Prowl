// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

public sealed class GitHubSource(GitHubClient? github = null, GitClient? git = null) : GitFamilySource, IReleaseBrowser, IRepositoryIndex, IPackageCatalog
{
    private GitHubClient? _github = github;
    private GitClient _git = git ?? new GitClient();

    internal void UseGit(GitClient client) => _git = client;

    internal bool FallBackToGit { get; set; } = true;

    public override string Scheme => "github";

    private GitHubClient Api => _github ??= new GitHubClient(null, GitHubClient.TokenFromEnvironment());

    protected override RepositoryLocator Parse(string spec)
    {
        if (!RepositoryLocator.TryParse(PackageSources.AddressOf(spec), out RepositoryLocator locator, out string error))
            throw new PackageException(error);
        if (!locator.IsGitHub)
            throw new PackageException($"'{PackageSources.AddressOf(spec)}' is not on github.com. Use git: for it.");
        return locator;
    }

    private string HttpsUrl(RepositoryLocator l) => _git.GitHubUrl(l.Owner, l.Repository);

    public override string Normalize(string spec)
    {
        RepositoryLocator l = Parse(spec);
        return $"github:{l.Owner}/{l.Repository}{RepositoryLocator.PathQuery(l.SubPath)}";
    }

    // A private repository, a listing cut short, the API's limit, or a token GitHub refused (one left in the environment,
    // expired) still works through git and its credential helpers.
    internal bool ShouldFallBack(Exception ex)
        => FallBackToGit && ex is GitHubAccessException or GitHubListingTruncatedException or PackageRateLimitException or GitHubTokenRefusedException;

    // A token the API says cannot read the repository, or refuses outright, would fail git the same way, so git goes without it.
    internal GitClient GitAfter(Exception ex)
        => ex is GitHubAccessException { TokenLacksAccess: true } or GitHubTokenRefusedException && Api.HasToken ? _git.WithoutGitHubToken() : _git;

    // Git can't tell a mistyped repository from a private one, so when it fails too, GitHub's own reading is kept with git's.
    private async Task<T> ApiOrGitAsync<T>(Func<GitHubClient, Task<T>> api, Func<GitClient, Task<T>> git)
    {
        try { return await api(Api); }
        catch (Exception ex) when (ShouldFallBack(ex))
        {
            try { return await git(GitAfter(ex)); }
            catch (PackageException failed) when (ex is GitHubAccessException or GitHubTokenRefusedException)
            {
                throw new PackageException($"{ex.Message} Through git: {failed.Message}", failed);
            }
        }
    }

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        return Newest(await ApiOrGitAsync(api => api.ListTagsAsync(l.Owner, l.Repository, cancel), git => git.ListTagsAsync(HttpsUrl(l), cancel)));
    }

    protected override Task<string> ResolveCommitAsync(RepositoryLocator l, string? reference, CancellationToken cancel)
        => ApiOrGitAsync(api => api.ResolveCommitAsync(l.Owner, l.Repository, reference, cancel), git => git.ResolveCommitAsync(HttpsUrl(l), reference, cancel));

    // Kept for the session: they count against GitHub's rate limit.
    private readonly Dictionary<string, IReadOnlyList<ReleaseInfo>> _releases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<string>> _folders = new(StringComparer.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        string key = $"{l.Owner}/{l.Repository}";
        lock (_releases)
            if (_releases.TryGetValue(key, out IReadOnlyList<ReleaseInfo>? known)) return known;

        IReadOnlyList<GitHubRelease> releases;
        bool limited = false;
        try { releases = await Api.ListReleasesAsync(l.Owner, l.Repository, cancel); }
        catch (PackageRateLimitException) { releases = []; limited = true; }
        catch (Exception ex) when (ex is GitHubAccessException || ex is GitHubTokenRefusedException && FallBackToGit) { releases = []; }

        IReadOnlyList<string> tags = await ListVersionsAsync(spec, cancel);
        var result = new List<ReleaseInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (GitHubRelease r in releases)
        {
            if (seen.Add(r.Tag)) result.Add(new ReleaseInfo(r.Tag, string.IsNullOrWhiteSpace(r.Name) ? r.Tag : r.Name, r.Body, r.Published, r.PreRelease, IsTag: false));
        }
        foreach (string tag in tags)
            if (seen.Add(tag)) result.Add(new ReleaseInfo(tag, tag, "", null, PackageVersion.ParseOrNull(tag)?.IsPreRelease ?? false, IsTag: true));

        // Tags alone, while the limit lasts, are not kept: the releases come back once it lifts.
        if (!limited) lock (_releases) _releases[key] = result;
        return result;
    }

    public async Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel)
    {
        string q = string.IsNullOrWhiteSpace(query) ? "prowl in:name,description,topics" : query.Trim();
        IReadOnlyList<GitHubRepository> found = await Api.SearchRepositoriesAsync(q + " archived:false", skip, take, cancel);
        return [.. found.Select(r => new CatalogEntry($"github:{r.Owner}/{r.Name}", r.Name, r.Description, "", r.Owner, null, r.AvatarUrl, r.Stars))];
    }

    public async Task<IReadOnlyList<string>> FindPackageFoldersAsync(string spec, string? pin, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        string? reference = PinOr(pin, l);
        string key = $"{l.Owner}/{l.Repository}@{reference}";
        lock (_folders)
            if (_folders.TryGetValue(key, out IReadOnlyList<string>? known)) return known;

        IReadOnlyList<string> folders = await ApiOrGitAsync(api => api.ListPackageFoldersAsync(l.Owner, l.Repository, reference, cancel),
            git => git.ListPackageFoldersAsync(HttpsUrl(l), reference, cancel));
        lock (_folders) _folders[key] = folders;
        return folders;
    }

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(package.Spec);
        async Task<bool> ThroughGitAsync(GitClient git)
        {
            archive.SetLength(0);
            await new GitSource(git).FetchAsync(package with { Spec = "git:" + HttpsUrl(l) + RepositoryLocator.PathQuery(l.SubPath) }, archive, progress, cancel);
            return false;
        }
        bool lfs = await ApiOrGitAsync(async api =>
        {
            await api.DownloadArchiveAsync(l.Owner, l.Repository, package.Resolved, archive, null, cancel);
            return HoldsLfsPointers(archive);
        }, ThroughGitAsync);
        // GitHub's archives leave files kept in Git LFS as pointers, which only git fills in.
        if (lfs) await ThroughGitAsync(_git);
    }

    private static bool HoldsLfsPointers(Stream archive)
    {
        const string Header = "version https://git-lfs.github.com/spec/v1";
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
        byte[] start = new byte[Header.Length];
        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (entry.Length < Header.Length || entry.Length > 1024) continue;
            using Stream stream = entry.Open();
            if (stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && Encoding.ASCII.GetString(start) == Header)
                return true;
        }
        return false;
    }
}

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
