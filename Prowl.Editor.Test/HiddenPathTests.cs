// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects;

using Xunit;

namespace Prowl.Editor.Test;

public class HiddenPathTests : EditorTestHarness
{
    [Fact]
    public void GitStyleFolder_CreatesNoAssetsOrMetaFiles()
    {
        string objects = AssetAbsolutePath(".git/objects/ab");
        Directory.CreateDirectory(objects);
        File.WriteAllText(Path.Combine(objects, "cdef0123"), "blob");
        File.WriteAllText(AssetAbsolutePath(".git/HEAD"), "ref");

        Assets.Refresh();

        Assert.Empty(Directory.EnumerateFiles(AssetAbsolutePath(".git"), "*.meta", SearchOption.AllDirectories));
        Assert.False(File.Exists(AssetAbsolutePath(".git.meta")));
    }

    [Theory]
    [InlineData(".git/HEAD", true)]
    [InlineData("Pkg/.hidden/a.png", true)]
    [InlineData("Pkg/a.png", false)]
    public void IsHidden_ChecksEverySegment(string path, bool expected) => Assert.Equal(expected, Project.IsHidden(path));
}
