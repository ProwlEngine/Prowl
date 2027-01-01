// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

public sealed class PackageJunctionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prowl-junction-" + Guid.NewGuid().ToString("N"));
    private readonly string _package;
    private readonly string _outsideFile;

    public PackageJunctionTests()
    {
        _package = Path.Combine(_root, "package");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_package);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(_package, "package.json"), "{}");
        _outsideFile = Path.Combine(outside, "secret.txt");
        File.WriteAllText(_outsideFile, "not the package's");
        File.SetAttributes(_outsideFile, FileAttributes.ReadOnly);
    }

    public void Dispose()
    {
        File.SetAttributes(_outsideFile, FileAttributes.Normal);
        Directory.Delete(_root, true);
    }

    [Fact]
    public void FolderWalksDoNotFollowJunctions()
    {
        PackageGuardTests.Link(Path.Combine(_package, "link"), Path.GetDirectoryName(_outsideFile)!);

        Assert.DoesNotContain(PackageFiles.ContentFiles(_package), f => f.Contains("secret", StringComparison.Ordinal));
        string copy = Path.Combine(_root, "copy");
        PackageFiles.CopyDirectory(_package, copy, cancel: TestContext.Current.CancellationToken);
        Assert.False(File.Exists(Path.Combine(copy, "link", "secret.txt")));

        PackageFiles.DeleteDirectory(_package);
        Assert.True(File.Exists(_outsideFile));
        Assert.True(File.GetAttributes(_outsideFile).HasFlag(FileAttributes.ReadOnly));
    }
}
