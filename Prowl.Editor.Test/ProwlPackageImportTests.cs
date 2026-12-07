// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;

using Xunit;

namespace Prowl.Editor.Test;

public class ProwlPackageImportTests : EditorTestHarness
{
    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("Sub/../../evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("Packages:/../evil.txt")]
    [InlineData("Packages:/com.a.b/../../evil.txt")]
    public void PathsLeavingTheProjectGoNowhere(string assetPath)
    {
        Directory.CreateDirectory(Path.Combine(Project.PackagesPath, "com.a.b"));
        using var zip = new ZipArchive(new MemoryStream(), ZipArchiveMode.Create);
        var targets = new ProwlPackage.ImportTargets(Project, zip);

        Assert.Null(targets.FileOf(assetPath));
    }

    [Fact]
    public void PathsInsideTheProjectAreKept()
    {
        Directory.CreateDirectory(Path.Combine(Project.PackagesPath, "com.a.b"));
        using var zip = new ZipArchive(new MemoryStream(), ZipArchiveMode.Create);
        var targets = new ProwlPackage.ImportTargets(Project, zip);

        Assert.NotNull(targets.FileOf("Sub/ok.txt"));
        Assert.NotNull(targets.FileOf("Packages:/com.a.b/ok.txt"));
    }
}
