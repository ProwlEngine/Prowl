// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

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
/// Talks to a NuGet v3 feed (nuget.org by default) through NuGet.Protocol: search, the version list of a package, and
/// its .nupkg. The library finds the endpoints through the feed's service index, so any v3 feed works.
/// </summary>
public sealed class NuGetClient
{
    public const string NuGetOrgIndex = "https://api.nuget.org/v3/index.json";

    /// <summary>The largest .nupkg downloaded.</summary>
    public const long MaxPackageBytes = 1L * 1024 * 1024 * 1024;

    private static readonly TimeSpan s_apiTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan s_downloadTimeout = TimeSpan.FromMinutes(10);

    private readonly SourceRepository _repository;
    private readonly string _host;

    internal string Host => _host;
    internal string ServiceIndex { get; }
    private readonly string? _setupProblem;
    // Our own cache holds the archives, so NuGet's is neither read nor filled.
    private readonly SourceCacheContext _cache = new() { NoCache = true, DirectDownload = true };
    private readonly ILogger _log = NullLogger.Instance;

    /// <summary>
    /// Uses <paramref name="handler"/> for every request, which is how tests stand in for a feed. A <paramref name="password"/>
    /// is sent as basic authentication to the feed's own host only, and never over plain http except to localhost.
    /// <paramref name="setupProblem"/> is an error to report on first use, for a feed that cannot be reached as configured.
    /// </summary>
    public NuGetClient(string serviceIndex = NuGetOrgIndex, HttpMessageHandler? handler = null, string? username = null, string? password = null, string? setupProblem = null)
    {
        var uri = new Uri(serviceIndex);
        _host = uri.Host;
        ServiceIndex = serviceIndex;
        _setupProblem = setupProblem;
        bool signedIn = !string.IsNullOrEmpty(password);
        if (signedIn && uri.Scheme != Uri.UriSchemeHttps && !uri.IsLoopback)
            _setupProblem ??= $"The feed {_host} is not https, so its sign-in would be sent unencrypted. Use an https address.";

        var providers = new List<INuGetResourceProvider>(Repository.Provider.GetCoreV3().Select(p => p.Value));
        if (signedIn && _setupProblem == null)
            handler = new BasicAuthHandler(uri.Host, username ?? "", password!) { InnerHandler = handler ?? PackageHttp.CreateHandler() };
        if (handler != null) providers.Insert(0, new HandlerProvider(handler));
        _repository = new SourceRepository(new NuGet.Configuration.PackageSource(serviceIndex), providers);
        _http = new Lazy<HttpClient>(() => PackageHttp.Create(handler ?? PackageHttp.CreateHandler()));
    }

    // Downloads go through this rather than the library, which writes the whole body to disk before the size limit applies.
    private readonly Lazy<HttpClient> _http;

    // Sends the sign-in before being asked, to the feed's own host only, so it never goes to another one a service index names.
    private sealed class BasicAuthHandler(string host, string username, string password) : DelegatingHandler
    {
        private readonly string _value = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(username + ":" + password));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            // Never in the clear: an https index can still name an http resource on its own host.
            if (request.RequestUri is { } uri && string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback))
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", _value);
            return base.SendAsync(request, cancel);
        }
    }

    private sealed class HandlerProvider(HttpMessageHandler handler)
        : ResourceProvider(typeof(HttpHandlerResource), nameof(HandlerProvider), nameof(HttpHandlerResourceV3Provider))
    {
        public override Task<Tuple<bool, INuGetResource?>> TryCreate(SourceRepository source, CancellationToken token)
            => Task.FromResult(Tuple.Create<bool, INuGetResource?>(true, new HttpHandlerResourceV3(new HttpClientHandler(), handler)));
    }

    /// <summary>The address of a package's page, for nuget.org.</summary>
    public static string GalleryUrl(string id, string? version = null)
        => $"https://www.nuget.org/packages/{Uri.EscapeDataString(id)}" + (string.IsNullOrEmpty(version) ? "" : "/" + Uri.EscapeDataString(version));

    public async Task<IReadOnlyList<NuGetSearchResult>> SearchAsync(string query, bool includePreRelease, int take, CancellationToken cancel, int skip = 0)
    {
        return await CallAsync(s_apiTimeout, "NuGet search", cancel, async token =>
        {
            PackageSearchResource search = await _repository.GetResourceAsync<PackageSearchResource>(token).ConfigureAwait(false);
            IEnumerable<IPackageSearchMetadata> found = await search.SearchAsync(query.Trim(), new SearchFilter(includePreRelease),
                Math.Max(skip, 0), Math.Clamp(take, 1, 100), _log, token).ConfigureAwait(false);

            var results = new List<NuGetSearchResult>();
            foreach (IPackageSearchMetadata item in found)
            {
                IEnumerable<VersionInfo> versions = await item.GetVersionsAsync().ConfigureAwait(false);
                results.Add(new NuGetSearchResult(item.Identity.Id, item.Identity.Version.ToNormalizedString(), item.Description ?? "", item.Authors ?? "",
                    item.DownloadCount ?? 0, item.PrefixReserved, item.ProjectUrl?.ToString() ?? "",
                    [.. versions.Select(v => v.Version.ToNormalizedString())], item.IconUrl?.ToString() ?? ""));
            }
            return (IReadOnlyList<NuGetSearchResult>)results;
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The newest version of <paramref name="id"/> that the feed lists, or null when it has none. Unlike
    /// <see cref="GetVersionsAsync"/>, this leaves out versions the author unlisted, so it is the one to install by default.
    /// A feed that keeps no release details can't say which are unlisted, so its newest version is taken.
    /// </summary>
    public async Task<string?> GetLatestListedAsync(string id, bool includePreRelease, CancellationToken cancel)
    {
        CheckId(id);
        return await CallAsync(s_apiTimeout, id, cancel, async token =>
        {
            IEnumerable<NuGetVersion> versions;
            if (await MetadataAsync(token).ConfigureAwait(false) is { } resource)
                versions = (await resource.GetMetadataAsync(id, includePreRelease, includeUnlisted: false, _cache, _log, token).ConfigureAwait(false)).Select(m => m.Identity.Version);
            else
            {
                FindPackageByIdResource flat = await _repository.GetResourceAsync<FindPackageByIdResource>(token).ConfigureAwait(false);
                versions = (await flat.GetAllVersionsAsync(id, _cache, _log, token).ConfigureAwait(false) ?? []).Where(v => includePreRelease || !v.IsPrerelease);
            }
            return versions.Order().LastOrDefault()?.ToNormalizedString();
        }).ConfigureAwait(false);
    }

    // The release details of the feed, or null for a v3 feed that only lists versions. An older OData feed always has them.
    private async Task<PackageMetadataResource?> MetadataAsync(CancellationToken token)
    {
        ServiceIndexResourceV3? index = await _repository.GetResourceAsync<ServiceIndexResourceV3>(token).ConfigureAwait(false);
        if (index != null && index.GetServiceEntryUris(ServiceTypes.RegistrationsBaseUrl).Count == 0) return null;
        return await _repository.GetResourceAsync<PackageMetadataResource>(token).ConfigureAwait(false);
    }

    /// <summary>Every published version of the package, oldest first, unlisted ones included. Empty when the feed has no such package.</summary>
    public async Task<IReadOnlyList<string>> GetVersionsAsync(string id, CancellationToken cancel)
    {
        CheckId(id);
        return await CallAsync(s_apiTimeout, id, cancel, async token =>
        {
            FindPackageByIdResource resource = await _repository.GetResourceAsync<FindPackageByIdResource>(token).ConfigureAwait(false);
            IEnumerable<NuGetVersion> versions = await resource.GetAllVersionsAsync(id, _cache, _log, token).ConfigureAwait(false);
            return (IReadOnlyList<string>)[.. (versions ?? []).Order().Select(v => v.ToNormalizedString())];
        }).ConfigureAwait(false);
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

    /// <summary>Downloads the .nupkg of one version into <paramref name="destination"/>, refusing one over <see cref="MaxPackageBytes"/>.</summary>
    public async Task DownloadPackageAsync(string id, string version, Stream destination, CancellationToken cancel)
    {
        CheckId(id);
        if (!NuGetVersion.TryParse(version, out NuGetVersion? parsed))
            throw new PackageException($"'{version}' is not a NuGet version.");

        string what = $"{id} {version}";
        bool found = await CallAsync(s_downloadTimeout, what, cancel, async token =>
        {
            // The flat container address, as the protocol lays it out, read with the limit counted as it arrives.
            ServiceIndexResourceV3? index = await _repository.GetResourceAsync<ServiceIndexResourceV3>(token).ConfigureAwait(false);
            Uri? baseAddress = index?.GetServiceEntryUri("PackageBaseAddress/3.0.0");
            if (baseAddress != null)
            {
                string lowerId = id.ToLowerInvariant(), lowerVersion = parsed.ToNormalizedString().ToLowerInvariant();
                if (!baseAddress.AbsolutePath.EndsWith('/')) baseAddress = new Uri(baseAddress.GetLeftPart(UriPartial.Path) + "/");
                var url = new Uri(baseAddress, $"{lowerId}/{lowerVersion}/{lowerId}.{lowerVersion}.nupkg");
                using HttpResponseMessage response = await _http.Value.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
                if (!response.IsSuccessStatusCode) throw new PackageException($"The NuGet feed {_host} answered {(int)response.StatusCode} {response.ReasonPhrase} for {what}.");
                await GitHubClient.CopyLimitedAsync(response, destination, MaxPackageBytes, what, null, token, cancel).ConfigureAwait(false);
                return true;
            }
            FindPackageByIdResource resource = await _repository.GetResourceAsync<FindPackageByIdResource>(token).ConfigureAwait(false);
            return await resource.CopyNupkgToStreamAsync(id, parsed, new LimitedStream(destination, MaxPackageBytes, what), _cache, _log, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
        if (!found) throw new PackageException($"NuGet has no {id} {version}.");
    }

    // The library knows no size limit, so the stream it writes to refuses to grow past one.
    private sealed class LimitedStream(Stream inner, long max, string what) : Stream
    {
        private long _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { Count(count); inner.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Count(buffer.Length); inner.Write(buffer); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancel = default) { Count(buffer.Length); return inner.WriteAsync(buffer, cancel); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancel) { Count(count); return inner.WriteAsync(buffer, offset, count, cancel); }
        private void Count(int bytes)
        {
            _written += bytes;
            if (_written > max) throw new PackageException($"{what} is over the {max / (1024 * 1024):N0} MB download limit.");
        }
    }

    /// <summary>
    /// A version the way the feed's file paths spell it: lowercase, at least three numbers, a fourth only when it is not
    /// zero, and no build metadata. "13.0" becomes "13.0.0", "1.0.0.0" becomes "1.0.0".
    /// </summary>
    public static string NormalizeVersion(string version)
        => (PackageVersion.TryParse(version, out PackageVersion parsed) ? parsed.ToString() : version.Trim()).ToLowerInvariant();

    /// <summary>The dependencies a .nuspec declares for the framework group closest to <paramref name="framework"/> (such as net11.0).</summary>
    public static IReadOnlyList<(string Id, string Version, string Range)> ReadDependencies(XDocument nuspec, string framework, out string? chosenGroup)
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

        // A dependency with no version takes any, which NuGet restores as the lowest.
        static string RangeOf(XElement d) => ((string?)d.Attribute("version"))?.Trim() is { Length: > 0 } v ? v : "(, )";
        return [.. picked
            .Select(d => (Id: (string?)d.Attribute("id") ?? "", Version: AsRange(RangeOf(d)), Range: RangeOf(d)))
            .Where(d => d.Id.Length > 0)];
    }

    // A bare "1.2.0" in a nuspec means 1.2.0 or newer, so it becomes "[1.2.0, )" rather than an exact pin.
    private static string AsRange(string range)
        => VersionRange.TryParse(range, out VersionRange? parsed) ? parsed.ToNormalizedString() : range.Trim();

    /// <summary>One version in the feed's registration data.</summary>
    public sealed record NuGetRelease(string Version, bool Listed, DateTimeOffset? Published, IReadOnlyList<PackageVulnerability>? Vulnerabilities = null);

    /// <summary>
    /// Every version with its publish date, whether it is listed and its known vulnerabilities, oldest first. Empty when
    /// the feed has no such package, and null when the feed keeps no release details, only a list of versions.
    /// </summary>
    public async Task<IReadOnlyList<NuGetRelease>?> GetReleasesAsync(string id, CancellationToken cancel)
    {
        CheckId(id);
        return await CallAsync(s_apiTimeout, id, cancel, async token =>
        {
            if (await MetadataAsync(token).ConfigureAwait(false) is not { } resource) return null;
            IEnumerable<IPackageSearchMetadata> all = await resource.GetMetadataAsync(id, includePrerelease: true, includeUnlisted: true, _cache, _log, token).ConfigureAwait(false);
            return (IReadOnlyList<NuGetRelease>?)[.. all.OrderBy(m => m.Identity.Version).Select(m => new NuGetRelease(
                m.Identity.Version.ToNormalizedString(), m.IsListed, m.Published,
                [.. (m.Vulnerabilities ?? []).Select(v => new PackageVulnerability(v.AdvisoryUrl?.ToString() ?? "", SeverityName(v.Severity)))]))];
        }).ConfigureAwait(false);
    }

    // NuGet gives a severity as a number: 0 low, 1 moderate, 2 high, 3 critical.
    private static string SeverityName(int severity) => severity switch
    {
        0 => "low", 1 => "moderate", 2 => "high", 3 => "critical", _ => "",
    };

    // A request that runs out of time says so rather than looking as if the user cancelled it, and a feed that answers
    // with a status or not at all becomes the error the panel already knows how to show.
    private async Task<T> CallAsync<T>(TimeSpan limit, string what, CancellationToken cancel, Func<CancellationToken, Task<T>> call)
    {
        if (_setupProblem != null) throw new PackageException(_setupProblem);
        using CancellationTokenSource timeout = GitHubClient.Timeout(limit, cancel);
        try
        {
            return await call(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new PackageException($"The NuGet feed {_host} did not answer in time. Check the connection and try again.");
        }
        // NuGet wraps a cancellation in FatalProtocolException, which must still read as a cancel or a timeout.
        catch (FatalProtocolException) when (timeout.IsCancellationRequested)
        {
            cancel.ThrowIfCancellationRequested();
            throw new PackageException($"The NuGet feed {_host} did not answer in time. Check the connection and try again.");
        }
        catch (FatalProtocolException ex) when (ex.InnerException is HttpRequestException http)
        {
            if (http.StatusCode is { } status) throw new PackageException($"NuGet feed {_host} answered {(int)status} {status} for {what}." + (status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden ? " Check its sign-in in Preferences, under Packages." : ""), ex);
            throw Unreachable(http);
        }
        catch (FatalProtocolException ex)
        {
            throw new PackageException($"NuGet feed {_host} could not be read for {what}: {ex.Message}", ex);
        }
        catch (HttpRequestException ex)
        {
            throw Unreachable(ex);
        }
    }

    private PackageException Unreachable(HttpRequestException ex)
        => new($"The NuGet feed {_host} could not be reached: {ex.Message.TrimEnd('.')}. Check the connection and try again.", ex);
}
