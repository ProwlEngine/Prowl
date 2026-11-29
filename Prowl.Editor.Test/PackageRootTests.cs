// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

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

    // Asset paths go through Project.GetAbsolutePath, which knows where each package's folder is: a join onto
    // AssetsPath would miss every package outside Assets.
    [Fact]
    public void NoEditorCodeJoinsAnAssetPathOntoAssetsPath()
    {
        string editor = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile())!)!, "Prowl.Editor");
        var join = new Regex(@"Path\.Combine\(\s*[\w.!]*\bAssetsPath\s*,");
        List<string> found = [.. Directory.EnumerateFiles(editor, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => !f.EndsWith(Path.Combine("Projects", "Project.cs"), StringComparison.Ordinal))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (f, line, i)))
            .Where(x => join.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(editor, x.f)}:{x.i + 1}: {x.line.Trim()}")];
        Assert.Empty(found);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static string Full(string path) => Path.GetFullPath(path);
}
