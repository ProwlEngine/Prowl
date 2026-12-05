// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Xunit;

namespace Prowl.Editor.Test;

public class ExternalAssetDropTests : IDisposable
{
    private readonly string _root;
    private readonly string _assets;
    private readonly string _external;

    public ExternalAssetDropTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ProwlDropTest", Guid.NewGuid().ToString("N"));
        _assets = Path.Combine(_root, "Assets");
        _external = Path.Combine(_root, "External");
        Directory.CreateDirectory(_assets);
        Directory.CreateDirectory(_external);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string MakeExternalFile(string relative)
    {
        string path = Path.Combine(_external, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public void SingleFile_CopiesIntoDestinationFolder()
    {
        string src = MakeExternalFile("Grass.png");
        Directory.CreateDirectory(Path.Combine(_assets, "Textures"));

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([src], _assets, "Textures");

        (string SourceAbs, string DestAbs, string DestRel) file = Assert.Single(plan.Files);
        Assert.Equal(src, file.SourceAbs);
        Assert.Equal(Path.Combine(_assets, "Textures", "Grass.png"), file.DestAbs);
        Assert.Equal("Textures/Grass.png", file.DestRel);
        Assert.Empty(plan.Directories);
    }

    [Fact]
    public void JunkAndMetaFiles_AreSkipped()
    {
        string[] sources = new[]
        {
            MakeExternalFile("Model.fbx.meta"),
            MakeExternalFile("Thumbs.db"),
            MakeExternalFile("desktop.ini"),
            MakeExternalFile(".hidden"),
        };

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy(sources, _assets, "");

        Assert.Empty(plan.Files);
    }

    [Fact]
    public void ExistingName_GetsUniqueSuffix()
    {
        File.WriteAllText(Path.Combine(_assets, "Grass.png"), "x");
        string src = MakeExternalFile("Grass.png");

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([src], _assets, "");

        Assert.Equal("Grass (1).png", Path.GetFileName(Assert.Single(plan.Files).DestAbs));
    }

    [Fact]
    public void DuplicateNamesInBatch_AreUniquified()
    {
        string a = MakeExternalFile(Path.Combine("A", "Grass.png"));
        string b = MakeExternalFile(Path.Combine("B", "Grass.png"));

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([a, b], _assets, "");

        Assert.Equal(2, plan.Files.Count);
        Assert.Equal("Grass.png", plan.Files[0].DestRel);
        Assert.Equal("Grass (1).png", plan.Files[1].DestRel);
    }

    [Fact]
    public void FolderTree_PreservesStructureAndSkipsJunk()
    {
        MakeExternalFile(Path.Combine("Pack", "Robot.fbx"));
        MakeExternalFile(Path.Combine("Pack", "Robot.fbx.meta"));
        MakeExternalFile(Path.Combine("Pack", "Textures", "Skin.png"));
        Directory.CreateDirectory(Path.Combine(_external, "Pack", ".git"));

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([Path.Combine(_external, "Pack")], _assets, "");

        Assert.Equal(
            [Path.Combine(_assets, "Pack"), Path.Combine(_assets, "Pack", "Textures")],
            plan.Directories);
        Assert.Equal(2, plan.Files.Count);
        Assert.Contains(plan.Files, f => f.DestRel == "Pack/Robot.fbx");
        Assert.Contains(plan.Files, f => f.DestRel == "Pack/Textures/Skin.png");
    }

    [Fact]
    public void ExistingFolderName_UniquifiesTheRootOnly()
    {
        Directory.CreateDirectory(Path.Combine(_assets, "Pack"));
        MakeExternalFile(Path.Combine("Pack", "Robot.fbx"));

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([Path.Combine(_external, "Pack")], _assets, "");

        Assert.Equal(Path.Combine(_assets, "Pack (1)"), Assert.Single(plan.Directories));
        Assert.Equal("Pack (1)/Robot.fbx", Assert.Single(plan.Files).DestRel);
    }

    [Fact]
    public void SourceAlreadyInAssets_IsNotCopied()
    {
        string existing = Path.Combine(_assets, "Old.png");
        File.WriteAllText(existing, "x");

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([existing], _assets, "Sub");

        Assert.Empty(plan.Files);
        Assert.Equal("Old.png", Assert.Single(plan.AlreadyInProject));
    }

    [Fact]
    public void FolderContainingDestination_IsSkipped()
    {
        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([_root], _assets, "");

        Assert.Empty(plan.Files);
        Assert.Empty(plan.Directories);
    }

    [Fact]
    public void EmptyFolder_StillPlansDirectory()
    {
        Directory.CreateDirectory(Path.Combine(_external, "Empty"));

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([Path.Combine(_external, "Empty")], _assets, "");

        Assert.Equal(Path.Combine(_assets, "Empty"), Assert.Single(plan.Directories));
        Assert.Empty(plan.Files);
    }

    [Fact]
    public void JunctionCycle_DoesNotRecurse()
    {
        string pack = Path.Combine(_external, "Cycle");
        Directory.CreateDirectory(pack);
        File.WriteAllText(Path.Combine(pack, "A.png"), "x");

        string loop = Path.Combine(pack, "loop");
        if (OperatingSystem.IsWindows())
        {
            // mklink /J works unelevated; skip silently where it can't (the guard is attribute-based either way)
            var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                $"/c mklink /J \"{loop}\" \"{pack}\"")
            { CreateNoWindow = true, UseShellExecute = false });
            mklink!.WaitForExit();
        }
        else
        {
            Directory.CreateSymbolicLink(loop, pack);
        }
        if (!Directory.Exists(loop)) return;

        ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([pack], _assets, "");

        Assert.Equal(Path.Combine(_assets, "Cycle"), Assert.Single(plan.Directories));
        Assert.Single(plan.Files);
    }
}
