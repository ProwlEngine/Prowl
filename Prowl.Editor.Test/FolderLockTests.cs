// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

public class FolderLockTests : EditorTestHarness
{
    [Fact]
    public void LockedFolder_RefusesASave_AndUnlockedAcceptsIt()
    {
        var material = new Material();
        Assets.CreateAsset(material, "Pkg/M.mat");
        string folder = AssetAbsolutePath("Pkg");

        FolderLock.Write(folder, true, "Installed package.");
        material.SetFloat("_Value", 5f);
        Assert.False(Assets.CanSave(material.AssetID));
        Assert.False(Assets.SaveAsset(material));
        Assert.False(File.ReadAllText(AssetAbsolutePath("Pkg/M.mat")).Contains("_Value"));

        FolderLock.Clear(folder);
        Assert.True(Assets.CanSave(material.AssetID));
        Assert.True(Assets.SaveAsset(material));
        Assert.Contains("_Value", File.ReadAllText(AssetAbsolutePath("Pkg/M.mat")));
    }

    [Fact]
    public void LockedFolder_RefusesCreateMoveAndDelete()
    {
        Assets.CreateAsset(new Material(), "Pkg/M.mat");
        Assets.CreateAsset(new Material(), "Free.mat");
        FolderLock.Write(AssetAbsolutePath("Pkg"), true, "Locked.");

        Assets.CreateAsset(new Material(), "Pkg/New.mat");
        Assert.False(File.Exists(AssetAbsolutePath("Pkg/New.mat")));
        Assert.False(Assets.MoveAsset("Free.mat", "Pkg/Free.mat"));
        Assert.False(Assets.MoveAsset("Pkg/M.mat", "Out.mat"));
        Assets.DeleteAssetFolder("Pkg");
        Assert.True(File.Exists(AssetAbsolutePath("Pkg/M.mat")));
    }
}
