// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>A tag of a GitHub repository and the commit it points at.</summary>
public readonly record struct GitHubTag(string Name, string Commit);

/// <summary>A repository from a GitHub search.</summary>
public sealed record GitHubRepository(string Owner, string Name, string Description, long Stars, string? AvatarUrl, string? DefaultBranch);

/// <summary>A published GitHub release: the tag it is on, its title and notes.</summary>
public sealed record GitHubRelease(string Tag, string Name, string Body, DateTimeOffset? Published, bool PreRelease);

/// <summary>
/// The little of GitHub the package manager needs: turning a ref into a commit, listing tags, and downloading a
/// commit as a zip. Used for github.com when git isn't installed, or can't reach it (see <see cref="GitClient"/>).
/// Works without an account for public repositories; set <c>GITHUB_TOKEN</c>, <c>GH_TOKEN</c> or
/// <c>PROWL_GITHUB_TOKEN</c> for private ones and a higher rate limit.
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

    private readonly HttpClient _http;
    private readonly string? _token;
    private readonly string _apiBase;
    private readonly string _codeloadBase;

    public GitHubClient(HttpClient http, string? token = null, string apiBase = "https://api.github.com", string codeloadBase = "https://codeload.github.com")
    {
        _http = http;
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
        _apiBase = apiBase.TrimEnd('/');
        _codeloadBase = codeloadBase.TrimEnd('/');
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
        if (GitHubLocator.IsCommitHash(reference)) return reference!.ToLowerInvariant();

        string target = string.IsNullOrEmpty(reference) ? "HEAD" : EscapeRef(reference);
        using HttpRequestMessage request = Api(HttpMethod.Get, $"/repos/{owner}/{repo}/commits/{target}");
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.sha"));

        using CancellationTokenSource timeout = Timeout(s_apiTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token, cancel).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, $"{owner}/{repo}", reference, cancel).ConfigureAwait(false);

        string sha = (await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false)).Trim();
        if (!GitHubLocator.IsCommitHash(sha))
            throw new PackageException($"GitHub answered with an unexpected commit id for {owner}/{repo}.");
        return sha.ToLowerInvariant();
    }

    /// <summary>The repository's tags in the order GitHub lists them (not newest first), up to 5000.</summary>
    public async Task<IReadOnlyList<GitHubTag>> ListTagsAsync(string owner, string repo, CancellationToken cancel)
    {
        var tags = new List<GitHubTag>();
        for (int page = 1; page <= MaxTagPages; page++)
        {
            using HttpRequestMessage request = Api(HttpMethod.Get, $"/repos/{owner}/{repo}/tags?per_page=100&page={page}");
            using CancellationTokenSource timeout = Timeout(s_apiTimeout, cancel);
            using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token, cancel).ConfigureAwait(false);
            await ThrowIfFailedAsync(response, $"{owner}/{repo}", null, cancel).ConfigureAwait(false);

            await using Stream body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
            using JsonDocument doc = await JsonDocument.ParseAsync(body, cancellationToken: cancel).ConfigureAwait(false);

            int count = 0;
            foreach (JsonElement tag in doc.RootElement.EnumerateArray())
            {
                count++;
                string? name = tag.TryGetProperty("name", out JsonElement n) ? n.GetString() : null;
                string? sha = tag.TryGetProperty("commit", out JsonElement c) && c.TryGetProperty("sha", out JsonElement s) ? s.GetString() : null;
                if (!string.IsNullOrEmpty(name) && GitHubLocator.IsCommitHash(sha)) tags.Add(new GitHubTag(name, sha!));
            }
            if (count < 100) break;
        }
        return tags;
    }

    /// <summary>The repository's releases, newest first, drafts left out, up to 500.</summary>
    public async Task<IReadOnlyList<GitHubRelease>> ListReleasesAsync(string owner, string repo, CancellationToken cancel)
    {
        var releases = new List<GitHubRelease>();
        for (int page = 1; page <= 5; page++)
        {
            using JsonDocument doc = await GetApiJsonAsync($"/repos/{owner}/{repo}/releases?per_page=100&page={page}", $"{owner}/{repo}", cancel).ConfigureAwait(false);
            int count = 0;
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                count++;
                if (item.TryGetProperty("draft", out JsonElement draft) && draft.ValueKind == JsonValueKind.True) continue;
                string? tag = item.TryGetProperty("tag_name", out JsonElement t) ? t.GetString() : null;
                if (string.IsNullOrEmpty(tag)) continue;
                string Text(string name) => item.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                DateTimeOffset? published = DateTimeOffset.TryParse(Text("published_at"), out DateTimeOffset when) ? when : null;
                releases.Add(new GitHubRelease(tag, Text("name"), Text("body"), published,
                    item.TryGetProperty("prerelease", out JsonElement pre) && pre.ValueKind == JsonValueKind.True));
            }
            if (count < 100) break;
        }
        return releases;
    }

    /// <summary>The folders of the repository at <paramref name="reference"/> (null for the default branch) that hold a package.json, "" for the root.</summary>
    public async Task<IReadOnlyList<string>> ListPackageFoldersAsync(string owner, string repo, string? reference, CancellationToken cancel)
    {
        string target = string.IsNullOrEmpty(reference) ? "HEAD" : EscapeRef(reference);
        using JsonDocument doc = await GetApiJsonAsync($"/repos/{owner}/{repo}/git/trees/{target}?recursive=1", $"{owner}/{repo}", cancel).ConfigureAwait(false);
        var folders = new List<string>();
        if (!doc.RootElement.TryGetProperty("tree", out JsonElement tree)) return folders;
        foreach (JsonElement node in tree.EnumerateArray())
        {
            string path = node.TryGetProperty("path", out JsonElement p) ? p.GetString() ?? "" : "";
            if (path != "package.json" && !path.EndsWith("/package.json", StringComparison.Ordinal)) continue;
            string folder = path.Length == "package.json".Length ? "" : path[..^("/package.json".Length)];
            if (folder.Split('/').Any(seg => seg.StartsWith('.') || seg == "node_modules")) continue;
            folders.Add(folder);
        }
        return [.. folders.Order(StringComparer.Ordinal)];
    }

    /// <summary>Searches repositories, most starred first. <paramref name="skip"/> should be a multiple of <paramref name="take"/> (at most 100).</summary>
    public async Task<IReadOnlyList<GitHubRepository>> SearchRepositoriesAsync(string query, int skip, int take, CancellationToken cancel)
    {
        take = Math.Clamp(take, 1, 100);
        int page = Math.Max(skip, 0) / take + 1;
        string path = $"/search/repositories?q={Uri.EscapeDataString(query)}&sort=stars&order=desc&per_page={take}&page={page}";
        using JsonDocument doc = await GetApiJsonAsync(path, "GitHub search", cancel).ConfigureAwait(false);
        var found = new List<GitHubRepository>();
        if (!doc.RootElement.TryGetProperty("items", out JsonElement items)) return found;
        foreach (JsonElement item in items.EnumerateArray())
        {
            string Text(JsonElement e, string name) => e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            string name = Text(item, "name");
            string owner = item.TryGetProperty("owner", out JsonElement o) ? Text(o, "login") : "";
            if (name.Length == 0 || owner.Length == 0) continue;
            long stars = item.TryGetProperty("stargazers_count", out JsonElement st) && st.TryGetInt64(out long n) ? n : 0;
            found.Add(new GitHubRepository(owner, name, Text(item, "description"), stars,
                item.TryGetProperty("owner", out JsonElement ow) ? Text(ow, "avatar_url") : null, Text(item, "default_branch")));
        }
        return found;
    }

    private async Task<JsonDocument> GetApiJsonAsync(string path, string repo, CancellationToken cancel)
    {
        using HttpRequestMessage request = Api(HttpMethod.Get, path);
        using CancellationTokenSource timeout = Timeout(s_apiTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token, cancel).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, repo, null, cancel).ConfigureAwait(false);
        await using Stream body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(body, cancellationToken: cancel).ConfigureAwait(false);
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
        lock (_limitLock) limited = DateTimeOffset.Now < _limitedUntil;
        using HttpRequestMessage request = _token != null && !limited
            ? Api(HttpMethod.Get, $"/repos/{owner}/{repo}/zipball/{EscapeRef(reference)}")
            : new HttpRequestMessage(HttpMethod.Get, $"{_codeloadBase}/{owner}/{repo}/zip/{EscapeRef(reference)}");

        using CancellationTokenSource timeout = Timeout(s_downloadTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token, cancel).ConfigureAwait(false);
        await ThrowIfFailedAsync(response, $"{owner}/{repo}", reference, cancel).ConfigureAwait(false);
        await CopyLimitedAsync(response, destination, MaxArchiveBytes, $"{owner}/{repo}", progress, timeout.Token, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Copies a response body to <paramref name="destination"/>, counting what arrives rather than trusting
    /// Content-Length, and refusing past <paramref name="maxBytes"/>. Shared with the NuGet download.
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

    // Once GitHub says the API limit is used up, every API call fails the same way until it lifts, so the rest of a
    // batch is answered here rather than spending requests to hear it again.
    private readonly object _limitLock = new();
    private DateTimeOffset _limitedUntil = DateTimeOffset.MinValue;
    private string _limitMessage = "";

    // A request that runs out of time says so, rather than looking as if the user cancelled it.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpCompletionOption completion, CancellationToken timeout, CancellationToken cancel)
    {
        if (request.RequestUri?.ToString().StartsWith(_apiBase, StringComparison.OrdinalIgnoreCase) == true)
        {
            lock (_limitLock)
                if (DateTimeOffset.Now < _limitedUntil) throw new PackageRateLimitException(_limitMessage, _limitedUntil);
        }

        try
        {
            return await _http.SendAsync(request, completion, timeout).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException("GitHub did not answer in time. Check the connection and try again.");
        }
    }

    // A branch such as feature/x keeps its slashes; GitHub reads an escaped one as part of a single name.
    private static string EscapeRef(string reference) => string.Join('/', reference.Split('/').Select(Uri.EscapeDataString));

    private HttpRequestMessage Api(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _apiBase + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (_token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        return request;
    }

    private async Task ThrowIfFailedAsync(HttpResponseMessage response, string repo, string? reference, CancellationToken cancel)
    {
        if (response.IsSuccessStatusCode) return;

        string what = reference == null ? repo : $"'{reference}' in {repo}";
        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
            case HttpStatusCode.UnprocessableEntity:
                throw new GitHubAccessException(_token == null
                    ? $"Could not find {what} on GitHub. Check the spelling. If the repository is private, {TokenHint}."
                    : $"Could not find {what} on GitHub, or the GitHub token the editor was started with cannot read it.");

            case HttpStatusCode.Unauthorized:
                throw new GitHubAccessException($"GitHub refused the token the editor was started with; it may have expired. To use a new one, {TokenHint}.");

            case HttpStatusCode.Forbidden:
            case HttpStatusCode.TooManyRequests:
                if (IsRateLimited(response, out DateTimeOffset? reset))
                {
                    string raise = _token == null ? $" To raise the limit, {TokenHint}." : "";
                    string message = reset is { } r
                        ? $"GitHub's rate limit is used up until {r.ToLocalTime():t}.{raise}"
                        : $"GitHub's rate limit is used up. Try again later.{raise}";
                    lock (_limitLock)
                    {
                        _limitedUntil = reset ?? DateTimeOffset.Now.AddMinutes(1);
                        _limitMessage = message;
                    }
                    throw new PackageRateLimitException(message, reset);
                }
                throw new PackageException($"GitHub denied access to {what}.");

            default:
                string body = "";
                try { body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false); }
                catch (Exception) { }
                throw new PackageException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase} for {what}.{(body.Length is > 0 and < 300 ? " " + body : "")}");
        }
    }

    private static bool IsRateLimited(HttpResponseMessage response, out DateTimeOffset? reset)
    {
        reset = null;
        if (response.Headers.TryGetValues("x-ratelimit-reset", out IEnumerable<string>? resets)
            && long.TryParse(resets.FirstOrDefault(), out long epoch))
            reset = DateTimeOffset.FromUnixTimeSeconds(epoch);

        return response.StatusCode == HttpStatusCode.TooManyRequests
            || response.Headers.TryGetValues("x-ratelimit-remaining", out IEnumerable<string>? remaining) && remaining.FirstOrDefault() == "0";
    }
}
