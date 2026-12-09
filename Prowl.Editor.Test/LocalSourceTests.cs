// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class LocalSourceTests : IDisposable
{
    private const string PackageJson = """{ "name": "com.acme.local", "version": "1.0.0" }""";
    private readonly PackageTestBed _bed = new();
    private readonly TempFolder _src = new();

    public LocalSourceTests()
    {
        PackageSources.EnsureDefaults();
        PackageSources.Register(new FolderSource());
        PackageSources.Register(new ZipSource());
        Directory.CreateDirectory(Path.Combine(_src, "tool", "Runtime"));
        File.WriteAllText(Path.Combine(_src, "tool", "package.json"), PackageJson);
        File.WriteAllText(Path.Combine(_src, "tool", "Runtime", "T.cs"), "// v1");
    }

    public void Dispose()
    {
        _bed.Dispose();
        _src.Dispose();
    }

    private string Resolved => PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.local"].Resolved;

    [Theory]
    [InlineData("T.cs")]
    [InlineData("T.cs.meta")]
    public void AChangeInAFolderSourceIsAnUpdate(string file)
    {
        string changed = Path.Combine(_src, "tool", "Runtime", file);
        File.WriteAllText(changed, "// v1");
        PackageTestBed.Run(_bed.Manager.Add("folder:" + Path.Combine(_src, "tool")));
        string first = Resolved;

        File.WriteAllText(changed, "// v2");
        PackageTestBed.Run(_bed.Manager.ChangeVersion("com.acme.local", null));

        Assert.NotEqual(first, Resolved);
        Assert.Equal("// v2", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/" + file)));
    }

    [Theory]
    [InlineData("tool-main/README.md")]
    [InlineData(".DS_Store")]
    [InlineData("__MACOSX/tool-main/._package.json")]
    public void ZipSourceLooksThroughOneWrapperFolderBesideFinderFiles(string beside)
    {
        string zip = _src["tool.zip"];
        File.WriteAllBytes(zip, TestZip.Of(("tool-main/package.json", PackageJson), ("tool-main/Runtime/T.cs", "// v1"), (beside, "x")));

        PackageTestBed.Run(_bed.Manager.Add("zip:" + zip));

        Assert.Equal("// v1", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/T.cs")));
        Assert.Equal(FolderState.Ok, _bed.Manager.Find("com.acme.local")!.State);
        Assert.False(Directory.Exists(_bed.FileOf("com.acme.local", "__MACOSX")));
    }

    [Fact]
    public async Task ZipAddressIsDownloadedAgainOnEachResolve()
    {
        byte[] body = TestZip.Of(("Runtime/T.cs", "// v1"));
        var source = new ZipSource(new HttpClient(HttpStub.Always(() => HttpStub.Bytes(body))));
        ResolvedPackage first = await source.ResolveAsync("zip:http://zip.test/tool.zip", null, CancellationToken.None);

        body = TestZip.Of(("Runtime/T.cs", "// v2"));
        ResolvedPackage second = await source.ResolveAsync("zip:http://zip.test/tool.zip", null, CancellationToken.None);

        Assert.NotEqual(first.Resolved, second.Resolved);
    }

    [Fact]
    public async Task AStalledZipDownloadTimesOut()
    {
        var source = new ZipSource(new HttpClient(HttpStub.Stalled())) { DownloadTimeout = TimeSpan.FromMilliseconds(300) };

        var ex = await Assert.ThrowsAsync<PackageException>(() => source.ResolveAsync("zip:http://zip.test/tool.zip", null, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Contains("did not answer in time", ex.Message);
    }

    [Fact]
    public void LocalSourcesBesideTheProjectAreWrittenRelativeAndReadFromTheProject()
    {
        string beside = Path.Combine(_bed.Root, "Shared");
        PackageFiles.CopyDirectory(Path.Combine(_src, "tool"), Path.Combine(beside, "tool"), cancel: TestContext.Current.CancellationToken);
        File.WriteAllBytes(Path.Combine(beside, "tool.zip"), TestZip.Of(("package.json", """{ "name": "com.acme.zipped", "version": "1.0.0" }""")));

        PackageTestBed.Run(_bed.Manager.Add("folder:" + Path.Combine(beside, "tool")));
        var manifest = ProjectManifest.Load(_bed.Layout.ManifestPath);
        manifest.Dependencies["com.acme.zipped"] = new PackageDependency("zip:Shared/tool.zip", null);
        manifest.Save(_bed.Layout.ManifestPath);
        _bed.Manager.Reload();
        PackageTestBed.Run(_bed.Manager.RestoreMissing());

        Assert.Contains("\"folder:Shared/tool\"", File.ReadAllText(_bed.Layout.ManifestPath));
        Assert.True(File.Exists(_bed.FileOf("com.acme.zipped", "package.json")));
    }

    [Theory]
    [InlineData("https://user:pass@zip.test/tool.zip")]
    [InlineData("https://zip.test/tool.zip?token=abc")]
    [InlineData("https://bucket.test/tool.zip?X-Amz-Signature=abc")]
    [InlineData("https://storage.test/tool.zip?X-Goog-Signature=abc")]
    [InlineData("https://storage.test/tool.zip?x-goog-credential=abc")]
    [InlineData("https://storage.test/tool.zip?apikey=abc")]
    [InlineData("https://storage.test/tool.zip?AUTH=abc")]
    [InlineData("https://storage.test/tool.zip?jwt=abc")]
    [InlineData("https://functions.test/api/tool.zip?code=abc")]
    [InlineData("https://storage.test/tool.zip#access_token=abc")]
    [InlineData("https://storage.test/tool.zip?v=1#a=b&token=abc")]
    [InlineData("https://example.test/tool.zip?private_token=abc")]
    [InlineData("https://example.test/tool.zip?api-key=abc")]
    [InlineData("https://example.test/tool.zip?X-Api-Key=abc")]
    [InlineData("https://example.test/tool.zip?access_key=abc")]
    [InlineData("https://example.test/tool.zip?client_secret=abc")]
    [InlineData("https://example.test/tool.zip?credential=abc")]
    [InlineData("https://example.test/tool.zip?version=2", false)]
    public void AZipAddressCarryingASecretIsRefused(string address, bool refused = true)
    {
        string Normalize() => new ZipSource().Normalize("zip:" + address);

        if (refused) Assert.Contains("carries a password or token", Assert.Throws<PackageException>(Normalize).Message);
        else Assert.Equal("zip:" + address, Normalize());
    }
}
