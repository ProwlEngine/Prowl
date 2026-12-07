// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

/// <summary>One package from a NuGet search.</summary>
public sealed record NuGetSearchResult(
    string Id,
    string Version,
    string Description,
    string Authors,
    long TotalDownloads,
    bool Verified,
    string ProjectUrl,
    IReadOnlyList<string> Versions,
    string IconUrl = "");

/// <summary>
/// Talks to a NuGet v3 feed (nuget.org by default): search, the version list of a package, and its .nupkg. Endpoints
/// are found through the feed's service index, as every NuGet client does, so any v3 feed works.
/// </summary>
public sealed class NuGetClient
{
    public const string NuGetOrgIndex = "https://api.nuget.org/v3/index.json";

    /// <summary>The largest .nupkg downloaded.</summary>
    public const long MaxPackageBytes = 1L * 1024 * 1024 * 1024;

    private static readonly TimeSpan s_apiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_downloadTimeout = TimeSpan.FromMinutes(10);

    private readonly HttpClient _http;
    private readonly string _serviceIndex;
    // Swapped whole, so a reader on another thread sees both addresses or neither.
    private sealed record Endpoints(string Search, string PackageBase);
    private volatile Endpoints? _endpoints;
    private readonly SemaphoreSlim _endpointLock = new(1, 1);

    public NuGetClient(HttpClient http, string serviceIndex = NuGetOrgIndex)
    {
        _http = http;
        _serviceIndex = serviceIndex;
    }

    /// <summary>The address of a package's page, for nuget.org.</summary>
    public static string GalleryUrl(string id, string? version = null)
        => $"https://www.nuget.org/packages/{Uri.EscapeDataString(id)}" + (string.IsNullOrEmpty(version) ? "" : "/" + Uri.EscapeDataString(version));

    public async Task<IReadOnlyList<NuGetSearchResult>> SearchAsync(string query, bool includePreRelease, int take, CancellationToken cancel, int skip = 0)
    {
        (string search, _) = await EndpointsAsync(cancel).ConfigureAwait(false);
        string url = $"{search}?q={Uri.EscapeDataString(query.Trim())}&skip={Math.Max(skip, 0)}&take={Math.Clamp(take, 1, 100)}&prerelease={(includePreRelease ? "true" : "false")}&semVerLevel=2.0.0";

        using JsonDocument doc = await GetJsonAsync(url, cancel).ConfigureAwait(false);
        var results = new List<NuGetSearchResult>();
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data)) return results;

        foreach (JsonElement item in data.EnumerateArray())
        {
            string id = Str(item, "id");
            if (id.Length == 0) continue;

            List<string> versions = item.TryGetProperty("versions", out JsonElement vs) && vs.ValueKind == JsonValueKind.Array
                ? [.. vs.EnumerateArray().Select(v => Str(v, "version")).Where(v => v.Length > 0)]
                : [];

            string authors = item.TryGetProperty("authors", out JsonElement a)
                ? a.ValueKind == JsonValueKind.Array ? string.Join(", ", a.EnumerateArray().Select(x => x.GetString())) : a.GetString() ?? ""
                : "";

            results.Add(new NuGetSearchResult(
                id,
                Str(item, "version"),
                Str(item, "description"),
                authors,
                item.TryGetProperty("totalDownloads", out JsonElement d) && d.TryGetInt64(out long downloads) ? downloads : 0,
                item.TryGetProperty("verified", out JsonElement ver) && ver.ValueKind == JsonValueKind.True,
                Str(item, "projectUrl"),
                versions,
                Str(item, "iconUrl")));
        }
        return results;
    }

    /// <summary>
    /// The newest version of <paramref name="id"/> that the feed lists, or null when it has none. Unlike
    /// <see cref="GetVersionsAsync"/>, this leaves out versions the author unlisted, so it is the one to install by default.
    /// </summary>
    public async Task<string?> GetLatestListedAsync(string id, bool includePreRelease, CancellationToken cancel)
    {
        CheckId(id);
        (string search, _) = await EndpointsAsync(cancel).ConfigureAwait(false);
        string url = $"{search}?q={Uri.EscapeDataString("packageid:" + id)}&take=1&prerelease={(includePreRelease ? "true" : "false")}&semVerLevel=2.0.0";
        using JsonDocument doc = await GetJsonAsync(url, cancel).ConfigureAwait(false);
        if (!doc.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Array) return null;
        foreach (JsonElement item in data.EnumerateArray())
            if (Str(item, "id").Equals(id, StringComparison.OrdinalIgnoreCase) && Str(item, "version") is { Length: > 0 } version)
                return version;
        return null;
    }

    /// <summary>Every published version of the package, oldest first, unlisted ones included. Empty when the feed has no such package.</summary>
    public async Task<IReadOnlyList<string>> GetVersionsAsync(string id, CancellationToken cancel)
    {
        CheckId(id);
        (_, string packageBase) = await EndpointsAsync(cancel).ConfigureAwait(false);
        using CancellationTokenSource timeout = GitHubClient.Timeout(s_apiTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(() => _http.GetAsync($"{packageBase}{id.ToLowerInvariant()}/index.json", timeout.Token), cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return [];
        EnsureSuccess(response, id);

        // The body counts against the same time limit as the request: a server that stalls part way fails, not hangs.
        await using Stream body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using JsonDocument doc = await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
        return doc.RootElement.TryGetProperty("versions", out JsonElement versions)
            ? [.. versions.EnumerateArray().Select(v => v.GetString() ?? "").Where(v => v.Length > 0)]
            : [];
    }

    /// <summary>Whether <paramref name="id"/> is a NuGet package id: letters, digits, '.', '-' and '_', at most 100 characters.</summary>
    public static bool IsValidId(string? id)
        => !string.IsNullOrEmpty(id) && id.Length <= 100 && char.IsLetterOrDigit(id[0])
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    // An id goes into a URL, so only a valid one is sent.
    private static void CheckId(string id)
    {
        if (!IsValidId(id)) throw new PackageException($"'{id}' is not a valid NuGet package id.");
    }

    /// <summary>Downloads the .nupkg of one version into <paramref name="destination"/>.</summary>
    public async Task DownloadPackageAsync(string id, string version, Stream destination, CancellationToken cancel,
        IProgress<(long Received, long? Total)>? progress = null)
    {
        CheckId(id);
        (_, string packageBase) = await EndpointsAsync(cancel).ConfigureAwait(false);
        string lowerId = id.ToLowerInvariant();
        string lowerVersion = NormalizeVersion(version);
        using CancellationTokenSource timeout = GitHubClient.Timeout(s_downloadTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(() => _http.GetAsync($"{packageBase}{lowerId}/{lowerVersion}/{lowerId}.{lowerVersion}.nupkg",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token), cancel).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new PackageException($"NuGet has no {id} {version}.");
        EnsureSuccess(response, id);
        await GitHubClient.CopyLimitedAsync(response, destination, MaxPackageBytes, $"{id} {version}", progress, timeout.Token, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// A version the way the feed's file paths spell it: lowercase, at least three numbers, a fourth only when it is not
    /// zero, and no build metadata. "13.0" becomes "13.0.0", "1.0.0.0" becomes "1.0.0".
    /// </summary>
    public static string NormalizeVersion(string version)
        => (PackageVersion.TryParse(version, out PackageVersion parsed) ? parsed.ToString() : version.Trim()).ToLowerInvariant();

    /// <summary>The dependencies a .nuspec declares for the framework group closest to <paramref name="framework"/> (such as net11.0).</summary>
    public static IReadOnlyList<(string Id, string Version)> ReadDependencies(XDocument nuspec, string framework, out string? chosenGroup)
    {
        chosenGroup = null;
        XElement? dependencies = nuspec.Descendants().FirstOrDefault(e => e.Name.LocalName == "dependencies");
        if (dependencies == null) return [];

        List<XElement> groups = [.. dependencies.Elements().Where(e => e.Name.LocalName == "group")];
        IEnumerable<XElement> picked;
        if (groups.Count == 0)
        {
            picked = dependencies.Elements().Where(e => e.Name.LocalName == "dependency");
        }
        else
        {
            Dictionary<string, XElement> byFramework = groups
                .GroupBy(g => NuGetFrameworks.Normalize((string?)g.Attribute("targetFramework") ?? ""))
                .ToDictionary(g => g.Key, g => g.First());
            string? best = NuGetFrameworks.BestMatch(byFramework.Keys.Where(k => k.Length > 0), framework);
            XElement? group = best != null ? byFramework[best] : byFramework.GetValueOrDefault("");
            chosenGroup = best;
            picked = group?.Elements().Where(e => e.Name.LocalName == "dependency") ?? [];
        }

        return [.. picked
            .Select(d => (Id: (string?)d.Attribute("id") ?? "", Version: LowerBound((string?)d.Attribute("version") ?? "")))
            .Where(d => d.Id.Length > 0 && d.Version.Length > 0)];
    }

    // "[1.2.0, 2.0.0)" or "1.2.0" -> "1.2.0": the version NuGet restores by default, the lowest it allows.
    private static string LowerBound(string range)
    {
        string trimmed = range.Trim().TrimStart('[', '(');
        int comma = trimmed.IndexOf(',');
        if (comma >= 0) trimmed = trimmed[..comma];
        return trimmed.TrimEnd(']', ')').Trim();
    }

    /// <summary>One version in the feed's registration data.</summary>
    public sealed record NuGetRelease(string Version, bool Listed, DateTimeOffset? Published, string Notes,
        IReadOnlyList<PackageVulnerability>? Vulnerabilities = null, string PackageHash = "", string HashAlgorithm = "");

    /// <summary>Every version with its publish date, whether it is listed and its release notes, oldest first. Empty when the feed has no such package.</summary>
    public async Task<IReadOnlyList<NuGetRelease>> GetReleasesAsync(string id, CancellationToken cancel)
    {
        CheckId(id);
        string? registrations = await RegistrationBaseAsync(cancel).ConfigureAwait(false);
        if (registrations == null) return [];

        var releases = new List<NuGetRelease>();
        JsonDocument index;
        try { index = await GetJsonAsync($"{registrations}{id.ToLowerInvariant()}/index.json", cancel).ConfigureAwait(false); }
        catch (PackageException ex) when (ex.Message.Contains("404", StringComparison.Ordinal)) { return []; }

        using (index)
        {
            if (!index.RootElement.TryGetProperty("items", out JsonElement pages)) return releases;
            int fetched = 0;
            foreach (JsonElement page in pages.EnumerateArray())
            {
                if (page.TryGetProperty("items", out JsonElement inline)) AddLeaves(inline, releases);
                else if (Str(page, "@id") is { Length: > 0 } pageUrl && fetched++ < 20)
                {
                    using JsonDocument fetchedPage = await GetJsonAsync(pageUrl, cancel).ConfigureAwait(false);
                    if (fetchedPage.RootElement.TryGetProperty("items", out JsonElement leaves)) AddLeaves(leaves, releases);
                }
            }
        }
        return releases;

        static void AddLeaves(JsonElement leaves, List<NuGetRelease> into)
        {
            foreach (JsonElement leaf in leaves.EnumerateArray())
            {
                if (!leaf.TryGetProperty("catalogEntry", out JsonElement entry)) continue;
                string version = Str(entry, "version");
                if (version.Length == 0) continue;
                bool listed = !entry.TryGetProperty("listed", out JsonElement l) || l.ValueKind != JsonValueKind.False;
                DateTimeOffset? published = DateTimeOffset.TryParse(Str(entry, "published"), out DateTimeOffset when) ? when : null;
                var vulnerabilities = new List<PackageVulnerability>();
                if (entry.TryGetProperty("vulnerabilities", out JsonElement found) && found.ValueKind == JsonValueKind.Array)
                    foreach (JsonElement v in found.EnumerateArray())
                        vulnerabilities.Add(new PackageVulnerability(Str(v, "advisoryUrl"), SeverityName(Str(v, "severity"))));
                into.Add(new NuGetRelease(version, listed, published, Str(entry, "releaseNotes"), vulnerabilities, Str(entry, "packageHash"), Str(entry, "packageHashAlgorithm")));
            }
        }
    }

    // NuGet gives a severity as a number: 0 low, 1 moderate, 2 high, 3 critical.
    private static string SeverityName(string severity) => severity switch
    {
        "0" => "low", "1" => "moderate", "2" => "high", "3" => "critical", _ => "",
    };

    /// <summary>The registration entry of one version, or null when the feed does not list it.</summary>
    public async Task<NuGetRelease?> GetReleaseAsync(string id, string version, CancellationToken cancel)
    {
        string wanted = NormalizeVersion(version);
        return (await GetReleasesAsync(id, cancel).ConfigureAwait(false)).FirstOrDefault(r => NormalizeVersion(r.Version) == wanted);
    }

    private string? _registrations;
    private bool _registrationsRead;

    private async Task<string?> RegistrationBaseAsync(CancellationToken cancel)
    {
        if (_registrationsRead) return _registrations;
        using JsonDocument doc = await GetJsonAsync(_serviceIndex, cancel).ConfigureAwait(false);
        foreach (JsonElement resource in doc.RootElement.GetProperty("resources").EnumerateArray())
        {
            if (Str(resource, "@type").StartsWith("RegistrationsBaseUrl", StringComparison.Ordinal) && Str(resource, "@id") is { Length: > 0 } url)
            {
                _registrations = url.EndsWith('/') ? url : url + "/";
                break;
            }
        }
        _registrationsRead = true;
        return _registrations;
    }

    private async Task<(string Search, string PackageBase)> EndpointsAsync(CancellationToken cancel)
    {
        if (_endpoints is { } known) return (known.Search, known.PackageBase);
        await _endpointLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (_endpoints is { } again) return (again.Search, again.PackageBase);
            using JsonDocument doc = await GetJsonAsync(_serviceIndex, cancel).ConfigureAwait(false);

            string? search = null, packageBase = null;
            foreach (JsonElement resource in doc.RootElement.GetProperty("resources").EnumerateArray())
            {
                string type = Str(resource, "@type");
                string id = Str(resource, "@id");
                if (search == null && type.StartsWith("SearchQueryService", StringComparison.Ordinal)) search = id;
                if (packageBase == null && type.StartsWith("PackageBaseAddress", StringComparison.Ordinal)) packageBase = id;
            }

            if (search == null || packageBase == null)
                throw new PackageException($"The NuGet feed at {_serviceIndex} does not offer search and downloads.");

            var endpoints = new Endpoints(search, packageBase.EndsWith('/') ? packageBase : packageBase + "/");
            _endpoints = endpoints;
            return (endpoints.Search, endpoints.PackageBase);
        }
        finally
        {
            _endpointLock.Release();
        }
    }

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken cancel)
    {
        using CancellationTokenSource timeout = GitHubClient.Timeout(s_apiTimeout, cancel);
        using HttpResponseMessage response = await SendAsync(() => _http.GetAsync(url, timeout.Token), cancel).ConfigureAwait(false);
        EnsureSuccess(response, url);
        await using Stream body = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(body, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    // A request that runs out of time says so, rather than looking as if the user cancelled it.
    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send, CancellationToken cancel)
    {
        try
        {
            return await send().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException("The NuGet feed did not answer in time. Check the connection and try again.");
        }
    }

    private static void EnsureSuccess(HttpResponseMessage response, string what)
    {
        if (!response.IsSuccessStatusCode)
            throw new PackageException($"NuGet answered {(int)response.StatusCode} {response.ReasonPhrase} for {what}.");
    }

    private static string Str(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out JsonElement v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? ""
            : "";
}

/// <summary>Picking the build of a package that suits the editor's target framework, the way NuGet does for the common cases.</summary>
public static class NuGetFrameworks
{
    /// <summary>The framework user scripts build for.</summary>
    public const string ScriptFramework = "net11.0";

    /// <summary>
    /// The best of <paramref name="available"/> (NuGet folder names such as <c>net8.0</c>, <c>netstandard2.0</c>) for a
    /// project targeting <paramref name="target"/>: the newest <c>netX.Y</c> not above it, else the newest .NET Standard.
    /// Null when nothing is compatible.
    /// </summary>
    public static string? BestMatch(IEnumerable<string> available, string target)
    {
        Version? targetVersion = ParseNet(target);
        string? best = null;
        int bestRank = -1;
        Version bestVersion = new(0, 0);

        foreach (string raw in available)
        {
            string tfm = raw.ToLowerInvariant();
            if (tfm.Contains('-')) continue; // net8.0-windows and the like need a platform the script projects do not target
            int rank;
            Version? version;
            if ((version = ParseNet(tfm)) != null)
            {
                if (targetVersion == null || version > targetVersion) continue;
                rank = 2;
            }
            else if (tfm.StartsWith("netstandard", StringComparison.Ordinal) && Version.TryParse(tfm["netstandard".Length..], out version))
            {
                if (version > new Version(2, 1)) continue;
                rank = 1;
            }
            else continue;

            if (rank > bestRank || rank == bestRank && version > bestVersion)
            {
                best = raw;
                bestRank = rank;
                bestVersion = version;
            }
        }
        return best;
    }

    /// <summary>A nuspec framework name (<c>.NETStandard2.0</c>, <c>.NETCoreApp3.1</c>, <c>net8.0</c>) in folder form, lowercase.</summary>
    public static string Normalize(string framework)
    {
        string f = framework.Trim().ToLowerInvariant();
        if (f.StartsWith(".netstandard", StringComparison.Ordinal)) return "netstandard" + f[".netstandard".Length..];
        if (f.StartsWith(".netcoreapp", StringComparison.Ordinal)) return "netcoreapp" + f[".netcoreapp".Length..];
        return f.TrimStart('.');
    }

    // net5.0 and later (netcoreapp3.1 counts as 3.1), with any platform suffix (net8.0-windows) left out.
    private static Version? ParseNet(string tfm)
    {
        string t = tfm.ToLowerInvariant();
        int dash = t.IndexOf('-');
        if (dash >= 0) t = t[..dash];
        if (t.StartsWith("netcoreapp", StringComparison.Ordinal)) t = t["netcoreapp".Length..];
        else if (t.StartsWith("net", StringComparison.Ordinal) && !t.StartsWith("netstandard", StringComparison.Ordinal) && t.Contains('.')) t = t[3..];
        else return null;
        return Version.TryParse(t, out Version? v) ? v : null;
    }
}
