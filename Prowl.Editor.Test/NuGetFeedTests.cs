// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class NuGetFeedTests : IDisposable
{
    private readonly PackageTestBed _bed = new();

    public void Dispose() => _bed.Dispose();

    // A feed on its own host that answers 401 unless the request carries the expected basic sign-in.
    private sealed class Feed(string host, string? login, string flat = "flat/") : HttpMessageHandler
    {
        public readonly string Index = $"https://{host}/{Guid.NewGuid():N}/index.json";
        public readonly List<string> Seen = [];
        private readonly Dictionary<string, string> _packages = [];

        public void Add(string id, string version, string marker) => _packages[$"{id}/{version}"] = marker;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            string url = request.RequestUri!.ToString();
            Seen.Add(request.Headers.Authorization?.ToString() ?? "");
            string expected = login == null ? "" : "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(login));
            if (login != null && request.Headers.Authorization?.ToString() != expected)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            if (url == Index)
                return Json($$"""{"version":"3.0.0","resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"https://{{host}}/{{flat}}"},{"@type":"SearchQueryService/Versioned","@id":"https://{{host}}/search"}]}""");

            if (url.StartsWith($"https://{host}/search"))
                return Json($$"""{"totalHits":{{_packages.Count}},"data":[{{string.Join(',', _packages.Keys.Select(k => $$$"""{"id":"{{{k.Split('/')[0]}}}","version":"{{{k.Split('/')[1]}}}","versions":[{"version":"{{{k.Split('/')[1]}}}","downloads":1}]}"""))}}]}""");
            if (!url.StartsWith($"https://{host}/flat/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            string path = url[$"https://{host}/flat/".Length..];
            if (path.EndsWith("/index.json"))
            {
                string id = path[..^"/index.json".Length];
                return Json($$"""{"versions":[{{string.Join(',', _packages.Keys.Where(k => k.StartsWith(id + "/")).Select(k => $"\"{k[(id.Length + 1)..]}\""))}}]}""");
            }

            string[] parts = path.Split('/');
            if (!_packages.TryGetValue($"{parts[0]}/{parts[1]}", out string? marker))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var stream = new MemoryStream();
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (Stream nuspec = zip.CreateEntry($"{parts[0]}.nuspec").Open())
                    nuspec.Write(Encoding.UTF8.GetBytes($"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{parts[0]}</id><version>{parts[1]}</version><authors>a</authors><description>d</description></metadata></package>"""));
                using Stream lib = zip.CreateEntry("lib/net11.0/Lib.dll").Open();
                lib.Write(Encoding.UTF8.GetBytes(marker));
            }
            stream.Position = 0;
            return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(stream) });
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static NuGetClient Client(Feed feed, string? user = null, string? password = null)
        => new(feed.Index, feed, user, password);

    [Fact]
    public void PrivateFeedIsAskedFirst_SignedIn_AndSupplies_APackageThePublicFeedAlsoHas()
    {
        var priv = new Feed("pkgs.corp.test", "ci:s3cret");
        var pub = new Feed("api.public.test", null);
        priv.Add("acme.lib", "1.0.0", "private");
        pub.Add("acme.lib", "1.0.0", "public");
        pub.Add("acme.pub", "2.0.0", "public");
        var source = new NuGetSource();
        source.UseFeeds([Client(priv, "ci", "s3cret"), Client(pub)]);
        PackageSources.Register(source);

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.lib", "1.0.0"));
        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.pub", "2.0.0"));

        Assert.Equal("private", File.ReadAllText(_bed.FileOf("acme.lib", "Plugins/Lib.dll")));
        Assert.Equal("public", File.ReadAllText(_bed.FileOf("acme.pub", "Plugins/Lib.dll")));
        Assert.DoesNotContain(pub.Seen, auth => auth.Length > 0);
    }

    [Fact]
    public async Task AnUpdateCheckAsksEarlierFeedsForTheOwnerOnlyOnce()
    {
        var priv = new Feed("pkgs.corp.test", null);
        var pub = new Feed("api.public.test", null);
        pub.Add("acme.lib", "1.0.0", "public");
        var source = new NuGetSource();
        source.UseFeeds([Client(priv), Client(pub)]);

        IReadOnlyList<string> versions = await source.ListVersionsAsync("nuget:acme.lib", CancellationToken.None);
        int asked = priv.Seen.Count;
        await source.UpdateCandidatesAsync("nuget:acme.lib", versions, CancellationToken.None);

        Assert.Equal(asked, priv.Seen.Count);
    }

    [Fact]
    public async Task WrongSignIn_NamesTheFeed_AndAFeedThatFailsIsNotSkipped()
    {
        var priv = new Feed("pkgs.corp.test", "ci:s3cret");
        var pub = new Feed("api.public.test", null);
        pub.Add("acme.lib", "1.0.0", "public");
        var source = new NuGetSource();
        source.UseFeeds([Client(priv, "ci", "wrong"), Client(pub)]);

        PackageException error = await Assert.ThrowsAsync<PackageException>(() => source.ResolveAsync("nuget:acme.lib", "1.0.0", CancellationToken.None));

        Assert.Contains("pkgs.corp.test", error.Message);
        Assert.Contains("401", error.Message);
        Assert.Empty(pub.Seen);
    }

    [Fact]
    public async Task MissingPasswordVariable_AndSignInOverPlainHttp_AreRefusedBeforeAnyRequest()
    {
        string variable = "PROWL_TEST_FEED_" + Guid.NewGuid().ToString("N");
        var settings = new NuGetSourceSettings
        {
            Feed = "",
            ExtraFeeds = [new NuGetFeedSettings { Url = "https://pkgs.corp.test/index.json", Username = "ci", PasswordVariable = variable }],
        };
        var source = new NuGetSource();
        settings.Apply(source);

        PackageException missing = await Assert.ThrowsAsync<PackageException>(() => source.ListVersionsAsync("nuget:acme.lib", CancellationToken.None));
        Assert.Contains(variable, missing.Message);

        var plain = new NuGetClient("http://pkgs.corp.test/index.json", new Feed("pkgs.corp.test", null), "ci", "s3cret");
        PackageException refused = await Assert.ThrowsAsync<PackageException>(() => plain.GetVersionsAsync("acme.lib", CancellationToken.None));
        Assert.Contains("not https", refused.Message);
    }

    [Fact]
    public void ExtraFeedsAreAskedBeforeOrAfterTheMainFeed_AsTheyAreSet()
    {
        var settings = new NuGetSourceSettings
        {
            Feed = "https://main.test/index.json",
            ExtraFeeds =
            [
                new NuGetFeedSettings { Url = "https://late.test/index.json", AfterMainFeed = true },
                new NuGetFeedSettings { Url = "https://early.test/index.json" },
            ],
        };
        var source = new NuGetSource();
        settings.Apply(source);

        Assert.Equal(["early.test", "main.test", "late.test"], source.FeedHosts);
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
            => throw new HttpRequestException("No such host is known.");
    }

    [Fact]
    public async Task AFeedThatCannotBeReached_LeavesTheOtherFeedsSearchResults()
    {
        var pub = new Feed("api.public.test", null);
        pub.Add("acme.lib", "1.0.0", "public");
        var source = new NuGetSource();
        source.UseFeeds([new NuGetClient("https://down.corp.test/index.json", new Unreachable()), Client(pub)]);

        IReadOnlyList<CatalogEntry> found = await source.SearchAsync("acme", false, 0, 10, CancellationToken.None);

        Assert.Contains(found, e => e.Spec == "nuget:acme.lib");
    }

    [Fact]
    public async Task APackageBaseAddressWithoutATrailingSlash_StillDownloadsFromUnderIt()
    {
        var feed = new Feed("api.public.test", null, "flat");
        feed.Add("acme.lib", "1.0.0", "public");
        using var stream = new MemoryStream();

        await Client(feed).DownloadPackageAsync("acme.lib", "1.0.0", stream, CancellationToken.None);

        Assert.True(stream.Length > 0);
    }

    [Fact]
    public async Task FlatOnlyFeed_ResolvesTheNewestRelease_ARange_AndListsReleasesFromItsVersions()
    {
        var feed = new Feed("flat.test", null);
        feed.Add("acme.lib", "1.0.0", "a");
        feed.Add("acme.lib", "1.2.0", "b");
        feed.Add("acme.lib", "2.0.0-beta", "c");
        var source = new NuGetSource(Client(feed));

        Assert.Equal("1.2.0", (await source.ResolveAsync("nuget:acme.lib", null, CancellationToken.None)).Resolved);
        Assert.Equal("1.0.0", (await source.ResolveAsync("nuget:acme.lib", "[1.0.0, 2.0.0)", CancellationToken.None)).Resolved);
        Assert.Equal(["2.0.0-beta", "1.2.0", "1.0.0"], (await source.ListReleasesAsync("nuget:acme.lib", CancellationToken.None)).Select(r => r.Version));
    }

    // Holds the first package listing until released, so a feed change can land while it is asked.
    private sealed class Gate : DelegatingHandler
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/index.json") && request.RequestUri.AbsolutePath.Contains("/flat/"))
            {
                Asked.TrySetResult();
                await Release.Task;
            }
            return await base.SendAsync(request, cancel);
        }
    }

    [Fact]
    public async Task ALookupStartedBeforeTheFeedsChangeDoesNotKeepTheOldFeed()
    {
        var old = new NuGetTestFeed("old.test");
        var current = new NuGetTestFeed("current.test");
        old.Add("acme.lib", "1.0.0", NuGetTestFeed.Nupkg("acme.lib"));
        current.Add("acme.lib", "1.0.0", NuGetTestFeed.Nupkg("acme.lib"));
        var gate = new Gate { InnerHandler = old };
        var source = new NuGetSource(new NuGetClient(old.Index, gate));

        Task<IReadOnlyList<string>> listing = source.ListVersionsAsync("nuget:acme.lib", CancellationToken.None);
        await gate.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        source.UseFeeds([new NuGetClient(current.Index, current)]);
        gate.Release.SetResult();
        await listing;
        lock (old.Seen) old.Seen.Clear();

        await source.UpdateCandidatesAsync("nuget:acme.lib", ["1.0.0"], CancellationToken.None);

        Assert.Empty(old.Seen);
        Assert.Contains(current.Seen, url => url.Contains("/reg/"));
    }

    // An older OData feed with Acme.Lib 1.0.0 listed and 1.1.0 unlisted.
    private sealed class ODataFeed : HttpMessageHandler
    {
        public const string Root = "https://v2.test/api/v2/";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            string url = request.RequestUri!.ToString();
            string body = url.Contains("FindPackagesById", StringComparison.Ordinal)
                ? $"""<?xml version="1.0" encoding="utf-8"?><feed xml:base="{Root}" xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">{Entry("1.0.0", "2020-01-01T00:00:00")}{Entry("1.1.0", "1900-01-01T00:00:00")}</feed>"""
                : $"""<?xml version="1.0" encoding="utf-8"?><service xml:base="{Root}" xmlns="http://www.w3.org/2007/app" xmlns:atom="http://www.w3.org/2005/Atom"><workspace><atom:title>Default</atom:title><collection href="Packages"><atom:title>Packages</atom:title></collection></workspace></service>""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/atom+xml") });
        }

        private static string Entry(string version, string published)
            => $"""<entry><id>{Root}Packages(Id='Acme.Lib',Version='{version}')</id><title type="text">Acme.Lib</title><updated>2020-01-01T00:00:00Z</updated><author><name>Acme</name></author><content type="application/zip" src="{Root}package/Acme.Lib/{version}" /><m:properties><d:Version>{version}</d:Version><d:NormalizedVersion>{version}</d:NormalizedVersion><d:Published m:type="Edm.DateTime">{published}</d:Published><d:IsPrerelease m:type="Edm.Boolean">false</d:IsPrerelease></m:properties></entry>""";
    }

    [Fact]
    public async Task AnODataFeedSaysWhichVersionsAreUnlisted()
    {
        var client = new NuGetClient(ODataFeed.Root, new ODataFeed());

        IReadOnlyList<NuGetClient.NuGetRelease>? releases = await client.GetReleasesAsync("Acme.Lib", TestContext.Current.CancellationToken);

        Assert.NotNull(releases);
        Assert.Contains(releases, r => r.Version == "1.0.0" && r.Listed && r.Published?.Year == 2020);
        Assert.Contains(releases, r => r.Version == "1.1.0" && !r.Listed);
        Assert.Equal("1.0.0", await client.GetLatestListedAsync("Acme.Lib", false, TestContext.Current.CancellationToken));
    }
}
