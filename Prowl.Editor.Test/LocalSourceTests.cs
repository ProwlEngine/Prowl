// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class LocalSourceTests : IDisposable
{
    private readonly PackageTestBed _bed = new();
    private readonly string _src = Path.Combine(Path.GetTempPath(), "prowl-src-" + Guid.NewGuid().ToString("N"));

    public LocalSourceTests()
    {
        PackageSources.EnsureDefaults();
        PackageSources.Register(new FolderSource());
        PackageSources.Register(new ZipSource());
        Directory.CreateDirectory(Path.Combine(_src, "tool", "Runtime"));
        File.WriteAllText(Path.Combine(_src, "tool", "package.json"), """{ "name": "com.acme.local", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(_src, "tool", "Runtime", "T.cs"), "// v1");
    }

    public void Dispose()
    {
        _bed.Dispose();
        PackageFiles.DeleteDirectory(_src);
    }

    [Fact]
    public void FolderSourceInstallsAndAChangeInTheFolderIsAnUpdate()
    {
        string spec = "folder:" + Path.Combine(_src, "tool");
        PackageTestBed.Run(_bed.Manager.Add(spec));
        string first = PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.local"].Resolved;

        File.WriteAllText(Path.Combine(_src, "tool", "Runtime", "T.cs"), "// v2");
        PackageTestBed.Run(_bed.Manager.ChangeVersion("com.acme.local", null));

        Assert.NotEqual(first, PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.local"].Resolved);
        Assert.Equal("// v2", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/T.cs")));
    }

    [Fact]
    public void FolderSourceSeesAChangedMetaFileAsAnUpdate()
    {
        string meta = Path.Combine(_src, "tool", "Runtime", "T.cs.meta");
        File.WriteAllText(meta, "guid: 1");
        string spec = "folder:" + Path.Combine(_src, "tool");
        PackageTestBed.Run(_bed.Manager.Add(spec));
        string first = PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.local"].Resolved;

        File.WriteAllText(meta, "guid: 2");
        PackageTestBed.Run(_bed.Manager.ChangeVersion("com.acme.local", null));

        Assert.NotEqual(first, PackageLock.Load(_bed.Layout.LockPath).Packages["com.acme.local"].Resolved);
    }

    [Fact]
    public void ZipSourceLooksThroughAWrapperBesideHiddenFiles()
    {
        string zipPath = Path.Combine(_src, "tool.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "package.json"), "tool-main/package.json");
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "Runtime", "T.cs"), "tool-main/Runtime/T.cs");
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "package.json"), ".DS_Store");
        }

        PackageTestBed.Run(_bed.Manager.Add("zip:" + zipPath));

        Assert.Equal("// v1", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/T.cs")));
    }

    [Theory]
    [InlineData("zip:https://user:pass@zip.test/tool.zip")]
    [InlineData("zip:https://zip.test/tool.zip?token=abc")]
    [InlineData("zip:https://bucket.test/tool.zip?X-Amz-Signature=abc")]
    public void AZipAddressWithASecretIsRefused(string spec)
        => Assert.Throws<PackageException>(() => new ZipSource().Normalize(spec));

    [Fact]
    public void ZipSourceLooksThroughOneWrapperFolder()
    {
        string zipPath = Path.Combine(_src, "tool.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "package.json"), "tool-main/package.json");
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "Runtime", "T.cs"), "tool-main/Runtime/T.cs");
        }

        PackageTestBed.Run(_bed.Manager.Add("zip:" + zipPath));

        Assert.Equal("// v1", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/T.cs")));
        Assert.Equal(FolderState.Ok, _bed.Manager.Find("com.acme.local")!.State);
    }
    [Fact]
    public void ZipSourceIgnoresFinderMetadata()
    {
        string zipPath = Path.Combine(_src, "tool.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "package.json"), "tool-main/package.json");
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "Runtime", "T.cs"), "tool-main/Runtime/T.cs");
            zip.CreateEntryFromFile(Path.Combine(_src, "tool", "package.json"), "__MACOSX/tool-main/._package.json");
        }

        PackageTestBed.Run(_bed.Manager.Add("zip:" + zipPath));

        Assert.Equal("// v1", File.ReadAllText(_bed.FileOf("com.acme.local", "Runtime/T.cs")));
        Assert.False(Directory.Exists(_bed.FileOf("com.acme.local", "__MACOSX")));
    }

    [Fact]
    public async Task ZipAddressIsDownloadedAgainOnEachResolve()
    {
        var server = new ZipServer();
        var source = new ZipSource(new HttpClient(server));
        server.Body = ZipOf("// v1");
        ResolvedPackage first = await source.ResolveAsync("zip:http://zip.test/tool.zip", null, CancellationToken.None);

        server.Body = ZipOf("// v2");
        ResolvedPackage second = await source.ResolveAsync("zip:http://zip.test/tool.zip", null, CancellationToken.None);

        Assert.NotEqual(first.Resolved, second.Resolved);
    }

    [Fact]
    public async Task AStalledZipDownloadTimesOut()
    {
        var source = new ZipSource(new HttpClient(new Stalled())) { DownloadTimeout = TimeSpan.FromMilliseconds(300) };

        var ex = await Assert.ThrowsAsync<PackageException>(() => source.ResolveAsync("zip:http://zip.test/tool.zip", null, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.Contains("did not answer in time", ex.Message);
    }

    [Fact]
    public void LocalSourcesBesideTheProjectAreWrittenRelativeAndReadFromTheProject()
    {
        string beside = Path.Combine(_bed.Root, "Shared");
        PackageFiles.CopyDirectory(Path.Combine(_src, "tool"), Path.Combine(beside, "tool"), cancel: TestContext.Current.CancellationToken);
        using (var zip = ZipFile.Open(Path.Combine(beside, "tool.zip"), ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("package.json").Open()))
            writer.Write("""{ "name": "com.acme.zipped", "version": "1.0.0" }""");

        PackageTestBed.Run(_bed.Manager.Add("folder:" + Path.Combine(beside, "tool")));
        var manifest = ProjectManifest.Load(_bed.Layout.ManifestPath);
        manifest.Dependencies["com.acme.zipped"] = new PackageDependency("zip:Shared/tool.zip", null);
        manifest.Save(_bed.Layout.ManifestPath);
        _bed.Manager.Reload();
        PackageTestBed.Run(_bed.Manager.RestoreMissing());

        Assert.Contains("\"folder:Shared/tool\"", File.ReadAllText(_bed.Layout.ManifestPath));
        Assert.True(File.Exists(_bed.FileOf("com.acme.zipped", "package.json")));
    }

    private sealed class Stalled : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    private byte[] ZipOf(string script)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(zip.CreateEntry("Runtime/T.cs").Open()))
                writer.Write(script);
        return stream.ToArray();
    }

    private sealed class ZipServer : HttpMessageHandler
    {
        public byte[] Body = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(Body) });
    }

    [Theory]
    [InlineData("https://storage.test/tool.zip?X-Goog-Signature=abc")]
    [InlineData("https://storage.test/tool.zip?x-goog-credential=abc")]
    [InlineData("https://storage.test/tool.zip?apikey=abc")]
    [InlineData("https://storage.test/tool.zip?AUTH=abc")]
    [InlineData("https://storage.test/tool.zip?jwt=abc")]
    [InlineData("https://functions.test/api/tool.zip?code=abc")]
    [InlineData("https://storage.test/tool.zip#access_token=abc")]
    [InlineData("https://storage.test/tool.zip?v=1#a=b&token=abc")]
    public void ZipAddressCarryingASecretIsRefused(string address)
    {
        PackageException error = Assert.Throws<PackageException>(() => new ZipSource().Normalize("zip:" + address));
        Assert.Contains("carries a password or token", error.Message);
    }

    [Theory]
    [InlineData("private_token")]
    [InlineData("api-key")]
    [InlineData("X-Api-Key")]
    [InlineData("access_key")]
    [InlineData("client_secret")]
    [InlineData("credential")]
    public void ZipAddressWithASecretParameterIsRefused(string parameter)
    {
        PackageException error = Assert.Throws<PackageException>(() => new ZipSource().Normalize($"zip:https://example.test/tool.zip?{parameter}=abc"));
        Assert.Contains("carries a password or token", error.Message);
        Assert.Equal("zip:https://example.test/tool.zip?version=2", new ZipSource().Normalize("zip:https://example.test/tool.zip?version=2"));
    }
}
