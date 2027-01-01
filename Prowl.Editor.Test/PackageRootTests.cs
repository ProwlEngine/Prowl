// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects;

using Xunit;

namespace Prowl.Editor.Test;

public class PackageRootTests : EditorTestHarness
{
    private string MakePackage(string name, params string[] files)
    {
        string folder = Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), "{}");
        foreach (string file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), "text");
        }
        return folder;
    }

    [Fact]
    public void PackageFiles_ImportUnderThePackagesPrefix()
    {
        MakePackage("com.studio.tool", "Data/a.txt");
        Assets.Refresh();

        Assert.NotEqual(Guid.Empty, Assets.PathToGuid("Packages:/com.studio.tool/Data/a.txt"));
        Assert.Equal("Packages:/com.studio.tool/Data/a.txt", Project.GetAssetPath(Path.Combine(Project.PackagesPath, "com.studio.tool", "Data", "a.txt")));
    }

    [Fact]
    public void PackageNamedLikeAMetaFile_ResolvesToItself()
    {
        string folder = MakePackage("tool.meta", "a.txt");
        Directory.CreateDirectory(Path.Combine(Project.PackagesPath, "tool"));
        File.WriteAllText(Path.Combine(Project.PackagesPath, "tool", "package.json"), "{}");

        Assets.Refresh();

        Assert.NotEqual(Guid.Empty, Assets.PathToGuid("Packages:/tool.meta/a.txt"));
        Assert.Equal(folder, Project.GetAbsolutePath("Packages:/tool.meta"));
        Assert.True(File.Exists(Path.Combine(folder, "package.json")));
    }

    [Fact]
    public void ExportedPackagesAndOtherFolders_AreNotAssets()
    {
        File.WriteAllText(Path.Combine(Project.PackagesPath, "Game.prowlpackage"), "zip");
        Directory.CreateDirectory(Path.Combine(Project.PackagesPath, "notapackage"));
        File.WriteAllText(Path.Combine(Project.PackagesPath, "notapackage", "a.txt"), "text");

        Assets.Refresh();

        Assert.Equal(Guid.Empty, Assets.PathToGuid("Packages:/notapackage/a.txt"));
        Assert.Equal(Guid.Empty, Assets.PathToGuid("Packages:/Game.prowlpackage"));
        Assert.False(File.Exists(Path.Combine(Project.PackagesPath, "notapackage", "a.txt.meta")));
    }
}
