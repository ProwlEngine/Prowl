// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Migration;
using Prowl.Editor.Projects;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>What the editor may write under Packages: and into locked folders, and how package paths read.</summary>
public class PackageGuardTests : EditorTestHarness
{
    private string MakePackage(string name, bool locked = false, string? at = null)
    {
        string folder = at ?? Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), "{}");
        if (locked) FolderLock.Write(folder, true, "Installed package.");
        return folder;
    }

    // A folder link: a junction on Windows, which needs no privilege there, a symlink elsewhere.
    internal static void Link(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        mklink.WaitForExit();
        Assert.Equal(0, mklink.ExitCode);
    }

    // A folder beside the project, deleted with the test.
    private TempFolder Outside() => new(Path.Combine(Path.GetDirectoryName(Project.RootPath)!, "outside-" + Guid.NewGuid().ToString("N")));

    [Fact]
    public void ALockedPackageKeepsItsGuidWhenAnOlderAssetsCopyClaimsIt()
    {
        File.WriteAllText(AssetAbsolutePath("a.metatest"), "copy");
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("a.metatest");
        string packageMeta = Path.Combine(MakePackage("com.acme.tool"), "a.metatest.meta");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "com.acme.tool", "a.metatest"), "original");
        File.Copy(AssetAbsolutePath("a.metatest.meta"), packageMeta);
        FolderLock.Write(Path.Combine(Project.PackagesPath, "com.acme.tool"), true, "Installed package.");
        string before = File.ReadAllText(packageMeta);

        Assets.Refresh();

        Assert.Equal(before, File.ReadAllText(packageMeta));
        Assert.Equal(guid, Assets.PathToGuid("Packages:/com.acme.tool/a.metatest"));
        Assert.NotEqual(guid, Assets.PathToGuid("a.metatest"));
    }

    [Fact]
    public void CreateMenuPrefabsAndDropsRefuseLockedFolders()
    {
        MakePackage("com.acme.tool", locked: true);
        Directory.CreateDirectory(AssetAbsolutePath("Locked"));
        FolderLock.Write(AssetAbsolutePath("Locked"), true, "Locked.");

        Assert.Null(AssetCreateMenu.CreateFolder("Packages:/com.acme.tool"));
        Assert.Null(AssetCreateMenu.CreateShader("Locked"));
        Assert.Null(ExternalAssetDrop.DropFolder(Project, "Packages:/com.acme.tool"));
        Assert.Null(ExternalAssetDrop.DropFolder(Project, "Packages:"));

        var go = new GameObject("Thing");
        var scene = new Scene(SceneMode.Edit);
        scene.Add(go);
        BindEditWorld(scene);
        Assert.False(Prefabs.PrefabUtility.SaveAsPrefabAssetAndConnect(go, "Locked/Thing.prefab"));

        Assert.Equal([FolderLock.FileName], Directory.EnumerateFileSystemEntries(AssetAbsolutePath("Locked")).Select(Path.GetFileName));
        Assert.Equal(["package.json"], Directory.EnumerateFileSystemEntries(Path.Combine(Project.PackagesPath, "com.acme.tool"))
            .Select(Path.GetFileName).Where(n => n != FolderLock.FileName));
    }

    [Fact]
    public void ADropOntoAPackageFolderGoesIntoThatPackage()
    {
        MakePackage("com.acme.tool");

        Assert.Equal("Packages:/com.acme.tool", ExternalAssetDrop.DropFolder(Project, "packages:/com.acme.tool"));
    }

    [Fact]
    public void ThePackagesRootAndLooseFilesThereAreNeverWritten()
    {
        MakePackage("com.acme.tool");
        File.WriteAllText(AssetAbsolutePath("a.txt"), "a");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), "{}");
        Assets.Refresh();

        Assets.DeleteAssetFolder("Packages:");
        Assets.DeleteAsset("Packages:/manifest.json");

        Assert.True(File.Exists(Path.Combine(Project.PackagesPath, "manifest.json")));
        Assert.True(Directory.Exists(Path.Combine(Project.PackagesPath, "com.acme.tool")));
        Assert.False(Assets.CopyAsset("a.txt", "Packages:/loose.txt"));
        Assert.False(File.Exists(Path.Combine(Project.PackagesPath, "loose.txt")));
    }

    [Fact]
    public void ALowercasePrefixIsThePackagesRootAndLockedLikeIt()
    {
        MakePackage("com.acme.tool", locked: true);
        File.WriteAllText(AssetAbsolutePath("a.txt"), "a");
        Assets.Refresh();

        Assert.False(Assets.CopyAsset("a.txt", "packages:/com.acme.tool/b.txt"));
        Assert.False(File.Exists(Path.Combine(Project.PackagesPath, "com.acme.tool", "b.txt")));
        Assert.False(Directory.Exists(AssetAbsolutePath("packages:")));
    }

    [Fact]
    public void DotDotInsideAPackageStillCountsAsOutsideOne()
    {
        MakePackage("com.acme.tool", locked: false);

        Assert.True(Project.IsOutsidePackage("Packages:/com.acme.tool/../manifest.json"));
    }

    [Theory]
    [InlineData("Sub/../../Packages/com.acme.tool/a.txt")]
    [InlineData("Packages:/other/../com.acme.tool/a.txt")]
    [InlineData("packages:/com.acme.tool/a.txt")]
    public void APathIntoALockedPackageIsLockedHoweverItIsSpelled(string path)
    {
        MakePackage("com.acme.tool", locked: true);

        Assert.True(FolderLock.IsLocked(path, out _));
    }

    [Fact]
    public void APackageNameInTheWrongCaseIsKeptOnlyWhereNamesIgnoreCase()
    {
        MakePackage("com.acme.tool", locked: false);

        Assert.Equal(!OperatingSystem.IsLinux(), Project.KeepsAssetPath("Packages:/COM.ACME.TOOL/a.txt"));
    }

    [Theory]
    [InlineData("Sub/../a.txt", "a.txt")]
    [InlineData("Packages:/../Assets/a.txt", "a.txt")]
    [InlineData("Packages:/com.x/./b/../a.txt", "Packages:/com.x/a.txt")]
    [InlineData("a.txt", "a.txt")]
    public void TheAssetIndexKeysPathsWithoutDotDot(string path, string expected)
    {
        Assert.Equal(expected, EditorAssetBackend.NormalizePath(path));
    }

    [Theory]
    [InlineData("Packages:", true)]
    [InlineData("Packages:/com.x/a.txt", true)]
    [InlineData("packages:/com.x/a.txt", true)]
    [InlineData("Packages:x/a.txt", false)]
    [InlineData("PackagesX/a.txt", false)]
    public void PackagePathsAreTheRootOrUnderIt(string path, bool package)
    {
        Assert.Equal(package, Project.IsPackagePath(path));
        Assert.Equal(package, Project.GetAbsolutePath(path).StartsWith(Project.PackagesPath, StringComparison.Ordinal));
    }

    [Fact]
    public void AnAssetsFolderNamedLikeTheRootIsNotAnAsset()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "A colon can't be in a name on Windows.");
        Directory.CreateDirectory(AssetAbsolutePath("Packages:"));
        File.WriteAllText(AssetAbsolutePath("Packages:/x.txt"), "x");

        Assets.Refresh();

        Assert.Null(Project.GetAssetPath(AssetAbsolutePath("Packages:/x.txt")));
        Assert.Equal(Guid.Empty, Assets.PathToGuid("Packages:/x.txt"));
        Assert.False(File.Exists(AssetAbsolutePath("Packages:/x.txt.meta")));
    }

    [Fact]
    public void AssetsResourcesWinOverAPackagesWhateverTheNames()
    {
        Directory.CreateDirectory(AssetAbsolutePath("Resources"));
        File.WriteAllText(AssetAbsolutePath("Resources/Default.txt"), "mine");
        string package = MakePackage("com.acme.tool");
        Directory.CreateDirectory(Path.Combine(package, "Resources"));
        File.WriteAllText(Path.Combine(package, "Resources", "Default.txt"), "theirs");
        Assets.Refresh();

        Assert.Equal(Assets.PathToGuid("Resources/Default.txt"), Assets.Resources.First(r => r.LoadPath == "Default").Guid);
    }

    [Fact]
    public void ChangesInsideALinkedPackageAreSeen()
    {
        using TempFolder cache = Outside();
        Link(Path.Combine(Project.PackagesPath, "com.link"), MakePackage("com.link", at: cache));
        Assets.Refresh();
        File.WriteAllText(Path.Combine(Project.PackagesPath, "com.link", "new.txt"), "n");

        bool seen = false;
        for (int i = 0; i < 60 && !seen; i++)
        {
            Thread.Sleep(50);
            Assets.ProcessFileChanges(force: true);
            seen = Assets.PathToGuid("Packages:/com.link/new.txt") != Guid.Empty;
        }
        Assert.True(seen);
    }

    [Fact]
    public void MigrationReadsLinkedPackages()
    {
        using TempFolder cache = Outside();
        File.WriteAllText(Path.Combine(MakePackage("com.link", at: cache), "a.shader"), "s");
        Link(Path.Combine(Project.PackagesPath, "com.link"), cache);

        Assert.Contains(new MigrationContext(Project).AssetFiles(".shader"), f => f.EndsWith("a.shader", StringComparison.Ordinal));
    }

    [Fact]
    public void ALockBehindAFolderLinkDoesNotBlockDeletingTheLink()
    {
        using TempFolder target = Outside();
        MakePackage("x", locked: true, at: target);
        Directory.CreateDirectory(AssetAbsolutePath("Linked"));
        Link(AssetAbsolutePath("Linked/inner"), target);
        Assets.Refresh();

        Assets.DeleteAssetFolder("Linked");

        Assert.False(Directory.Exists(AssetAbsolutePath("Linked")));
        Assert.True(File.Exists(target["package.json"]));
    }
}
