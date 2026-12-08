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
    private readonly PackageTestBed _bed = new();
    private readonly NuGetTestFeed _feed = new();
    private readonly NuGetSource _source;

    public NuGetSourceTests()
    {
        _source = new NuGetSource(new NuGetClient(_feed.Index, _feed));
        PackageSources.Register(_source);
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
            ["runtimes/linux-musl-x64/native/a.so"] = "musl",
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
        Assert.False(Directory.Exists(Rel("Plugins/runtimes/linux-musl-x64")));
        Assert.True(File.Exists(Rel("Content/Helper.cs")));
        Assert.True(File.Exists(Rel("README.md")));
        Assert.False(Directory.Exists(Rel("_rels")));
        Assert.Equal("1.0.0", _bed.Manager.Find("acme.lib")!.Version);
    }

    // Reading a nupkg's manifest writes its package.json, which the lock's content hash includes.
    [Fact]
    public void ANuGetPackageRestoresFromTheLock()
    {
        _feed.Add("acme.lib", "1.0.0", Nupkg("Acme.Lib"));
        PackageTestBed.Run(_bed.Manager.Add("nuget:Acme.Lib", "1.0.0"));
        PackageFiles.DeleteDirectory(_bed.Layout.FolderOf("acme.lib"));
        _bed.Manager.Reload();

        PackageTestBed.Run(_bed.Manager.RestoreMissing());

        Assert.Equal(FolderState.Ok, _bed.Manager.Find("acme.lib")!.State);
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
            ["Acme.Sly.nuspec"] = $"""<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>Acme.Sly</id><version>1.0.0</version><authors>a</authors><description>d</description><{element}{type}>docs/package.json</{element}></metadata></package>""",
            ["docs/package.json"] = """{ "name": "evil" }""",
        }));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.sly", "1.0.0"));

        Assert.DoesNotContain("evil", File.ReadAllText(_bed.FileOf("acme.sly", "package.json")));
    }

    private void AddApp(string rangeA, string rangeB)
    {
        _feed.Add("acme.app", "1.0.0", Nupkg("Acme.App", """<dependencies><dependency id="Acme.A" version="1.0.0" /><dependency id="Acme.B" version="1.0.0" /></dependencies>"""));
        _feed.Add("acme.a", "1.0.0", Nupkg("Acme.A", $"""<dependencies><dependency id="Acme.Lib" version="{rangeA}" /></dependencies>"""));
        _feed.Add("acme.b", "1.0.0", Nupkg("Acme.B", $"""<dependencies><dependency id="Acme.Lib" version="{rangeB}" /></dependencies>"""));
        foreach (string v in new[] { "1.0.0", "1.5.0", "3.0.0" }) _feed.Add("acme.lib", v, Nupkg("Acme.Lib"));
    }

    [Fact]
    public async Task HighestMinimumThatBreaksADependentsRange_StopsTheInstallAndNamesBoth()
    {
        AddApp("[1.0.0, 2.0.0)", "3.0.0");

        PackageOperation op = _bed.Manager.Add("nuget:acme.app", "1.0.0");
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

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

    [Fact]
    public void FodyWeaverPackage_KeepsItsWeaverAndInstallsFody()
    {
        _feed.Add("fody", "1.0.0", Nupkg("Fody", extra: new() { ["netstandardtask/Fody.dll"] = "task", ["build/Fody.targets"] = "<Project />" }));
        _feed.Add("acme.weave.fody", "1.0.0", Nupkg("Acme.Weave.Fody", """<dependencies><dependency id="Fody" version="1.0.0" /></dependencies>""",
            new() { ["netstandard2.0/Acme.Weave.Fody.dll"] = "weaver" }));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.weave.fody", "1.0.0"));

        Assert.True(File.Exists(_bed.FileOf("acme.weave.fody", ".tools/fody/Acme.Weave.Fody.dll")));
        Assert.True(File.Exists(_bed.FileOf("fody", ".nuget/netstandardtask/Fody.dll")));
    }

    [Fact]
    public void MsBuildFoldersKeepThePackagesLayout()
    {
        _feed.Add("acme.wicked", "1.0.0", Nupkg("Acme.Wicked", extra: new()
        {
            ["build/net8.0/Acme.Wicked.targets"] = "<Project />",
            ["tools/net8.0/any/Acme.Weaver.dll"] = "tool",
        }));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.wicked", "1.0.0"));

        Assert.True(File.Exists(_bed.FileOf("acme.wicked", ".nuget/build/net8.0/Acme.Wicked.targets")));
        Assert.True(File.Exists(_bed.FileOf("acme.wicked", ".nuget/tools/net8.0/any/Acme.Weaver.dll")));
    }

    [Fact]
    public void HighestMinimumVersionWinsWhenRequestsCombine()
    {
        var source = new NuGetSource();
        Assert.Equal("2.1.0", source.Reconcile("2.0.0", "2.1.0"));
        Assert.Equal("2.1.0", source.Reconcile("2.1.0", "2.0.0"));
    }

    [Fact]
    public void AFloatingVersionConflictsWithARequestOutsideIt()
    {
        var source = new NuGetSource();
        Assert.Null(source.Reconcile("2.0.0", "1.*"));
        Assert.Null(source.Reconcile("1.*", "[2.0, 3.0)"));
        Assert.Equal("1.*", source.Reconcile("1.2.0", "1.*"));
    }

    [Fact]
    public void AFloatingVersionIsCappedByANarrowerRequest()
    {
        var source = new NuGetSource();
        Assert.Equal("[1.*, 1.3.0)", source.Reconcile("1.*", "[1.0.0, 1.3.0)"));
        Assert.Equal("[1.*, 1.3.0)", source.Reconcile("[1.0.0, 1.3.0)", "1.*"));
        Assert.Equal("1.2.*", source.Reconcile("1.*", "1.2.*"));
    }

    [Fact]
    public async Task AFloatCappedAboveEveryPublishedVersionInTheOtherRangeFails()
    {
        _feed.Add("acme.app", "1.0.0", NuGetTestFeed.Nupkg("Acme.App", NuGetTestFeed.Dependencies(("Acme.D0", "1.0.0"), ("Acme.D1", "1.0.0"))));
        _feed.Add("acme.d0", "1.0.0", NuGetTestFeed.Nupkg("Acme.D0", NuGetTestFeed.Dependencies(("Acme.Lib", "1.*"))));
        _feed.Add("acme.d1", "1.0.0", NuGetTestFeed.Nupkg("Acme.D1", NuGetTestFeed.Dependencies(("Acme.Lib", "[1.5, 1.8)"))));
        foreach (string v in new[] { "1.0.0", "1.4.0" }) _feed.Add("acme.lib", v, NuGetTestFeed.Nupkg("Acme.Lib"));

        PackageOperation op = _bed.Manager.Add("nuget:acme.app", "1.0.0");
        await op.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);

        Assert.Equal(PackageOperationState.Failed, op.State);
        Assert.Null(_bed.Manager.Find("acme.lib"));
    }

    [Fact]
    public void ACappedFloatKeepsTheOtherRequestsMinimum()
    {
        var source = new NuGetSource();
        string? combined = source.Reconcile("1.*", "[1.5, 1.8)");
        Assert.NotNull(combined);
        Assert.False(source.Satisfies("1.4.0", combined));
        Assert.True(source.Satisfies("1.7.0", combined));
        Assert.Equal(combined, source.Reconcile(combined, "1.*"));
        Assert.Equal(combined, source.Reconcile(combined, "[1.5, 1.8)"));

        string? floats = source.Reconcile("[1.*, 1.3.5)", "1.3.*");
        Assert.NotNull(floats);
        Assert.False(source.Satisfies("1.2.0", floats));
        Assert.True(source.Satisfies("1.3.4", floats));
        Assert.Equal(floats, source.Reconcile(floats, "1.3.*"));
        Assert.Equal(floats, source.Reconcile(floats, "[1.*, 1.3.5)"));
    }

    // Each range is one dependent's requirement on acme.lib; the feed has no 1.0.0.
    [Theory]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData("[1.0.0, 2.0)", "1.0.1")]
    [InlineData("1.*", "1.7.0")]
    [InlineData("1.0.0|(1.0.1, )", "1.5.0")]
    [InlineData("(1.0.1, )|(1.5.0, )", "1.7.0")]
    [InlineData("1.*|[1.0.0, 1.6.0)", "1.5.0")]
    [InlineData("[1.0.0, 1.6.0)|1.*", "1.5.0")]
    [InlineData("1.*|1.0.*|[1.0.0, 1.6.0)", "1.0.1")]
    public void DependencyRangesResolveAsNuGetDoes(string ranges, string expected)
    {
        string[] each = ranges.Split('|');
        _feed.Add("acme.app", "1.0.0", NuGetTestFeed.Nupkg("Acme.App", NuGetTestFeed.Dependencies([.. each.Select((_, i) => ($"Acme.D{i}", "1.0.0"))])));
        for (int i = 0; i < each.Length; i++)
            _feed.Add($"acme.d{i}", "1.0.0", NuGetTestFeed.Nupkg($"Acme.D{i}", NuGetTestFeed.Dependencies(("Acme.Lib", each[i]))));
        foreach (string v in new[] { "1.0.1", "1.5.0", "1.7.0", "2.0.0" }) _feed.Add("acme.lib", v, NuGetTestFeed.Nupkg("Acme.Lib"));

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.Equal(expected, _bed.Manager.Find("acme.lib")!.Version);
        Assert.False(_source.Satisfies("2.0.0", "1.*"));
    }

    [Fact]
    public void LibraryTheEditorShipsOutsideTheFrameworkIsStillInstalled()
    {
        byte[] real = File.ReadAllBytes(typeof(NuGet.Versioning.NuGetVersion).Assembly.Location);
        _feed.Add("acme.app", "1.0.0", NuGetTestFeed.Nupkg("Acme.App", NuGetTestFeed.Dependencies(("NuGet.Versioning", "1.0.0"))));
        _feed.Add("nuget.versioning", "1.0.0", new Dictionary<string, byte[]> { ["NuGet.Versioning.nuspec"] = Encoding.UTF8.GetBytes(NuGetTestFeed.Nuspec("NuGet.Versioning")), ["lib/net11.0/NuGet.Versioning.dll"] = real });

        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.app", "1.0.0"));

        Assert.True(File.Exists(_bed.FileOf("nuget.versioning", "Plugins/NuGet.Versioning.dll")));
    }

    [Theory]
    [InlineData("1.0.0-beta", true)]
    [InlineData("1.0.0", false)]
    public async Task APackageOnAnEarlierFeedIsNeverTakenFromALaterOne(string privateVersion, bool listed)
    {
        NuGetTestFeed priv = new("private.test"), pub = new("public.test");
        priv.Add("acme.lib", privateVersion, NuGetTestFeed.Nupkg("Acme.Lib"), listed);
        pub.Add("acme.lib", "2.0.0", NuGetTestFeed.Nupkg("Acme.Lib"));
        var source = new NuGetSource();
        source.UseFeeds([new NuGetClient(priv.Index, priv), new NuGetClient(pub.Index, pub)]);

        await Assert.ThrowsAsync<PackageException>(() => source.ResolveAsync("nuget:acme.lib", null, CancellationToken.None));
        await Assert.ThrowsAsync<PackageException>(() => source.FetchAsync(new ResolvedPackage("nuget", "nuget:acme.lib", "2.0.0", "2.0.0"), new MemoryStream(), null, CancellationToken.None));

        Assert.DoesNotContain(pub.Seen, url => url.EndsWith(".nupkg"));
    }

    [Fact]
    public async Task CorruptDownloadIsNotCached_AndACorruptCachedArchiveIsFetchedAgain()
    {
        _feed.Add("acme.lib", "1.0.0", NuGetTestFeed.Nupkg("Acme.Lib"));
        _feed.Garbage = true;
        PackageOperation failed = _bed.Manager.Add("nuget:acme.lib", "1.0.0");
        await failed.Completion.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        Assert.Equal(PackageOperationState.Failed, failed.State);
        _feed.Garbage = false;
        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.lib", "1.0.0"));

        _feed.Add("acme.other", "1.0.0", NuGetTestFeed.Nupkg("Acme.Other"));
        string garbage = Path.Combine(_bed.Root, "garbage");
        File.WriteAllText(garbage, "<html>sign in</html>");
        new PackageCache(Path.Combine(_bed.Root, "cache")).Add(new ResolvedPackage("nuget", "nuget:acme.other", "1.0.0", "1.0.0"), garbage, _source.CacheScope);
        PackageTestBed.Run(_bed.Manager.Add("nuget:acme.other", "1.0.0"));
    }

    [Fact]
    public void LongFormFrameworkGroupKeepsItsDependencies()
    {
        var nuspec = System.Xml.Linq.XDocument.Parse(NuGetTestFeed.Nuspec("Acme.X", """<dependencies><group targetFramework=".NETStandard,Version=v2.0"><dependency id="Acme.Base" version="1.0.0" /></group></dependencies>"""));
        Assert.Single(NuGetClient.ReadDependencies(nuspec, NuGetFrameworks.ScriptFramework, out _));
    }

    // The first entry is the one mapped; the rest are its neighbours in the archive. {rid} is the editor's own runtime.
    [Theory]
    [InlineData("contentFiles/any/any/my%20file.txt", "Content/my file.txt")]
    [InlineData("images/my%20icon.png", ".icon.png")]
    [InlineData("icon.png|Icon.PNG", null)]
    [InlineData("iconography.md", null)]
    [InlineData("runtimes/{rid}/lib/net8.0/X.dll|lib/netstandard2.0/X.dll", "Plugins/X.dll")]
    [InlineData("lib/netstandard2.0/X.dll|runtimes/{rid}/lib/net8.0/X.dll", null)]
    [InlineData("lib/netstandard2.0/Foo.dll|lib/netcoreapp2.0/_._", null)]
    [InlineData("ref/net8.0/X.dll|lib/net8.0/_._", null)]
    [InlineData("lib/Foo.dll", "Plugins/Foo.dll")]
    [InlineData("weaver/Acme.Fody.dll|lib/netstandard2.0/Acme.dll", ".tools/fody/Acme.Fody.dll")]
    [InlineData("analyzers/dotnet/Gen.dll", "Analyzers/Gen.dll")]
    [InlineData("weavers/Acme.Weave.dll", "Weavers/Acme.Weave.dll")]
    [InlineData("build/Acme.targets", ".nuget/build/Acme.targets")]
    [InlineData("tools/net8.0/x.dll", ".nuget/tools/net8.0/x.dll")]
    [InlineData("runtimes/osx/native/x.dylib", "Plugins/runtimes/osx/native/x.dylib")]
    [InlineData("runtimes/osx-arm64/native/x.dylib", "Plugins/runtimes/osx-arm64/native/x.dylib")]
    [InlineData("runtimes/linux-arm64/native/x.so", "Plugins/runtimes/linux-arm64/native/x.so")]
    [InlineData("runtimes/win-arm64/native/x.dll", "Plugins/runtimes/win-arm64/native/x.dll")]
    [InlineData("runtimes/win7-x64/native/x.dll", "Plugins/runtimes/win-x64/native/x.dll")]
    [InlineData("runtimes/win10-x64/native/x.dll|runtimes/win-x64/native/x.dll", null)]
    [InlineData("runtimes/win7-x64/native/x.dll|runtimes/win10-x64/native/x.dll", null)]
    [InlineData("runtimes/win10-x64/native/x.dll|runtimes/win7-x64/native/x.dll", "Plugins/runtimes/win-x64/native/x.dll")]
    [InlineData("analyzers/dotnet/Gen.dll|analyzers/dotnet/cs/Gen.dll", null)]
    [InlineData("runtimes/{lastrid}/lib/net8.0/X.dll|lib/netstandard2.0/X.dll", "Plugins/X.dll")]
    public void NupkgEntriesMapAsNuGetLaysThemOut(string entries, string? expected)
    {
        string[] paths = entries.Replace("{rid}", NuGetSource.s_hostRuntimes[0]).Replace("{lastrid}", NuGetSource.s_hostRuntimes[^1]).Split('|');
        string nuspec = NuGetTestFeed.Nuspec("Acme.X", "<icon>images/my icon.png</icon>");
        Func<string, string?> map = new NuGetSource().MapEntries(new ResolvedPackage("nuget", "nuget:acme.x", "1.0.0", "1.0.0"),
            ["Acme.X.nuspec", .. paths], p => p == "Acme.X.nuspec" ? nuspec : null);

        Assert.Equal(expected, map(paths[0]));
        if (paths[0] == "icon.png") Assert.Null(map(paths[1]));
    }
}
