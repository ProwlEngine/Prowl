// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Net;
using System.Text;

namespace Prowl.Editor.Test;

/// <summary>An offline NuGet v3 feed: a flat container, search and maybe registration pages, recording each request.</summary>
/// <param name="login">The "user:password" every request must sign in with, answered 401 otherwise.</param>
internal sealed class NuGetTestFeed(string host = "feed.test", string? login = null, bool registrations = true, bool flatSlash = true) : HttpMessageHandler
{
    // NuGet.Protocol remembers a feed's index by address, so each feed gets its own.
    public readonly string Index = $"https://{host}/{Guid.NewGuid():N}/index.json";
    private readonly string _res = $"https://{host}/{Guid.NewGuid():N}";
    private readonly Dictionary<string, (Dictionary<string, byte[]> Files, bool Listed)> _packages = [];
    public readonly List<string> Seen = [];
    public int SignedRequests;
    /// <summary>Answers package downloads with an HTML page instead of the archive.</summary>
    public bool Garbage;

    public void Add(string id, string version, Dictionary<string, byte[]> files, bool listed = true) => _packages[$"{id}/{version}"] = (files, listed);

    public void Add(string id, string version, Dictionary<string, string> files)
        => Add(id, version, files.ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Value)));

    public static string Nuspec(string id, string metadata = "")
        => $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>1.0.0</version><authors>a</authors><description>d</description>{metadata}</metadata></package>""";

    /// <summary>A package with a nuspec, one managed assembly and whatever <paramref name="metadata"/> adds to the nuspec.</summary>
    public static Dictionary<string, byte[]> Nupkg(string id, string metadata = "")
        => new() { [$"{id}.nuspec"] = Encoding.UTF8.GetBytes(Nuspec(id, metadata)), [$"lib/net11.0/{id}.dll"] = "x"u8.ToArray() };

    public static string Dependencies(params (string Id, string Range)[] deps)
        => "<dependencies>" + string.Concat(deps.Select(d => $"""<dependency id="{d.Id}"{(d.Range == "" ? "" : $" version=\"{d.Range}\"")} />""")) + "</dependencies>";

    private IEnumerable<string> VersionsOf(string id) => _packages.Keys.Where(k => k.StartsWith(id + "/", StringComparison.Ordinal)).Select(k => k[(id.Length + 1)..]);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        string url = request.RequestUri!.ToString();
        lock (Seen) Seen.Add(url);
        if (request.Headers.Authorization != null) Interlocked.Increment(ref SignedRequests);
        if (login != null && request.Headers.Authorization?.ToString() != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(login)))
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        if (url == Index)
            return Json($$"""{"version":"3.0.0","resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"{{_res}}/flat{{(flatSlash ? "/" : "")}}"},{"@type":"SearchQueryService/Versioned","@id":"{{_res}}/search"}{{(registrations ? $$""",{"@type":"RegistrationsBaseUrl/3.6.0","@id":"{{_res}}/reg/"}""" : "")}}]}""");

        if (url.StartsWith(_res + "/search", StringComparison.Ordinal))
            return Json($$"""{"totalHits":{{_packages.Count}},"data":[{{string.Join(',', _packages.Keys.Select(k => $$$"""{"id":"{{{k.Split('/')[0]}}}","version":"{{{k.Split('/')[1]}}}","versions":[{"version":"{{{k.Split('/')[1]}}}","downloads":1}]}"""))}}]}""");

        if (url.StartsWith(_res + "/reg/", StringComparison.Ordinal))
        {
            string id = url[(_res + "/reg/").Length..].Split('/')[0];
            var versions = VersionsOf(id).OrderBy(NuGet.Versioning.NuGetVersion.Parse).ToList();
            if (versions.Count == 0) return NotFound();
            string leaves = string.Join(',', versions.Select(v =>
                $$"""{"@id":"{{_res}}/reg/{{id}}/{{v}}.json","catalogEntry":{"@id":"{{_res}}/cat/{{id}}/{{v}}.json","id":"{{id}}","version":"{{v}}","listed":{{(_packages[$"{id}/{v}"].Listed ? "true" : "false")}}},"packageContent":"{{_res}}/flat/{{id}}/{{v}}/{{id}}.{{v}}.nupkg"}"""));
            return Json($$"""{"count":1,"items":[{"@id":"{{_res}}/reg/{{id}}/index.json#page","count":{{versions.Count}},"lower":"{{versions[0]}}","upper":"{{versions[^1]}}","items":[{{leaves}}]}]}""");
        }

        if (!url.StartsWith(_res + "/flat/", StringComparison.Ordinal)) return NotFound();
        string path = url[(_res + "/flat/").Length..];
        if (path.EndsWith("/index.json", StringComparison.Ordinal))
        {
            string id = path[..^"/index.json".Length];
            return Json($"{{\"versions\":[{string.Join(',', VersionsOf(id).Select(v => $"\"{v}\""))}]}}");
        }

        string[] parts = path.Split('/');
        if (!_packages.TryGetValue($"{parts[0]}/{parts[1]}", out var package)) return NotFound();
        byte[] body = Garbage ? "<html>sign in</html>"u8.ToArray() : TestZip.Of(package.Files);
        return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(body) });
    }

    private static Task<HttpResponseMessage> NotFound() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    private static Task<HttpResponseMessage> Json(string body)
        => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") });
}
