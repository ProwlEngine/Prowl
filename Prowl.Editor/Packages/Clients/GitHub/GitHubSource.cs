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

    private static RepositoryLocator Parse(string spec)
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

    public override string Identity(string spec) => Parse(spec).Identity;
    public override string? VersionIn(string spec) => Parse(spec).Ref;
    protected override string? SubPathOf(string spec) => Parse(spec).SubPath;

    // A private repository, a listing cut short, the API's limit, or a token GitHub refused (one left in the environment,
    // expired) still works through git and its credential helpers.
    internal bool ShouldFallBack(Exception ex)
        => FallBackToGit && ex is GitHubAccessException or GitHubListingTruncatedException or PackageRateLimitException or GitHubTokenRefusedException;

    // A token the API says cannot read the repository, or refuses outright, would fail git the same way, so git goes without it.
    internal GitClient GitAfter(Exception ex)
        => ex is GitHubAccessException { TokenLacksAccess: true } or GitHubTokenRefusedException && Api.HasToken ? _git.WithoutGitHubToken() : _git;

    // Git can't tell a mistyped repository from a private one, so when it fails too, GitHub's own reading is kept with git's.
    private async Task<T> ThroughGitAsync<T>(Exception api, Func<GitClient, Task<T>> call)
    {
        try { return await call(GitAfter(api)); }
        catch (PackageException git) when (api is GitHubAccessException or GitHubTokenRefusedException)
        {
            // GitHub's message already says what to do about a private repository.
            string message = $"{api.Message} Through git: {git.Message.Replace(GitClient.SignInHint, "")}";
            throw git is GitUnreachableException ? new GitUnreachableException(message) : new PackageException(message, git);
        }
    }

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        try { return Newest((await Api.ListTagsAsync(l.Owner, l.Repository, cancel)).Select(t => t.Name)); }
        catch (Exception ex) when (ShouldFallBack(ex)) { return Newest((await ThroughGitAsync(ex, git => git.ListTagsAsync(HttpsUrl(l), cancel))).Select(t => t.Name)); }
    }

    public override async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        string? reference = PinOrDefault(pin) ?? l.Ref;
        string commit;
        try { commit = await Api.ResolveCommitAsync(l.Owner, l.Repository, reference, cancel); }
        catch (Exception ex) when (ShouldFallBack(ex)) { commit = await ThroughGitAsync(ex, git => git.ResolveCommitAsync(HttpsUrl(l), reference, cancel)); }
        return new ResolvedPackage(Scheme, Normalize(spec), commit, reference);
    }

    // Kept for the session: they count against GitHub's rate limit.
    private readonly Dictionary<string, IReadOnlyList<ReleaseInfo>> _releases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IReadOnlyList<string>> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Releases newest first, then the tags that have no release (marked <c>IsTag</c>).</summary>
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
        RepositoryLocator l = Parse(spec);
        string? reference = PinOrDefault(pin) ?? l.Ref;
        string key = $"{l.Owner}/{l.Repository}@{reference}";
        lock (_folders)
            if (_folders.TryGetValue(key, out IReadOnlyList<string>? known)) return known;

        IReadOnlyList<string> folders;
        try { folders = await Api.ListPackageFoldersAsync(l.Owner, l.Repository, reference, cancel); }
        catch (Exception ex) when (ShouldFallBack(ex)) { folders = await ThroughGitAsync(ex, git => git.ListPackageFoldersAsync(HttpsUrl(l), reference, cancel)); }
        lock (_folders) _folders[key] = folders;
        return folders;
    }

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(package.Spec);
        try
        {
            await Api.DownloadArchiveAsync(l.Owner, l.Repository, package.Resolved, archive, null, cancel);
        }
        catch (Exception ex) when (ShouldFallBack(ex))
        {
            archive.SetLength(0);
            await ThroughGitAsync(ex, async git =>
            {
                await new GitSource(git).FetchAsync(package with { Spec = "git:" + HttpsUrl(l) + RepositoryLocator.PathQuery(l.SubPath) }, archive, progress, cancel);
                return true;
            });
        }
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
