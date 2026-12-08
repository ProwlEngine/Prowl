// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

using Octokit;
using Octokit.Internal;

namespace Prowl.Editor.Packages;

/// <summary>A tag of a GitHub repository and the commit it points at.</summary>
public readonly record struct GitHubTag(string Name, string Commit);

/// <summary>A repository from a GitHub search.</summary>
public sealed record GitHubRepository(string Owner, string Name, string Description, long Stars, string? AvatarUrl, string? DefaultBranch);

/// <summary>A published GitHub release: the tag it is on, its title and notes.</summary>
public sealed record GitHubRelease(string Tag, string Name, string Body, DateTimeOffset? Published, bool PreRelease);

/// <summary>
/// The little of GitHub the package manager needs: turning a ref into a commit, listing tags, releases and folders,
/// and downloading a commit as a zip. Octokit does the API calls; the zip is one streamed GET, because Octokit can
/// only return an archive as a byte array. Works without an account for public repositories; set <c>GITHUB_TOKEN</c>,
/// <c>GH_TOKEN</c> or <c>PROWL_GITHUB_TOKEN</c> for private ones and a higher rate limit.
/// </summary>
public sealed class GitHubClient
{
    /// <summary>How to give the editor a token, for messages that need one.</summary>
    public const string TokenHint = "set GITHUB_TOKEN (or GH_TOKEN, or PROWL_GITHUB_TOKEN) and restart the editor";

    /// <summary>The largest archive downloaded; a bigger repository is refused rather than left to fill the disk.</summary>
    public const long MaxArchiveBytes = 1L * 1024 * 1024 * 1024;

    private const int MaxTagPages = 50;
    private static readonly TimeSpan s_apiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_downloadTimeout = TimeSpan.FromMinutes(10);

    private readonly Octokit.GitHubClient _api;
    private readonly HttpClient _http;
    private readonly string? _token;
    private readonly string _apiBase;
    private readonly string _codeloadBase;

    /// <summary>Uses <paramref name="handler"/> for every request, which is how tests stand in for GitHub.</summary>
    public GitHubClient(HttpMessageHandler? handler = null, string? token = null, string apiBase = "https://api.github.com", string codeloadBase = "https://codeload.github.com")
    {
        handler ??= PackageHttp.CreateHandler();
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        _apiBase = apiBase.TrimEnd('/');
        _codeloadBase = codeloadBase.TrimEnd('/');
        _http = PackageHttp.Create(handler);

        var credentials = _token == null ? Credentials.Anonymous : new Credentials(_token);
        var connection = new Connection(new Octokit.ProductHeaderValue("Prowl-Editor-PackageManager", "1.0"), new Uri(_apiBase + "/"),
            new InMemoryCredentialStore(credentials), new HttpClientAdapter(() => handler), new SimpleJsonSerializer());
        connection.SetRequestTimeout(s_apiTimeout);
        _api = new Octokit.GitHubClient(connection);
    }

    /// <summary>The token from the environment, if the user has one set.</summary>
    public static string? TokenFromEnvironment()
        => new[] { "PROWL_GITHUB_TOKEN", "GITHUB_TOKEN", "GH_TOKEN" }
            .Select(Environment.GetEnvironmentVariable)
            .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

    public bool HasToken => _token != null;

    /// <summary>The commit <paramref name="reference"/> (a tag, branch or commit; null for the default branch) points at.</summary>
    public async Task<string> ResolveCommitAsync(string owner, string repo, string? reference, CancellationToken cancel)
    {
        if (RepositoryLocator.IsCommitHash(reference)) return reference!.ToLowerInvariant();

        string target = string.IsNullOrEmpty(reference) ? "HEAD" : EscapeRef(reference);
        // Octokit's GetSha1 sends no sha media type, so GitHub answers with the whole commit and it reads back empty.
        var uri = new Uri($"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/commits/{target}", UriKind.Relative);
        string sha = ((await CallAsync(() => _api.Connection.Get<string>(uri, null, "application/vnd.github.sha"), $"{owner}/{repo}", reference, cancel).ConfigureAwait(false)).Body ?? "").Trim();
        if (!RepositoryLocator.IsCommitHash(sha))
            throw new PackageException($"GitHub answered with an unexpected commit id for {owner}/{repo}.");
        return sha.ToLowerInvariant();
    }

    /// <summary>The repository's tags in the order GitHub lists them (not newest first), up to 5000.</summary>
    public async Task<IReadOnlyList<GitHubTag>> ListTagsAsync(string owner, string repo, CancellationToken cancel)
    {
        var options = new ApiOptions { PageSize = 100, PageCount = MaxTagPages };
        IReadOnlyList<RepositoryTag> found = await CallAsync(() => _api.Repository.GetAllTags(owner, repo, options), $"{owner}/{repo}", null, cancel).ConfigureAwait(false);
        return [.. found.Where(t => !string.IsNullOrEmpty(t.Name) && RepositoryLocator.IsCommitHash(t.Commit?.Sha)).Select(t => new GitHubTag(t.Name, t.Commit.Sha))];
    }

    /// <summary>The repository's releases, newest first, drafts left out, up to 500.</summary>
    public async Task<IReadOnlyList<GitHubRelease>> ListReleasesAsync(string owner, string repo, CancellationToken cancel)
    {
        var options = new ApiOptions { PageSize = 100, PageCount = 5 };
        IReadOnlyList<Release> found = await CallAsync(() => _api.Repository.Release.GetAll(owner, repo, options), $"{owner}/{repo}", null, cancel).ConfigureAwait(false);
        return [.. found.Where(r => !r.Draft && !string.IsNullOrEmpty(r.TagName))
            .Select(r => new GitHubRelease(r.TagName, r.Name ?? "", r.Body ?? "", r.PublishedAt, r.Prerelease))];
    }

    /// <summary>The folders of the repository at <paramref name="reference"/> (null for the default branch) that hold a package.json, "" for the root.</summary>
    public async Task<IReadOnlyList<string>> ListPackageFoldersAsync(string owner, string repo, string? reference, CancellationToken cancel)
    {
        string target = string.IsNullOrEmpty(reference) ? "HEAD" : EscapeRef(reference);
        TreeResponse tree = await CallAsync(() => _api.Git.Tree.GetRecursive(owner, repo, target), $"{owner}/{repo}", null, cancel).ConfigureAwait(false);
        if (tree?.Tree == null) throw new PackageException($"GitHub answered with an unexpected listing for {owner}/{repo}.");
        List<string> folders = GitClient.PackageFoldersIn(tree.Tree.Select(node => node.Path ?? ""));
        // A listing GitHub cut short may miss folders, so it is read through git instead.
        if (tree.Truncated)
            throw new GitHubListingTruncatedException($"{owner}/{repo} is too large for GitHub to list whole.");
        return folders;
    }

    /// <summary>Searches repositories, most starred first. <paramref name="skip"/> should be a multiple of <paramref name="take"/> (at most 100).</summary>
    public async Task<IReadOnlyList<GitHubRepository>> SearchRepositoriesAsync(string query, int skip, int take, CancellationToken cancel)
    {
        take = Math.Clamp(take, 1, 100);
        var request = new SearchRepositoriesRequest(query)
        {
            SortField = RepoSearchSort.Stars,
            Order = SortDirection.Descending,
            PerPage = take,
            Page = Math.Max(skip, 0) / take + 1,
        };
        SearchRepositoryResult result = await CallAsync(() => _api.Search.SearchRepo(request), "GitHub search", null, cancel, SearchLimit).ConfigureAwait(false);
        return [.. result.Items.Where(r => !string.IsNullOrEmpty(r.Name) && !string.IsNullOrEmpty(r.Owner?.Login))
            .Select(r => new GitHubRepository(r.Owner.Login, r.Name, r.Description ?? "", r.StargazersCount, r.Owner.AvatarUrl, r.DefaultBranch ?? ""))];
    }

    /// <summary>
    /// Downloads <paramref name="reference"/> as a zip into <paramref name="destination"/>, reporting the bytes received
    /// and, when the server says, how many are coming. Anonymous downloads go to codeload, which does not count against
    /// the API rate limit.
    /// </summary>
    public async Task DownloadArchiveAsync(string owner, string repo, string reference, Stream destination,
        IProgress<(long Received, long? Total)>? progress, CancellationToken cancel)
    {
        // With the API limit used up, a public repository still downloads from codeload, which the limit does not cover.
        bool limited;
        lock (_limitLock) limited = _limits.TryGetValue(CoreLimit, out (DateTimeOffset Until, string Message) core) && DateTimeOffset.Now < core.Until;
        bool viaApi = _token != null && !limited;
        // codeload keeps a limit of its own, which says nothing about the API's.
        string limit = viaApi ? CoreLimit : CodeloadLimit;
        lock (_limitLock)
            if (_limits.TryGetValue(limit, out (DateTimeOffset Until, string Message) used) && DateTimeOffset.Now < used.Until)
                throw new PackageRateLimitException(used.Message, used.Until);
        using var request = new HttpRequestMessage(HttpMethod.Get, viaApi
            ? $"{_apiBase}/repos/{owner}/{repo}/zipball/{EscapeRef(reference)}"
            : $"{_codeloadBase}/{owner}/{repo}/zip/{EscapeRef(reference)}");
        if (viaApi) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);

        using CancellationTokenSource timeout = Timeout(s_downloadTimeout, cancel);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException("GitHub did not answer in time. Check the connection and try again.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                bool rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests
                    || response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remaining) && remaining.FirstOrDefault() == "0";
                DateTimeOffset? reset = response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? resets) && long.TryParse(resets.FirstOrDefault(), out long epoch)
                    ? DateTimeOffset.FromUnixTimeSeconds(epoch) : null;
                throw Failure(response.StatusCode, rateLimited, reset, response.ReasonPhrase, $"{owner}/{repo}", reference, limit, tokenSent: viaApi);
            }
            await CopyLimitedAsync(response, destination, MaxArchiveBytes, $"{owner}/{repo}", progress, timeout.Token, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Copies a response body to <paramref name="destination"/>, counting what arrives rather than trusting
    /// Content-Length, and refusing past <paramref name="maxBytes"/>.
    /// </summary>
    internal static async Task CopyLimitedAsync(HttpResponseMessage response, Stream destination, long maxBytes, string what,
        IProgress<(long Received, long? Total)>? progress, CancellationToken timeout, CancellationToken cancel)
    {
        long? declared = response.Content.Headers.ContentLength;
        string limit = $"{maxBytes / (1024 * 1024):N0} MB";
        if (declared > maxBytes)
            throw new PackageException($"{what} is {declared / (1024 * 1024):N0} MB, over the {limit} download limit.");

        try
        {
            await using Stream body = await response.Content.ReadAsStreamAsync(timeout).ConfigureAwait(false);
            byte[] buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, timeout).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > maxBytes) throw new PackageException($"{what} is over the {limit} download limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), timeout).ConfigureAwait(false);
                progress?.Report((total, declared));
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException($"Downloading {what} took too long and was stopped. Check the connection and try again.");
        }
    }

    /// <summary>A token that fires when <paramref name="cancel"/> does or <paramref name="after"/> has passed.</summary>
    internal static CancellationTokenSource Timeout(TimeSpan after, CancellationToken cancel)
    {
        CancellationTokenSource source = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        source.CancelAfter(after);
        return source;
    }

    // Once GitHub says a limit is used up, every call it covers fails the same way until it lifts, so the rest of a
    // batch is answered here rather than spending requests to hear it again. Search has a limit of its own.
    private const string CoreLimit = "core";
    private const string SearchLimit = "search";
    private const string CodeloadLimit = "codeload";
    private readonly object _limitLock = new();
    private readonly Dictionary<string, (DateTimeOffset Until, string Message)> _limits = [];

    // Octokit calls take no cancellation token, so a cancel abandons the call rather than stopping it.
    private async Task<T> CallAsync<T>(Func<Task<T>> call, string repo, string? reference, CancellationToken cancel, string limit = CoreLimit)
    {
        lock (_limitLock)
            if (_limits.TryGetValue(limit, out (DateTimeOffset Until, string Message) used) && DateTimeOffset.Now < used.Until)
                throw new PackageRateLimitException(used.Message, used.Until);

        try
        {
            return await call().WaitAsync(cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException("GitHub did not answer in time. Check the connection and try again.");
        }
        catch (ApiException ex)
        {
            // Octokit names a rate limit from the response text; the headers say it whatever the text is.
            IReadOnlyDictionary<string, string>? headers = ex.HttpResponse?.Headers;
            bool rateLimited = ex is RateLimitExceededException or SecondaryRateLimitExceededException || ex.StatusCode == HttpStatusCode.TooManyRequests
                || Header(headers, "X-RateLimit-Remaining") == "0";
            DateTimeOffset? reset = (ex as RateLimitExceededException)?.Reset
                ?? (long.TryParse(Header(headers, "X-RateLimit-Reset"), out long seconds) ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null);
            throw Failure(ex.StatusCode, rateLimited, reset, ex.Message, repo, reference, limit);
        }
    }

    private static string? Header(IReadOnlyDictionary<string, string>? headers, string name)
        => headers?.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

    // A branch such as feature/x keeps its slashes; GitHub reads an escaped one as part of a single name.
    private static string EscapeRef(string reference) => string.Join('/', reference.Split('/').Select(Uri.EscapeDataString));

    private PackageException Failure(HttpStatusCode status, bool rateLimited, DateTimeOffset? reset, string? detail, string repo, string? reference, string limit, bool tokenSent = true)
    {
        string what = reference == null ? repo : $"'{reference}' in {repo}";
        switch (status)
        {
            case HttpStatusCode.NotFound:
                return new GitHubAccessException(_token == null
                    ? $"Could not find {what} on GitHub. Check the spelling. If the repository is private, {TokenHint}."
                    : $"Could not find {what} on GitHub, or the GitHub token the editor was started with cannot read it.", tokenLacksAccess: tokenSent);

            // GitHub read the repository but found no commit for the ref.
            case HttpStatusCode.UnprocessableEntity:
                return new GitHubAccessException(_token == null
                    ? $"Could not find {what} on GitHub. Check the spelling. If the repository is private, {TokenHint}."
                    : $"Could not find {what} on GitHub.", tokenLacksAccess: false);

            case HttpStatusCode.Unauthorized:
                return new GitHubTokenRefusedException($"GitHub refused the token the editor was started with; it may have expired. To use a new one, {TokenHint}.");

            case HttpStatusCode.Forbidden:
            case HttpStatusCode.TooManyRequests:
                if (rateLimited)
                {
                    string raise = _token == null ? $" To raise the limit, {TokenHint}." : "";
                    string message = reset is { } r
                        ? $"GitHub's rate limit is used up until {r.ToLocalTime():t}.{raise}"
                        : $"GitHub's rate limit is used up. Try again later.{raise}";
                    lock (_limitLock) _limits[limit] = (reset ?? DateTimeOffset.Now.AddMinutes(1), message);
                    return new PackageRateLimitException(message, reset);
                }
                return new GitHubAccessException($"GitHub denied access to {what}. The token may be missing a scope or SSO authorization.", tokenLacksAccess: tokenSent);

            default:
                return new PackageException($"GitHub answered {(int)status} {detail} for {what}.");
        }
    }
}
