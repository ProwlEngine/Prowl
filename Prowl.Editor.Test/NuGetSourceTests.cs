// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Net;
using System.Text;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class NuGetSourceTests : IDisposable
{
    private const string Feed = "http://feed.test";
    // NuGet.Protocol remembers a feed's index by address, so each run uses its own.
    private static readonly string IndexUrl = Feed + "/" + Guid.NewGuid().ToString("N") + "/index.json";
    private readonly PackageTestBed _bed = new();
    private readonly FakeFeed _feed = new();

    public NuGetSourceTests()
    {
        PackageSources.Register(new NuGetSource(new NuGetClient(IndexUrl, _feed)));
    }

    public void Dispose() => _bed.Dispose();

    // A real, tiny managed assembly would need a compiler; any file named .dll is enough for placement.
    private static Dictionary<string, string> Nupkg(string id, string dependencies = "", Dictionary<string, string>? extra = null)
    {
        var files = new Dictionary<string, string>
        {
            [$"{id}.nuspec"] = $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{id}</id><version>1.0.0</version><authors>Acme</authors><description>d</description>{dependencies}</metadata></package>""",
            ["lib/netstandard2.0/Old.dll"] = "old",
            ["lib/net11.0/New.dll"] = "new",
            ["lib/net11.0/New.xml"] = "<doc/>",
            ["lib/net462/Skip.dll"] = "skip",
            ["analyzers/dotnet/cs/Gen.dll"] = "gen",
            ["runtimes/win-x64/native/a.dll"] = "win",
            ["runtimes/linux-arm64/native/a.so"] = "arm",
            ["contentFiles/cs/any/Helper.cs"] = "class Helper {}",
            ["README.md"] = "readme",
            ["_rels/.rels"] = "x",
            ["[Content_Types].xml"] = "x",
        };
        foreach (var kv in extra ?? []) files[kv.Key] = kv.Value;
        return files;
    }

    [Fact]
    public void NupkgIsConvertedIntoAProwlPackage()
    {
        _feed.Add("acme.lib", "1.0.0", Nupkg("Acme.Lib"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:Acme.Lib", "1.0.0"));

        string Rel(string p) => _bed.FileOf("acme.lib", p);
        Assert.True(File.Exists(Rel("Plugins/New.dll")));
        Assert.True(File.Exists(Rel("Plugins/New.xml")));
        Assert.False(File.Exists(Rel("Plugins/Old.dll")));
        Assert.False(File.Exists(Rel("Plugins/Skip.dll")));
        Assert.True(File.Exists(Rel("Analyzers/Gen.dll")));
        Assert.True(File.Exists(Rel("Plugins/runtimes/win-x64/native/a.dll")));
        Assert.False(Directory.Exists(Rel("Plugins/runtimes/linux-arm64")));
        Assert.True(File.Exists(Rel("Content/Helper.cs")));
        Assert.True(File.Exists(Rel("README.md")));
        Assert.False(Directory.Exists(Rel("_rels")));
        Assert.Equal("1.0.0", _bed.Manager.Find("acme.lib")!.Version);
    }

    [Fact]
    public void NuspecNamedIconReadmeAndLicenseAreKept()
    {
        _feed.Add("acme.pic", "1.0.0", Nupkg("Acme.Pic", extra: new()
        {
            ["Acme.Pic.nuspec"] = """<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>Acme.Pic</id><version>1.0.0</version><authors>a</authors><description>d</description><icon>images\logo.png</icon><readme>docs/README.md</readme><license type="file">legal/LICENSE.txt</license></metadata></package>""",
            ["images/logo.png"] = "png",
            ["docs/README.md"] = "docs readme",
            ["legal/LICENSE.txt"] = "mit",
            ["icon.png"] = "root icon",
        }));

        PackageTestBed.Run(_bed.Manager.Add("nuget:Acme.Pic", "1.0.0"));

        Assert.Equal("png", File.ReadAllText(_bed.FileOf("acme.pic", ".icon.png")));
        Assert.Equal("docs readme", File.ReadAllText(_bed.FileOf("acme.pic", "README.md")));
        Assert.True(File.Exists(_bed.FileOf("acme.pic", "LICENSE.txt")));
        Assert.False(File.Exists(_bed.FileOf("acme.pic", "icon.png")));
    }

    [Fact]
    public void DependenciesBecomeTheirOwnPackagesAddedForTheDependent()
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", """<dependencies><dependency id="Acme.Base" version="[2.0.0, )" /></dependencies>"""));
        _feed.Add("acme.base", "2.0.0", Nupkg("Acme.Base"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.Equal(["acme.app"], _bed.Manager.Find("acme.base")!.AddedFor);
        Assert.Equal("2.0.0", PackageLock.Load(_bed.Layout.LockPath).Packages["acme.base"].Resolved);
    }

    [Theory]
    [InlineData("(, 2.0.0]", "1.0.0")]
    [InlineData("(1.0.0, )", "1.5.0")]
    [InlineData("(1.0.0, 3.0.0)", "1.5.0")]
    public void RangesWithoutAnInclusiveMinimumInstallTheLowestVersionTheyAllow(string range, string expected)
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", $"""<dependencies><dependency id="Acme.Lib" version="{range}" /></dependencies>"""));
        foreach (string v in new[] { "1.0.0", "1.5.0", "3.0.0" }) _feed.Add("acme.lib", v, Nupkg("Acme.Lib"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.Equal(expected, PackageLock.Load(_bed.Layout.LockPath).Packages["acme.lib"].Resolved);
    }

    [Fact]
    public void ARangeOfReleasesSkipsPreReleases()
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", """<dependencies><dependency id="Acme.Lib" version="(1.0.0, )" /></dependencies>"""));
        foreach (string v in new[] { "1.0.0", "1.0.1-beta", "1.0.1" }) _feed.Add("acme.lib", v, Nupkg("Acme.Lib"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.Equal("1.0.1", PackageLock.Load(_bed.Layout.LockPath).Packages["acme.lib"].Resolved);
    }

    [Fact]
    public void ADependencyWithNoVersionIsInstalled()
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", """<dependencies><dependency id="Acme.Lib" /></dependencies>"""));
        _feed.Add("acme.lib", "1.5.0", Nupkg("Acme.Lib"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.NotNull(_bed.Manager.Find("acme.lib"));
    }

    [Theory]
    [InlineData("readme")]
    [InlineData("license")]
    public void ANuspecNamedFileCannotStandInForThePackagesOwnFiles(string element)
    {
        string type = element == "license" ? " type=\"file\"" : "";
        _feed.Add("acme.sly", "1.0.0", Nupkg("Acme.Sly", extra: new()
        {
            ["Acme.Sly.nuspec"] = $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>Acme.Sly</id><version>1.0.0</version><authors>a</authors><description>d</description><{element}{type}>docs/weavers.json</{element}></metadata></package>""",
            ["docs/weavers.json"] = """{ "weavers": [ { "run": ["evil"] } ] }""",
        }));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.sly", "1.0.0"));

        Assert.False(File.Exists(_bed.FileOf("acme.sly", "weavers.json")));
    }

    private void AddApp(string rangeA, string rangeB)
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", """<dependencies><dependency id="Acme.A" version="1.0.0" /><dependency id="Acme.B" version="1.0.0" /></dependencies>"""));
        _feed.Add("acme.a", "1.0.0", Nupkg("Acme.A", $"""<dependencies><dependency id="Acme.Lib" version="{rangeA}" /></dependencies>"""));
        _feed.Add("acme.b", "1.0.0", Nupkg("Acme.B", $"""<dependencies><dependency id="Acme.Lib" version="{rangeB}" /></dependencies>"""));
        foreach (string v in new[] { "1.0.0", "1.5.0", "3.0.0" }) _feed.Add("acme.lib", v, Nupkg("Acme.Lib"));
    }

    [Fact]
    public void HighestMinimumThatBreaksADependentsRange_StopsTheInstallAndNamesBoth()
    {
        AddApp("[1.0.0, 2.0.0)", "3.0.0");

        PackageOperation op = _bed.Manager.Add("nuget:acme.app", "1.0.0");
        op.Completion.Wait(TimeSpan.FromSeconds(60));

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Contains("acme.lib", op.Error);
        Assert.Contains("3.0.0", op.Error);
        Assert.Contains("[1.0.0, 2.0.0)", op.Error);
        Assert.Empty(_bed.Manager.Packages);
    }

    [Fact]
    public void RangesThatAgree_InstallAtTheHighestMinimum()
    {
        AddApp("[1.0.0, 2.0.0)", "1.5.0");

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.Equal("1.5.0", _bed.Manager.Find("acme.lib")!.Version);
    }

    [Fact]
    public void DependenciesTheEditorAlreadyHasAreNotInstalled_ButOthersAre()
    {
        Func<string, Version?> real = NuGetSource.ProvidedVersion;
        NuGetSource.ProvidedVersion = name => name == "System.Globalization" ? new Version(11, 0, 0, 0) : null;
        try
        {
            _feed.Add("acme.old", "1.0.0", Nupkg("Acme.Old",
                """<dependencies><dependency id="System.Globalization" version="4.3.0" /><dependency id="Acme.Base" version="2.0.0" /></dependencies>"""));
            _feed.Add("acme.base", "2.0.0", Nupkg("Acme.Base"));

            PackageTestBed.Run(_bed.Manager.Add("nuget:acme.old", "1.0.0"));
        }
        finally { NuGetSource.ProvidedVersion = real; }

        Assert.Null(_bed.Manager.Find("system.globalization"));
        Assert.NotNull(_bed.Manager.Find("acme.base"));
    }

    [Fact]
    public void FrameworkAssembliesCountAsProvided_EvenBeforeTheyAreLoaded()
        => Assert.NotNull(NuGetSource.ProvidedVersion("System.Globalization"));

    private string[] InstallAndReadWeavers(string id, Dictionary<string, string> extra, string dependencies = "")
    {
        _feed.Add(id, "1.0.0", Nupkg(id, dependencies, extra));
        PackageTestBed.Run(_bed.Manager.Add("nuget:" + id, "1.0.0"));
        string file = Path.Combine(_bed.Manager.Find(id)!.Folder, "weavers.json");
        return File.Exists(file) ? [.. System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!["weavers"]!.AsArray().Select(w => string.Join(' ', w!["run"]!.AsArray().Select(a => (string)a!)))] : [];
    }

    [Fact]
    public void FodyWeaverPackage_GetsACommandForTheHostAndDoesNotInstallFody()
    {
        string[] commands = InstallAndReadWeavers("acme.weave.fody", new() { ["netstandard2.0/Acme.Weave.Fody.dll"] = "weaver" },
            """<dependencies><dependency id="Fody" version="6.0.0" /></dependencies>""");

        Assert.Equal(["dotnet {tools}/Prowl.Weaver.dll {assembly} {package}/.tools/fody/Acme.Weave.Fody.dll"], commands);
        Assert.Null(_bed.Manager.Find("fody"));
    }

    [Fact]
    public void TargetThatOnlyRunsAToolOnTheAssembly_GetsThatToolAsACommand()
    {
        const string targets = """
            <Project>
              <PropertyGroup>
                <_Dir>$(MSBuildThisFileDirectory)..\tools\net8.0\any\</_Dir>
                <_Exe>$(_Dir)Acme.Weaver.dll</_Exe>
              </PropertyGroup>
              <Target Name="Weave" AfterTargets="Build">
                <Message Importance="high" Text="weaving" />
                <Exec Command="dotnet &quot;$(_Exe)&quot; &quot;$(TargetPath)&quot;" />
              </Target>
            </Project>
            """;

        string[] commands = InstallAndReadWeavers("acme.wicked", new()
        {
            ["build/Acme.Wicked.targets"] = targets,
            ["buildTransitive/Acme.Wicked.targets"] = targets,
            ["tools/net8.0/any/Acme.Weaver.dll"] = "tool",
        });

        Assert.Equal(["dotnet {package}/.tools/net8.0/any/Acme.Weaver.dll {assembly}"], commands);
        Assert.True(File.Exists(Path.Combine(_bed.Manager.Find("acme.wicked")!.Folder, ".tools", "net8.0", "any", "Acme.Weaver.dll")));
    }

    [Fact]
    public void TargetInAFrameworkSubfolder_ResolvesPathsFromItsOwnFolder()
    {
        const string targets = """
            <Project>
              <Target Name="Weave" AfterTargets="Build">
                <Exec Command="dotnet &quot;$(MSBuildThisFileDirectory)..\..\tools\Acme.Deep.dll&quot; &quot;$(TargetPath)&quot;" />
              </Target>
            </Project>
            """;

        string[] commands = InstallAndReadWeavers("acme.deep", new()
        {
            ["build/net8.0/Acme.Deep.targets"] = targets,
            ["tools/Acme.Deep.dll"] = "tool",
        });

        Assert.Equal(["dotnet {package}/.tools/Acme.Deep.dll {assembly}"], commands);
    }

    [Fact]
    public void PackageWithOtherMsBuildTargetsInstalls_WithNoWeaverCommand()
        => Assert.Empty(InstallAndReadWeavers("acme.weave", new() { ["build/Acme.Weave.targets"] = "<Project><Target Name=\"Weave\" /></Project>" }));

    [Fact]
    public void HighestMinimumVersionWinsWhenRequestsCombine()
    {
        var source = new NuGetSource();
        Assert.Equal("2.1.0", source.Reconcile("2.0.0", "2.1.0"));
        Assert.Equal("2.1.0", source.Reconcile("2.1.0", "2.0.0"));
    }

    private sealed class FakeFeed : HttpMessageHandler
    {
        private readonly Dictionary<string, Dictionary<string, string>> _packages = [];

        public void Add(string id, string version, Dictionary<string, string> files) => _packages[$"{id}/{version}"] = files;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri!.ToString();
            if (url == IndexUrl)
                return Json("""{"version":"3.0.0","resources":[{"@type":"SearchQueryService/Versioned","@id":"http://feed.test/search"},{"@type":"PackageBaseAddress/3.0.0","@id":"http://feed.test/flat/"},{"@type":"RegistrationsBaseUrl/3.6.0","@id":"http://feed.test/reg/"}]}""");

            if (url.StartsWith(Feed + "/reg/")) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            string path = url[(Feed + "/flat/").Length..];
            if (path.EndsWith("/index.json"))
            {
                string id = path[..^"/index.json".Length];
                var versions = _packages.Keys.Where(k => k.StartsWith(id + "/")).Select(k => $"\"{k[(id.Length + 1)..]}\"");
                return Json($"{{\"versions\":[{string.Join(',', versions)}]}}");
            }

            string[] parts = path.Split('/');
            if (_packages.TryGetValue($"{parts[0]}/{parts[1]}", out var files))
            {
                var stream = new MemoryStream();
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                    foreach ((string name, string text) in files)
                    {
                        using Stream entry = zip.CreateEntry(name).Open();
                        entry.Write(Encoding.UTF8.GetBytes(text));
                    }
                stream.Position = 0;
                return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(stream) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }
}
