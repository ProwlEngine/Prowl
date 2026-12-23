// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class NuGetFeedTests : IDisposable
{
    private readonly PackageTestBed _bed = new();

    // NuGet asks a feed that fails 6 times, by default a second apart.
    private readonly EnvScope _retries = new(("NUGET_ENHANCED_NETWORK_RETRY_DELAY_MILLISECONDS", "1"));

    public void Dispose()
    {
        _retries.Dispose();
        _bed.Dispose();
    }

    private static NuGetTestFeed Feed(string host, string? login = null, bool flatSlash = true) => new(host, login, registrations: false, flatSlash);

    // A package whose one assembly holds marker, to tell which feed it came from.
    private static Dictionary<string, byte[]> Lib(string id, string marker)
        => new() { [$"{id}.nuspec"] = Encoding.UTF8.GetBytes(NuGetTestFeed.Nuspec(id)), ["lib/net11.0/Lib.dll"] = Encoding.UTF8.GetBytes(marker) };

    private static NuGetClient Client(NuGetTestFeed feed, string? user = null, string? password = null)
        => new(feed.Index, feed, user, password);

    [Fact]
    public void PrivateFeedIsAskedFirst_SignedIn_AndSupplies_APackageThePublicFeedAlsoHas()
    {
        var priv = Feed("pkgs.corp.test", "ci:s3cret");
        var pub = Feed("api.public.test");
        priv.Add("acme.lib", "1.0.0", Lib("acme.lib", "private"));
        pub.Add("acme.lib", "1.0.0", Lib("acme.lib", "public"));
        pub.Add("acme.pub", "2.0.0", Lib("acme.pub", "public"));
        var source = new NuGetSource();
        source.UseFeeds([Client(priv, "ci", "s3cret"), Client(pub)]);
        PackageSources.Register(source);

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.lib", "1.0.0"));
        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.pub", "2.0.0"));

        Assert.Equal("private", File.ReadAllText(_bed.FileOf("acme.lib", "Plugins/Lib.dll")));
        Assert.Equal("public", File.ReadAllText(_bed.FileOf("acme.pub", "Plugins/Lib.dll")));
        Assert.Equal(0, pub.SignedRequests);
    }

    [Fact]
    public void APackageTheEditorCarries_InstallsWithoutAFeed()
    {
        string bundle = Path.Combine(_bed.Root, "bundle"), nuget = Path.Combine(bundle, BundleIndex.NuGetFolder);
        Directory.CreateDirectory(nuget);
        File.WriteAllText(Path.Combine(bundle, BundleIndex.FileName), "{}");
        using (ZipArchive nupkg = ZipFile.Open(Path.Combine(nuget, "acme.lib.1.0.0.nupkg"), ZipArchiveMode.Create))
            foreach ((string name, byte[] data) in Lib("acme.lib", "bundled"))
                using (Stream entry = nupkg.CreateEntry(name).Open()) entry.Write(data);
        var feed = Feed("pkgs.corp.test");
        var source = new NuGetSource();
        source.UseFeeds([Client(feed)]);
        PackageSources.Register(source);

        BundledPackages.Use(BundledPackages.Load(bundle));
        try { PackageTestBed.Run(_bed.Manager.Add("nuget:acme.lib", "1.0.0")); }
        finally { BundledPackages.Use(null); }

        Assert.Equal("bundled", File.ReadAllText(_bed.FileOf("acme.lib", "Plugins/Lib.dll")));
        Assert.Empty(feed.Seen);
    }

    [Fact]
    public async Task AnUpdateCheckAsksEarlierFeedsForTheOwnerOnlyOnce()
    {
        var priv = Feed("pkgs.corp.test");
        var pub = Feed("api.public.test");
        pub.Add("acme.lib", "1.0.0", Lib("acme.lib", "public"));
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
        var priv = Feed("pkgs.corp.test", "ci:s3cret");
        var pub = Feed("api.public.test");
        pub.Add("acme.lib", "1.0.0", Lib("acme.lib", "public"));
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

        var plain = new NuGetClient("http://pkgs.corp.test/index.json", Feed("pkgs.corp.test"), "ci", "s3cret");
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

    [Fact]
    public async Task AFeedThatCannotBeReached_LeavesTheOtherFeedsSearchResults()
    {
        var pub = Feed("api.public.test");
        pub.Add("acme.lib", "1.0.0", Lib("acme.lib", "public"));
        var source = new NuGetSource();
        source.UseFeeds([new NuGetClient("https://down.corp.test/index.json", new HttpStub(_ => throw new HttpRequestException("No such host is known."))), Client(pub)]);

        IReadOnlyList<CatalogEntry> found = await source.SearchAsync("acme", false, 0, 10, CancellationToken.None);

        Assert.Contains(found, e => e.Spec == "nuget:acme.lib");
    }

    [Fact]
    public async Task APackageBaseAddressWithoutATrailingSlash_StillDownloadsFromUnderIt()
    {
        var feed = Feed("api.public.test", flatSlash: false);
        feed.Add("acme.lib", "1.0.0", Lib("acme.lib", "public"));
        using var stream = new MemoryStream();

        await Client(feed).DownloadPackageAsync("acme.lib", "1.0.0", stream, CancellationToken.None);

        Assert.True(stream.Length > 0);
    }

    [Fact]
    public async Task FlatOnlyFeed_ResolvesTheNewestRelease_ARange_AndListsReleasesFromItsVersions()
    {
        var feed = Feed("flat.test");
        feed.Add("acme.lib", "1.0.0", Lib("acme.lib", "a"));
        feed.Add("acme.lib", "1.2.0", Lib("acme.lib", "b"));
        feed.Add("acme.lib", "2.0.0-beta", Lib("acme.lib", "c"));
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
            if (request.RequestUri!.AbsolutePath.EndsWith("/index.json", StringComparison.Ordinal) && request.RequestUri.AbsolutePath.Contains("/flat/"))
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

    private const string ODataRoot = "https://v2.test/api/v2/";

    private static string ODataEntry(string version, string published)
        => $"""<entry><id>{ODataRoot}Packages(Id='Acme.Lib',Version='{version}')</id><title type="text">Acme.Lib</title><updated>2020-01-01T00:00:00Z</updated><author><name>Acme</name></author><content type="application/zip" src="{ODataRoot}package/Acme.Lib/{version}" /><m:properties><d:Version>{version}</d:Version><d:NormalizedVersion>{version}</d:NormalizedVersion><d:Published m:type="Edm.DateTime">{published}</d:Published><d:IsPrerelease m:type="Edm.Boolean">false</d:IsPrerelease></m:properties></entry>""";

    // An older OData feed with Acme.Lib 1.0.0 listed and 1.1.0 unlisted.
    [Fact]
    public async Task AnODataFeedSaysWhichVersionsAreUnlisted()
    {
        var odata = HttpStub.ByUrl(url => new HttpResponseMessage { Content = new StringContent(url.Contains("FindPackagesById", StringComparison.Ordinal)
            ? $"""<?xml version="1.0" encoding="utf-8"?><feed xml:base="{ODataRoot}" xmlns="http://www.w3.org/2005/Atom" xmlns:d="http://schemas.microsoft.com/ado/2007/08/dataservices" xmlns:m="http://schemas.microsoft.com/ado/2007/08/dataservices/metadata">{ODataEntry("1.0.0", "2020-01-01T00:00:00")}{ODataEntry("1.1.0", "1900-01-01T00:00:00")}</feed>"""
            : $"""<?xml version="1.0" encoding="utf-8"?><service xml:base="{ODataRoot}" xmlns="http://www.w3.org/2007/app" xmlns:atom="http://www.w3.org/2005/Atom"><workspace><atom:title>Default</atom:title><collection href="Packages"><atom:title>Packages</atom:title></collection></workspace></service>""",
            Encoding.UTF8, "application/atom+xml") });
        var client = new NuGetClient(ODataRoot, odata);

        IReadOnlyList<NuGetClient.NuGetRelease>? releases = await client.GetReleasesAsync("Acme.Lib", TestContext.Current.CancellationToken);

        Assert.NotNull(releases);
        Assert.Contains(releases, r => r.Version == "1.0.0" && r.Listed && r.Published?.Year == 2020);
        Assert.Contains(releases, r => r.Version == "1.1.0" && !r.Listed);
        Assert.Equal("1.0.0", await client.GetLatestListedAsync("Acme.Lib", TestContext.Current.CancellationToken));
    }
}
