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
}
