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

    [Fact]
    public void OnlyTrueCompanionsAreExtractedBesideAnAsset()
    {
        var stream = new MemoryStream();
        using (var write = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string name, string text)
            {
                using var w = new StreamWriter(write.CreateEntry(name).Open());
                w.Write(text);
            }
            Entry("manifest.json", """{ "assets": [ { "path": "Pack/a.txt" }, { "path": "Pack/b.txt" }, { "path": "Pack/d.txt" } ] }""");
            Entry("Assets/Pack/a.txt", "a");
            Entry("Assets/Pack/a.txt.meta", "a meta");
            Entry("Assets/Pack/b.txt", "b");
            Entry("Assets/Pack/b.txt.meta", "b meta");
            Entry("Assets/Pack/d.txt", "d");
            Entry("Assets/Pack/a.bin", "companion");
        }
        stream.Position = 0;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var targets = new ProwlPackage.ImportTargets(Project, zip);

        Assert.True(ProwlPackage.ExtractAsset(zip, new PackageAssetEntry { Path = "Pack/a.txt", Guid = Guid.NewGuid().ToString() }, targets));

        string folder = Path.Combine(Project.AssetsPath, "Pack");
        Assert.Equal(["a.bin", "a.txt", "a.txt.meta"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }
}
