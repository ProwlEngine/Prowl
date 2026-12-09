// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

public class FolderSwapTests : EditorTestHarness
{
    // Decides whether a package update needs a scan suspend: delete a folder, scan, bring it back with the same metas.
    [Fact]
    public void FolderDeletedAndRecreatedWithSameMetas_KeepsGuidsAndResolves()
    {
        string folder = AssetAbsolutePath("Pkg");
        TestImages.WriteSolidPng(AssetAbsolutePath("Pkg/T.png"), 8, 20, 40, 60);
        Guid guid = Assets.ImportFile("Pkg/T.png");
        Texture2D held = AssetDatabase.Load<Texture2D>(guid)!;
        string backup = Path.Combine(Project.TempPath, "PkgBackup");
        Directory.CreateDirectory(Project.TempPath);
        Directory.Move(folder, backup);

        Assets.Reconcile("Pkg");
        Assert.True(held.IsMissing);

        Directory.Move(backup, folder);
        Assets.Reconcile("Pkg");

        Assert.Equal(guid, Assets.PathToGuid("Pkg/T.png"));
        Assert.Same(held, AssetDatabase.Load<Texture2D>(guid));
        Assert.False(held.IsMissing);
    }
}
