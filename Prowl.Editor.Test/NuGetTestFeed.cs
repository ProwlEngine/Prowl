// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Text;

namespace Prowl.Editor.Test;

/// <summary>An offline NuGet v3 feed: a flat container plus registration pages, recording each request.</summary>
internal sealed class NuGetTestFeed : HttpMessageHandler
{
    // NuGet.Protocol remembers a feed's index by address, so each feed gets its own.
    public readonly string Index;
    private readonly string _res;
    private readonly Dictionary<string, (Dictionary<string, byte[]> Files, bool Listed)> _packages = [];
    public readonly List<string> Seen = [];
    /// <summary>Answers package downloads with an HTML page instead of the archive.</summary>
    public bool Garbage;

    public NuGetTestFeed(string host = "feed.test")
    {
        Index = $"https://{host}/{Guid.NewGuid():N}/index.json";
        _res = $"https://{host}/{Guid.NewGuid():N}";
    }

    public void Add(string id, string version, Dictionary<string, byte[]> files, bool listed = true) => _packages[$"{id}/{version}"] = (files, listed);

    public void Add(string id, string version, Dictionary<string, string> files)
        => Add(id, version, files.ToDictionary(f => f.Key, f => Encoding.UTF8.GetBytes(f.Value)));

    public static string Nuspec(string id, string metadata = "")
        => $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>1.0.0</version><authors>a</authors><description>d</description>{metadata}</metadata></package>""";

    /// <summary>A package with a nuspec, one managed assembly and whatever <paramref name="metadata"/> adds to the nuspec.</summary>
    public static Dictionary<string, byte[]> Nupkg(string id, string metadata = "")
        => new() { [$"{id}.nuspec"] = Encoding.UTF8.GetBytes(Nuspec(id, metadata)), [$"lib/net11.0/{id}.dll"] = "x"u8.ToArray() };

    public static string Dependencies(params (string Id, string Range)[] deps)
        => "<dependencies>" + string.Concat(deps.Select(d => $"""<dependency id="{d.Id}" version="{d.Range}" />""")) + "</dependencies>";

    private IEnumerable<string> VersionsOf(string id) => _packages.Keys.Where(k => k.StartsWith(id + "/")).Select(k => k[(id.Length + 1)..]);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
    {
        string url = request.RequestUri!.ToString();
        lock (Seen) Seen.Add(url);
        if (url == Index)
            return Json($$"""{"version":"3.0.0","resources":[{"@type":"PackageBaseAddress/3.0.0","@id":"{{_res}}/flat/"},{"@type":"RegistrationsBaseUrl/3.6.0","@id":"{{_res}}/reg/"}]}""");

        if (url.StartsWith(_res + "/reg/"))
        {
            string id = url[(_res + "/reg/").Length..].Split('/')[0];
            var versions = VersionsOf(id).OrderBy(NuGet.Versioning.NuGetVersion.Parse).ToList();
            if (versions.Count == 0) return NotFound();
            string leaves = string.Join(',', versions.Select(v =>
                $$"""{"@id":"{{_res}}/reg/{{id}}/{{v}}.json","catalogEntry":{"@id":"{{_res}}/cat/{{id}}/{{v}}.json","id":"{{id}}","version":"{{v}}","listed":{{(_packages[$"{id}/{v}"].Listed ? "true" : "false")}}},"packageContent":"{{_res}}/flat/{{id}}/{{v}}/{{id}}.{{v}}.nupkg"}"""));
            return Json($$"""{"count":1,"items":[{"@id":"{{_res}}/reg/{{id}}/index.json#page","count":{{versions.Count}},"lower":"{{versions[0]}}","upper":"{{versions[^1]}}","items":[{{leaves}}]}]}""");
        }

        if (!url.StartsWith(_res + "/flat/")) return NotFound();
        string path = url[(_res + "/flat/").Length..];
        if (path.EndsWith("/index.json"))
        {
            string id = path[..^"/index.json".Length];
            return Json($"{{\"versions\":[{string.Join(',', VersionsOf(id).Select(v => $"\"{v}\""))}]}}");
        }

        string[] parts = path.Split('/');
        if (!_packages.TryGetValue($"{parts[0]}/{parts[1]}", out var package)) return NotFound();
        byte[] body = Garbage ? "<html>sign in</html>"u8.ToArray() : Zip(package.Files);
        return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(body) });
    }

    public static byte[] Zip(Dictionary<string, byte[]> files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach ((string name, byte[] data) in files)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        return stream.ToArray();
    }

    private static Task<HttpResponseMessage> NotFound() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    private static Task<HttpResponseMessage> Json(string body)
        => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") });
}
