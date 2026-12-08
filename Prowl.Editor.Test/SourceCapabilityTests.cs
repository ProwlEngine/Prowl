// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

public class SourceCapabilityTests
{
    private sealed class Routes(Func<string, HttpResponseMessage?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            lock (Asked) Asked.Add(url);
            return Task.FromResult(answer(url) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static HttpResponseMessage Json(string body)
        => new() { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static GitHubSource GitHub(Routes routes)
        => new(new GitHubClient(routes, null, "http://api.test", "http://codeload.test"), new GitClient("prowl-no-such-git-program"));

    [Fact]
    public async Task GitHubReleasesComeFirstAndATagWithoutOneIsMarked()
    {
        var routes = new Routes(url =>
            url.Contains("/releases") ? Json("""[{"tag_name":"v2.0.0","name":"Two","body":"notes","published_at":"2024-02-01T00:00:00Z","prerelease":false},{"tag_name":"v1.0.0-rc","name":"","body":"","prerelease":true}]""")
            : url.Contains("/tags") ? Json("""[{"name":"v2.0.0","commit":{"sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}},{"name":"v1.0.0-rc","commit":{"sha":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}},{"name":"v0.9.0","commit":{"sha":"cccccccccccccccccccccccccccccccccccccccc"}}]""")
            : null);

        IReadOnlyList<ReleaseInfo> list = await GitHub(routes).ListReleasesAsync("github:acme/tool", TestContext.Current.CancellationToken);

        Assert.Equal(["v2.0.0", "v1.0.0-rc", "v0.9.0"], list.Select(r => r.Version));
        Assert.Equal("notes", list[0].Notes);
        Assert.True(list[1].PreRelease);
        Assert.True(list[2].IsTag);
        Assert.False(list[0].IsTag);
    }

    [Fact]
    public async Task RateLimitedReleasesFallBackToGitTagsAndAreNotRetried()
    {
        if (!LocalGitRepository.GitIsInstalled()) return;
        var routes = new Routes(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset", DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeSeconds().ToString());
            return response;
        });
        string github = Path.Combine(Path.GetTempPath(), "prowl-github-test-" + Guid.NewGuid().ToString("N")[..12]);
        using var repo = new LocalGitRepository(Path.Combine(github, "acme", "tool.git"));
        repo.Commit(new() { ["package.json"] = "{}" });
        repo.Tag("v1.0.0", annotated: false);
        var source = new GitHubSource(new GitHubClient(routes, null, "http://api.test", "http://codeload.test"),
            new GitClient { GitHubBase = new Uri(github).AbsoluteUri.TrimEnd('/') + "/", GitHubToken = null });

        try
        {
            Assert.Equal(["v1.0.0"], (await source.ListReleasesAsync("github:acme/tool", TestContext.Current.CancellationToken)).Select(r => r.Version));
            int first = routes.Asked.Count;
            Assert.Equal(["v1.0.0"], await source.ListVersionsAsync("github:acme/tool", TestContext.Current.CancellationToken));
            Assert.Equal(first, routes.Asked.Count);
        }
        finally { PackageFiles.DeleteDirectory(github); }
    }

    [Fact]
    public async Task RepositoryIndexListsFoldersWithAPackageJson()
    {
        var routes = new Routes(url => url.Contains("/git/trees/")
            ? Json("""{"tree":[{"path":"package.json","type":"blob"},{"path":"Packages/a/package.json","type":"blob"},{"path":"node_modules/x/package.json","type":"blob"},{"path":"Packages/a/Runtime/A.cs","type":"blob"}]}""")
            : null);

        IReadOnlyList<string> folders = await GitHub(routes).FindPackageFoldersAsync("github:acme/tool", null, TestContext.Current.CancellationToken);

        Assert.Equal(["", "Packages/a"], folders);
    }

    [Fact]
    public async Task GitHubSearchListsRepositoriesAsSpecsAndPages()
    {
        var routes = new Routes(url => url.Contains("/search/repositories")
            ? Json("""{"items":[{"name":"tool","owner":{"login":"acme","avatar_url":"http://a/x.png"},"description":"d","stargazers_count":42,"default_branch":"main"}]}""")
            : null);

        IReadOnlyList<CatalogEntry> page = await GitHub(routes).SearchAsync("tool", false, 30, 30, TestContext.Current.CancellationToken);

        CatalogEntry entry = Assert.Single(page);
        Assert.Equal("github:acme/tool", entry.Spec);
        Assert.Equal(42, entry.Stars);
        Assert.Contains(routes.Asked, u => u.Contains("page=2") && u.Contains("per_page=30") && u.Contains("tool"));
    }

    // NuGet.Protocol remembers a feed's index by address, so each run uses its own.
    private static readonly string s_indexUrl = "http://feed.test/" + Guid.NewGuid().ToString("N") + "/index.json";

    private static string Leaf(string version, bool listed, string extra = "")
        => $$"""{"@id":"http://feed.test/reg/acme.lib/{{version}}.json","catalogEntry":{"@id":"http://feed.test/cat/{{version}}.json","id":"Acme.Lib","version":"{{version}}","listed":{{(listed ? "true" : "false")}}{{extra}}},"packageContent":"http://feed.test/flat/acme.lib/{{version}}/acme.lib.{{version}}.nupkg"}""";

    private static string Registration()
    {
        string vulnerable = Leaf("1.0.0", true, ",\"published\":\"2023-01-01T00:00:00Z\",\"vulnerabilities\":[{\"advisoryUrl\":\"https://github.com/advisories/GHSA-x\",\"severity\":2}]");
        return "{\"count\":1,\"items\":[{\"@id\":\"http://feed.test/reg/acme.lib/page.json\",\"count\":3,\"lower\":\"1.0.0\",\"upper\":\"2.0.0-beta.1\",\"items\":["
            + vulnerable + "," + Leaf("1.1.0", false) + "," + Leaf("2.0.0-beta.1", true) + "]}]}";
    }

    private static NuGetSource NuGet(Routes routes) => new(new NuGetClient(s_indexUrl, routes));

    private const string Index = """{"version":"3.0.0","resources":[{"@type":"SearchQueryService/Versioned","@id":"http://feed.test/search"},{"@type":"PackageBaseAddress/3.0.0","@id":"http://feed.test/flat/"},{"@type":"RegistrationsBaseUrl/3.6.0","@id":"http://feed.test/reg/"}]}""";

    [Fact]
    public async Task NuGetUnlistedVersionsAreMarkedAndSearchPages()
    {
        var routes = new Routes(url =>
            url == s_indexUrl ? Json(Index)
            : url.Contains("/reg/") ? Json(Registration())
            : url.Contains("/search") ? Json("""{"data":[{"id":"Acme.Lib","version":"1.0.0","description":"d","authors":["A"],"totalDownloads":5,"iconUrl":"http://feed.test/icon.png"}]}""")
            : null);
        NuGetSource source = NuGet(routes);

        IReadOnlyList<ReleaseInfo> releases = await source.ListReleasesAsync("nuget:acme.lib", TestContext.Current.CancellationToken);
        Assert.Equal(["2.0.0-beta.1", "1.1.0", "1.0.0"], releases.Select(r => r.Version));
        Assert.False(releases.Single(r => r.Version == "1.1.0").Listed);
        Assert.True(releases[0].PreRelease);
        Assert.Equal("Package 'acme.lib' 1.0.0 has a known high severity vulnerability, https://github.com/advisories/GHSA-x",
            releases[2].Vulnerabilities!.Single().Message("acme.lib", "1.0.0"));

        IReadOnlyList<CatalogEntry> page = await source.SearchAsync("acme", false, 40, 20, TestContext.Current.CancellationToken);
        Assert.Equal("nuget:acme.lib", page.Single().Spec);
        Assert.Equal("http://feed.test/icon.png", page.Single().IconUrl);
        Assert.Contains(routes.Asked, u => u.Contains("skip=40") && u.Contains("take=20"));
    }
}
