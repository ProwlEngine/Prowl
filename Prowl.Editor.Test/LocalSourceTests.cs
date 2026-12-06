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
}
