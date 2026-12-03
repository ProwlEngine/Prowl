// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Prowl.Editor.Projects;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Package folders in the project's own Packages folder, outside Assets: to the asset database, scripts and every path
/// the editor joins, they are Packages/&lt;name&gt;/… just as one kept in Assets/Packages is.
/// </summary>
public sealed class PackageRootTests : EditorTestHarness
{
    private string OutsidePackage(string name, params (string Path, string Text)[] files)
    {
        string folder = Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), $$"""{ "name": "{{name}}" }""");
        foreach ((string path, string text) in files)
        {
            string file = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, text);
        }
        return folder;
    }

    [Fact]
    public void AFolderInThePackagesFolderIsScannedAsPackagesName_WithItsMetaBesideIt()
    {
        string folder = OutsidePackage("com.me.pkg", ("Data/a.txt", "a"));
        Assets.Refresh();

        Assert.NotNull(Assets.GetEntry("Packages/com.me.pkg/Data/a.txt"));
        Assert.True(File.Exists(folder + ".meta"));
        Assert.True(File.Exists(Path.Combine(folder, "Data.meta")));
        Assert.True(Project.PackageFolders.IsOutside("com.me.pkg"));
        Assert.Contains(Project.AssetRoots(), r => r.AssetPath == "Packages/com.me.pkg");
        // manifest.json and the like, beside the packages, are no assets.
        File.WriteAllText(Path.Combine(Project.PackagesPath, "notes.txt"), "not a package");
        Assets.Refresh();
        Assert.Null(Assets.GetEntry("notes.txt"));
        Assert.Null(Assets.GetEntry("Packages/notes.txt"));
    }

    [Fact]
    public void PathsJoinAndSplitTheSameWayForBothPlaces()
    {
        string outside = OutsidePackage("com.me.out");
        Directory.CreateDirectory(Path.Combine(Project.AssetPackagesPath, "com.me.in"));
        Project.PackageFolders.Refresh();

        Assert.Equal(Path.Combine(outside, "x.cs"), Full(Project.GetAbsolutePath("Packages/com.me.out/x.cs")));
        Assert.Equal(outside + ".meta", Full(Project.GetAbsolutePath("Packages/com.me.out.meta")));
        Assert.Equal(Path.Combine(Project.AssetPackagesPath, "com.me.in", "x.cs"), Full(Project.GetAbsolutePath("Packages/com.me.in/x.cs")));
        Assert.Equal(Path.Combine(Project.AssetsPath, "Scripts", "x.cs"), Full(Project.GetAbsolutePath("Scripts/x.cs")));

        Assert.Equal("Packages/com.me.out/x.cs", Project.GetAssetPath(Path.Combine(outside, "x.cs")));
        Assert.Equal("Packages/com.me.in/x.cs", Project.GetAssetPath(Path.Combine(Project.AssetPackagesPath, "com.me.in", "x.cs")));
        Assert.Equal("", Project.GetAssetPath(Project.AssetsPath));
        Assert.Null(Project.GetAssetPath(Path.Combine(Project.PackagesPath, "manifest.json")));
        Assert.Null(Project.GetAssetPath(Path.Combine(Project.RootPath, "ProjectSettings", "x.json")));
        Assert.True(Project.IsAssetFile(Path.Combine(outside, "x.cs")));
        Assert.False(Project.IsAssetFile(Project.ProwlFilePath));
    }

    [Fact]
    public void ScriptsAndAsmdefsInAPackageOutsideAssetsAreFound()
    {
        OutsidePackage("com.me.pkg", ("Runtime/Thing.cs", "public class Thing {}"), ("Runtime/Me.Pkg.asmdef", """{ "name": "Me.Pkg" }"""));
        Project.PackageFolders.Refresh();

        Assert.Contains(Project.EnumerateAssetFiles("*.cs"), f => f.EndsWith("Thing.cs", StringComparison.Ordinal));
        List<Projects.Scripting.AsmDefFile> asmdefs = Projects.Scripting.AssemblyDefinitionDatabase.LoadAll(Project);
        Assert.Contains(asmdefs, a => a.Name == "Me.Pkg");
        string script = Path.Combine(Project.PackagesPath, "com.me.pkg", "Runtime", "Thing.cs");
        Assert.Equal("Me.Pkg", Projects.Scripting.AssemblyDefinitionDatabase.FindOwner(script, asmdefs)?.Name);
    }

    [Fact]
    public void TheWatcherSeesAPackagesFilesOutsideAssets_AndAMoveBetweenThePlacesIsNoDeletion()
    {
        string folder = OutsidePackage("com.me.pkg", ("a.txt", "a"));
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("Packages/com.me.pkg/a.txt");
        Assert.NotEqual(Guid.Empty, guid);

        // A file added outside Assets is imported from its event.
        string added = Path.Combine(folder, "b.txt");
        File.WriteAllText(added, "b");
        Assets.Watcher!.QueueEvent(FileEventType.Created, added);
        Assets.ProcessFileChanges(force: true);
        Assert.NotNull(Assets.GetEntry("Packages/com.me.pkg/b.txt"));

        // Moved into Assets/Packages: the old place says its files went, but they are still the same asset paths.
        string moved = Path.Combine(Project.AssetPackagesPath, "com.me.pkg");
        Directory.CreateDirectory(Project.AssetPackagesPath);
        Directory.Move(folder, moved);
        File.Move(folder + ".meta", moved + ".meta");
        Assets.Watcher.QueueEvent(FileEventType.Deleted, folder);
        Assets.Watcher.QueueEvent(FileEventType.Deleted, Path.Combine(folder, "a.txt"));
        Assets.Watcher.QueueEvent(FileEventType.Created, moved);
        Assets.ProcessFileChanges(force: true);

        Assert.False(Project.PackageFolders.IsOutside("com.me.pkg"));
        Assert.Equal(guid, Assets.PathToGuid("Packages/com.me.pkg/a.txt"));
        Assert.Equal(Path.Combine(moved, "a.txt"), Full(Project.GetAbsolutePath("Packages/com.me.pkg/a.txt")));

        // What changes beside the packages, manifest.json say, is no asset and is let be.
        string manifest = Path.Combine(Project.PackagesPath, "manifest.json");
        File.WriteAllText(manifest, """{ "dependencies": {} }""");
        Assets.Watcher.QueueEvent(FileEventType.Modified, manifest);
        Assets.ProcessFileChanges(force: true);
        Assert.Null(Assets.GetEntry("manifest.json"));
    }

    [Fact]
    public void APackageFolderAppearingOutsideAssetsIsScanned()
    {
        // Copied in by hand, or by a pull: one event for the folder, none for what's in it.
        string folder = OutsidePackage("com.me.pulled", ("a.txt", "a"));
        Assets.Watcher!.QueueEvent(FileEventType.Created, folder);
        Assets.ProcessFileChanges(force: true);

        Assert.NotNull(Assets.GetEntry("Packages/com.me.pulled/a.txt"));
        Assert.Contains(Assets.GetSubFolders("Packages"), f => f.Name == "com.me.pulled");
    }

    [Fact]
    public void RenamingAPackageFolderOutsideAssetsKeepsItThere_AndAssetsMoveInAndOut()
    {
        OutsidePackage("com.me.pkg", ("a.txt", "a"));
        File.WriteAllText(Path.Combine(Project.AssetsPath, "b.txt"), "b");
        Assets.Refresh();
        Guid a = Assets.PathToGuid("Packages/com.me.pkg/a.txt");
        Guid b = Assets.PathToGuid("b.txt");

        Assert.True(Assets.MoveFolder("Packages/com.me.pkg", "Packages/com.me.renamed"));
        Assert.True(File.Exists(Path.Combine(Project.PackagesPath, "com.me.renamed", "a.txt")));
        Assert.True(File.Exists(Path.Combine(Project.PackagesPath, "com.me.renamed.meta")));
        Assert.False(Directory.Exists(Path.Combine(Project.AssetPackagesPath, "com.me.renamed")));
        Assert.Equal(a, Assets.PathToGuid("Packages/com.me.renamed/a.txt"));

        // A file moved from Assets into the package lands outside Assets, and back.
        Assert.True(Assets.MoveAsset("b.txt", "Packages/com.me.renamed/b.txt"));
        Assert.True(File.Exists(Path.Combine(Project.PackagesPath, "com.me.renamed", "b.txt")));
        Assert.Equal(b, Assets.PathToGuid("Packages/com.me.renamed/b.txt"));
        Assert.True(Assets.MoveAsset("Packages/com.me.renamed/b.txt", "b.txt"));
        Assert.True(File.Exists(Path.Combine(Project.AssetsPath, "b.txt")));
        Assert.Equal(b, Assets.PathToGuid("b.txt"));
    }

    [Fact]
    public void AGitCloneInAPackageFolderIsLeftToGit()
    {
        string folder = OutsidePackage("com.me.cloned", ("a.txt", "a"));
        Assets.Refresh();
        string[] git = [Path.Combine(folder, ".git", "HEAD"), Path.Combine(folder, ".git", "objects", "ab", "cdef0123"), Path.Combine(folder, ".git", "index.lock")];
        foreach (string file in git)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "git's");
        }

        // What a fetch or a commit does in there, file by file.
        foreach (string file in git) Assets.Watcher!.QueueEvent(FileEventType.Created, file);
        Assets.Watcher!.QueueEvent(FileEventType.Renamed, Path.Combine(folder, ".git", "index"), Path.Combine(folder, ".git", "index.lock"));
        Assets.ProcessFileChanges(force: true);
        Assets.Refresh();

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(folder, ".git"), "*.meta", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(folder, ".git.meta")));
        Assert.Null(Assets.GetEntry("Packages/com.me.cloned/.git/HEAD"));
        Assert.Null(Project.GetAssetPath(git[1]));
        Assert.DoesNotContain(Project.EnumerateAssetFiles(), f => f.Contains(Path.DirectorySeparatorChar + ".git" + Path.DirectorySeparatorChar));
        Assert.NotNull(Assets.GetEntry("Packages/com.me.cloned/a.txt"));
    }

    [Fact]
    public void AHiddenFileRenamedToAVisibleOneIsAnAsset_AsAnEditorSavingThroughATempFileDoes()
    {
        string temp = Path.Combine(Project.AssetsPath, ".a.txt~tmp");
        string saved = Path.Combine(Project.AssetsPath, "a.txt");
        File.WriteAllText(temp, "a");
        Assets.Watcher!.QueueEvent(FileEventType.Created, temp);
        File.Move(temp, saved);
        Assets.Watcher.QueueEvent(FileEventType.Renamed, saved, temp);
        Assets.ProcessFileChanges(force: true);

        Assert.NotNull(Assets.GetEntry("a.txt"));
        Assert.False(File.Exists(temp + ".meta"));
    }

    [Fact]
    public void AFolderBesideTheManifestWithoutAPackageJsonIsNoPackage()
    {
        // Exported .prowlpackage files kept in a folder of their own, say.
        string exports = Path.Combine(Project.PackagesPath, "Exports");
        Directory.CreateDirectory(exports);
        File.WriteAllText(Path.Combine(exports, "Level.prowlpackage"), "zip");
        Assets.Watcher!.QueueEvent(FileEventType.Created, exports);
        Assets.Watcher.QueueEvent(FileEventType.Created, Path.Combine(exports, "Level.prowlpackage"));
        Assets.ProcessFileChanges(force: true);
        Assets.Refresh();

        Assert.False(Project.PackageFolders.IsOutside("Exports"));
        Assert.Null(Project.GetAssetPath(Path.Combine(exports, "Level.prowlpackage")));
        Assert.Null(Assets.GetEntry("Packages/Exports/Level.prowlpackage"));
        Assert.False(File.Exists(Path.Combine(exports, "Level.prowlpackage.meta")));
        Assert.False(File.Exists(exports + ".meta"));
        Assert.DoesNotContain(Project.AssetRoots(), r => r.AssetPath == "Packages/Exports");
    }

    [Fact]
    public void AFolderBecomesAPackageWhenItsPackageJsonArrives_AsInAClone()
    {
        // The clone makes the folder and some files first; the package.json comes in a later batch.
        string folder = Path.Combine(Project.PackagesPath, "com.me.later");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "early.txt"), "early");
        Assets.Watcher!.QueueEvent(FileEventType.Created, folder);
        Assets.Watcher.QueueEvent(FileEventType.Created, Path.Combine(folder, "early.txt"));
        Assets.ProcessFileChanges(force: true);
        Assert.Null(Assets.GetEntry("Packages/com.me.later/early.txt"));

        File.WriteAllText(Path.Combine(folder, "package.json"), """{ "name": "com.me.later" }""");
        Assets.Watcher.QueueEvent(FileEventType.Created, Path.Combine(folder, "package.json"));
        Assets.ProcessFileChanges(force: true);

        Assert.True(Project.PackageFolders.IsOutside("com.me.later"));
        Assert.NotNull(Assets.GetEntry("Packages/com.me.later/early.txt"));
    }

    // Asset paths go through Project.GetAbsolutePath, which knows where each package's folder is: a join onto
    // AssetsPath, or a copy of it by another name (destAssetsPath), would miss every package outside Assets.
    [Fact]
    public void NoEditorCodeJoinsAnAssetPathOntoAssetsPath()
    {
        string editor = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile())!)!, "Prowl.Editor");
        var join = new Regex(@"Path\.(?:Combine|Join)\(\s*[\w.!]*AssetsPath\s*,");
        Assert.Matches(join, "Path.Combine(destAssetsPath, assetPath)");
        Assert.Matches(join, "Path.Join(Project.Current!.AssetsPath, path)");
        Assert.DoesNotMatch(join, "Path.Combine(project.AssetPackagesPath, name)");
        List<string> found = [.. Directory.EnumerateFiles(editor, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => !f.EndsWith(Path.Combine("Projects", "Project.cs"), StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, line, i)))
            .Where(x => join.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(editor, x.f)}:{x.i + 1}: {x.line.Trim()}")];
        Assert.Empty(found);
    }

    [Fact]
    public void AFolderDroppedOnThePackagesIsNotGivenTheNameOfOneOutsideAssets()
    {
        // In Assets/Packages it would be that package, and the one outside would drop out of the project.
        OutsidePackage("com.me.pkg");
        Project.PackageFolders.Refresh();
        string external = Path.Combine(Path.GetTempPath(), "ProwlDropTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(external, "com.me.pkg"));
        File.WriteAllText(Path.Combine(external, "com.me.pkg", "a.txt"), "a");
        try
        {
            ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([Path.Combine(external, "com.me.pkg")], Project.AssetsPath, "Packages", Project);

            string folder = Assert.Single(plan.Directories);
            Assert.Equal(Full(Project.AssetPackagesPath), Full(Path.GetDirectoryName(folder)!));
            Assert.NotEqual("com.me.pkg", Path.GetFileName(folder));
        }
        finally { Directory.Delete(external, true); }
    }

    [Fact]
    public void AFolderNamedPackagesDroppedOnAssetsHasNoFolderNamedAsOneOutsideAssets()
    {
        // It becomes Assets/Packages, so each folder in it is a package that would hide the one outside of its name.
        OutsidePackage("com.me.pkg");
        Project.PackageFolders.Refresh();
        string external = Path.Combine(Path.GetTempPath(), "ProwlDropTest", Guid.NewGuid().ToString("N"));
        foreach (string folder in new[] { "com.me.pkg", "com.me.pkg (1)", "com.me.mine" })
            Directory.CreateDirectory(Path.Combine(external, "Packages", folder, "Data"));
        try
        {
            ExternalAssetDrop.CopyPlan plan = ExternalAssetDrop.PlanCopy([Path.Combine(external, "Packages")], Project.AssetsPath, "", Project);

            string inside = Full(Project.AssetPackagesPath);
            List<string> packages = [.. plan.Directories.Where(d => Full(Path.GetDirectoryName(d)!) == inside).Select(d => Path.GetFileName(d))];
            Assert.Equal(["com.me.mine", "com.me.pkg (1)", "com.me.pkg (2)"], packages.Order(StringComparer.Ordinal));
            Assert.Contains(plan.Directories, d => Full(d) == Path.Combine(inside, "com.me.pkg (2)", "Data"));
            // Deeper down, names are kept.
            Assert.Contains(plan.Directories, d => Full(d) == Path.Combine(inside, "com.me.mine", "Data"));
        }
        finally { Directory.Delete(external, true); }
    }

    private static ZipArchive Archive(params string[] entries)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (string entry in entries)
                using (var writer = new StreamWriter(zip.CreateEntry(entry).Open()))
                    writer.Write(entry);
        stream.Position = 0;
        return new ZipArchive(stream, ZipArchiveMode.Read);
    }

    [Fact]
    public void AProwlPackagesFilesGoWhereTheirPackageIs_AndNowhereForOneTheProjectLacks()
    {
        string outside = OutsidePackage("com.me.out");
        Directory.CreateDirectory(Path.Combine(Project.AssetPackagesPath, "com.me.in"));
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"),
            """{ "dependencies": { "com.acme.listed": "https://github.com/acme/listed.git" } }""");
        using ZipArchive archive = Archive(
            "Assets/Packages/com.me.out/a.mat", "Assets/Packages/com.me.in/a.mat",
            "Assets/Packages/com.me.whole/package.json", "Assets/Packages/com.me.whole/a.mat",
            "Assets/Packages/com.acme.listed/package.json", "Assets/Packages/com.acme.listed/a.mat",
            "Assets/Packages/com.me.gone/a.mat", "Assets/Textures/a.png");
        var targets = new ProwlPackage.ImportTargets(Project, archive);

        Assert.Equal(Path.Combine(outside, "a.mat"), Full(targets.FileOf("Packages/com.me.out/a.mat")!));
        Assert.Equal(Path.Combine(Project.AssetPackagesPath, "com.me.in", "a.mat"), Full(targets.FileOf("Packages/com.me.in/a.mat")!));
        Assert.Equal(Path.Combine(Project.AssetsPath, "Textures", "a.png"), Full(targets.FileOf("Textures/a.png")!));
        // Carried whole, package.json and all: a package of the project's own, beside the others.
        Assert.Equal(Path.Combine(Project.PackagesPath, "com.me.whole", "a.mat"), Full(targets.FileOf("Packages/com.me.whole/a.mat")!));
        // Listed but not restored yet, or not in the project at all: nowhere, so no copy hides the package once it's there.
        Assert.Null(targets.FileOf("Packages/com.acme.listed/a.mat"));
        Assert.Null(targets.FileOf("Packages/com.me.gone/a.mat"));

        // Written into the package's own folder, not a new one in Assets/Packages that would hide it.
        Assert.True(ProwlPackage.ExtractAsset(archive, new PackageAssetEntry { Path = "Packages/com.me.out/a.mat" }, targets));
        Assert.Equal("Assets/Packages/com.me.out/a.mat", File.ReadAllText(Path.Combine(outside, "a.mat")));
        Assert.False(Directory.Exists(Path.Combine(Project.AssetPackagesPath, "com.me.out")));
        Assert.False(ProwlPackage.ExtractAsset(archive, new PackageAssetEntry { Path = "Packages/com.me.gone/a.mat" }, targets));
        Assert.False(Directory.Exists(Path.Combine(Project.AssetPackagesPath, "com.me.gone")));
    }

    [Fact]
    public void AnAssetTheProjectHasMovedIsReplacedWhereItIs_NotAddedAgainBesideIt()
    {
        // Exported from Original/, moved to Moved/ here since: a second file with its GUID would clash with it.
        string moved = Path.Combine(Project.AssetsPath, "Moved", "a.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllText(moved, "old");
        Assets.Refresh();
        Guid guid = Assets.GetEntry("Moved/a.txt")!.Guid;
        using ZipArchive archive = Archive("Assets/Original/a.txt", "Assets/Original/b.txt");
        var asset = new PackageAssetEntry { Path = "Original/a.txt", Guid = guid.ToString(), FileSize = "Assets/Original/a.txt".Length };
        var fresh = new PackageAssetEntry { Path = "Original/b.txt", Guid = Guid.NewGuid().ToString(), FileSize = "Assets/Original/b.txt".Length };
        var targets = new ProwlPackage.ImportTargets(Project, archive);

        Assert.Equal(ImportAction.Replace, ProwlPackage.DetermineAction(archive, asset, targets));
        Assert.Equal(ImportAction.Add, ProwlPackage.DetermineAction(archive, fresh, targets));

        Assert.True(ProwlPackage.ExtractAsset(archive, asset, targets));
        Assert.Equal("Assets/Original/a.txt", File.ReadAllText(moved));
        Assert.False(File.Exists(Path.Combine(Project.AssetsPath, "Original", "a.txt")));
        Assert.Equal(ImportAction.Skip, ProwlPackage.DetermineAction(archive, asset, targets));

        Assert.True(ProwlPackage.ExtractAsset(archive, fresh, targets));
        Assert.True(File.Exists(Path.Combine(Project.AssetsPath, "Original", "b.txt")));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static string Full(string path) => Path.GetFullPath(path);
}
