// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.


using Prowl.Echo;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.Importers;
using Prowl.Editor.Navigation;
using Prowl.Editor.Thumbnails;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>A component that names a scene lazily, for soft dependency tests.</summary>
public sealed class AssetRefComponent : Component
{
    public AssetRef<SceneAsset> Ref;
}

/// <summary>A component that holds a material in a plain field, for hard dependency tests.</summary>
public sealed class MaterialHolder : Component
{
    public Material? Material;
}

/// <summary>An importer that always throws, to test that one bad asset can't abort a whole scan/import batch.</summary>
[ImporterFor(".throwtest")]
public sealed class ThrowingTestImporter : AssetImporter
{
    public override int Version => 1;
    public override EchoObject? DefaultSettings() => throw new InvalidOperationException("Simulated importer failure.");
    public override bool Import(ImportContext ctx) => throw new InvalidOperationException("Simulated importer failure.");
}

/// <summary>An importer that uses a .meta and produces nothing, for tests of when files get one.</summary>
[ImporterFor(".metatest")]
public sealed class MetaTestImporter : AssetImporter
{
    public override int Version => 1;
    public override bool Import(ImportContext ctx) => true;
}

/// <summary>An importer with a version other than <see cref="DefaultImporter"/>'s that counts its imports, for tests of when files are reimported.</summary>
[ImporterFor(".versiontest")]
public sealed class VersionTestImporter : AssetImporter
{
    /// <summary>The importer's version.</summary>
    public const int CurrentVersion = 7;

    /// <summary>How many files this importer has imported since a test last reset it.</summary>
    public static int ImportCount;

    /// <inheritdoc/>
    public override int Version => CurrentVersion;

    /// <inheritdoc/>
    public override bool Import(ImportContext ctx)
    {
        ImportCount++;
        return true;
    }
}

/// <summary>
/// The editor asset database: create/import/resolve, GUID stability across re-open, move/delete/rename, queries,
/// dependency tracking, and what the new model promises about identity: one object per GUID that reimports, saves,
/// deletes and renames all act on in place.
/// </summary>
public class AssetDatabaseTests : EditorTestHarness
{
    private Guid CreateScene(string path) => CreateSceneAsset(new Scene(SceneMode.Edit), path);

    private Material CreateMaterial(string path, float value = 1f)
    {
        var material = new Material();
        material.SetFloat("_Value", value);
        Assets.CreateAsset(material, path);
        return material;
    }

    private void WriteMaterialFile(string path, float value)
    {
        var material = new Material();
        material.SetFloat("_Value", value);
        File.WriteAllText(AssetAbsolutePath(path), Serializer.Serialize(typeof(object), material).WriteToString());
    }

    #region Create / Import / Resolve

    [Fact]
    public void CreateAsset_MakesTheCallersObjectTheAsset()
    {
        Material material = CreateMaterial("M.mat");

        Assert.NotEqual(Guid.Empty, material.AssetID);
        Assert.Equal("M.mat", material.AssetPath);
        Assert.Same(material, AssetDatabase.Get(material.AssetID));
        Assert.True(material.IsLoaded);
    }

    [Fact]
    public void CreateAsset_OverAnotherKeepsItsGuid()
    {
        Guid first = CreateMaterial("M.mat", 1f).AssetID;
        Material second = CreateMaterial("M.mat", 2f);

        Assert.Equal(first, second.AssetID);
        Assert.Same(second, AssetDatabase.Get(first));
        Assert.Equal(first, MetaFile.Read(AssetAbsolutePath("M.mat.meta")).Guid);
        Assert.Single(Assets.GetAllEntries(), e => e.Path == "M.mat");
    }

    private void SwapFiles(string a, string b)
    {
        foreach (string suffix in (string[])["", ".meta"])
        {
            string fileA = AssetAbsolutePath(a + suffix), fileB = AssetAbsolutePath(b + suffix), temp = Path.Combine(Project.RootPath, "swap");
            File.Move(fileA, temp);
            File.Move(fileB, fileA);
            File.Move(temp, fileB);
        }
    }

    [Fact]
    public void Refresh_FilesSwappedOutsideTheEditorKeepTheirGuids()
    {
        Guid a = CreateMaterial("A.mat", 1f).AssetID, b = CreateMaterial("B.mat", 2f).AssetID;
        SwapFiles("A.mat", "B.mat");

        Assets.Refresh();

        Assert.Equal(b, Assets.PathToGuid("A.mat"));
        Assert.Equal(a, Assets.PathToGuid("B.mat"));
        Assert.Equal("A.mat", Assets.GuidToPath(b));
        Assert.Equal("B.mat", Assets.GuidToPath(a));
        Assert.Equal(1f, Load<Material>(a)!.GetFloat("_Value"));
        Assert.Equal(2f, Load<Material>(b)!.GetFloat("_Value"));
    }

    [Fact]
    public void Refresh_AFileMovedOutsideTheEditorMovesItsLoadedAsset()
    {
        Material material = CreateMaterial("Old.mat");
        foreach (string suffix in (string[])["", ".meta"])
            File.Move(AssetAbsolutePath("Old.mat" + suffix), AssetAbsolutePath("New.mat" + suffix));
        Assets.Refresh();

        Assert.Equal("New.mat", material.AssetPath);
        Assert.Equal("New", material.Name);
    }

    [Fact]
    public void MoveAsset_ReplacesAMetaLeftBehindAtTheNewPath()
    {
        Guid guid = CreateMaterial("M.mat").AssetID;
        File.WriteAllText(AssetAbsolutePath("N.mat.meta"), "left behind");

        Assert.True(Assets.MoveAsset("M.mat", "N.mat"));
        Assert.Equal(guid, MetaFile.Read(AssetAbsolutePath("N.mat.meta")).Guid);
    }

    [Fact]
    public void Watcher_JoinsRenamesInARow()
    {
        using var watcher = new AssetWatcher();
        watcher.QueueEvent(FileEventType.Renamed, "b", "a");
        watcher.QueueEvent(FileEventType.Renamed, "c", "b");
        FileEvent joined = Assert.Single(watcher.DrainEvents(force: true));
        Assert.Equal((FileEventType.Renamed, "c", "a"), (joined.Type, joined.Path, joined.OldPath));

        watcher.QueueEvent(FileEventType.Renamed, "b", "a");
        watcher.QueueEvent(FileEventType.Deleted, "b");
        Assert.Contains(watcher.DrainEvents(force: true), e => e.Type == FileEventType.Deleted && e.Path == "a");
    }

    [Fact]
    public void AScene_ImportsAsItsStoredForm()
    {
        Guid g = CreateScene("S.scene");
        Assert.IsType<SceneAsset>(AssetDatabase.Load<Asset>(g));
    }

    [Fact]
    public void CreateScene_IndexedByPath_RoundTrips()
    {
        Guid g = CreateScene("S.scene");
        Assert.Equal(g, Assets.PathToGuid("S.scene"));
        Assert.Equal("S.scene", Assets.GuidToPath(g));
    }

    [Fact]
    public void CreateScene_ShowsInEntryListings()
    {
        CreateScene("S.scene");
        Assert.Contains(Assets.GetAllAssetPaths(), p => p == "S.scene");
        Assert.Contains(Assets.GetAllEntries(), e => e.Path == "S.scene");
    }

    [Fact]
    public void ImportFile_NonExistent_ReturnsEmpty() => Assert.Equal(Guid.Empty, Assets.ImportFile("nope.scene"));

    [Fact]
    public void ImportFile_Existing_ReimportsInPlace_PreservesGuid()
    {
        Guid g = CreateScene("S.scene");
        Guid again = Assets.ImportFile("S.scene");
        Assert.Equal(g, again);
    }

    // Copying an asset together with its .meta (VCS/user duplicate) must yield a distinct GUID for
    // the copy - two files can't share one GUID (or one becomes invisible to the database).
    [Fact]
    public void CopiedAssetWithMeta_GetsDistinctGuid_OnReopen()
    {
        CreateScene("Original.scene");
        File.Copy(AssetAbsolutePath("Original.scene"), AssetAbsolutePath("Copy.scene"));
        File.Copy(AssetAbsolutePath("Original.scene.meta"), AssetAbsolutePath("Copy.scene.meta"));

        ReopenDatabase();

        Guid g1 = Assets.PathToGuid("Original.scene");
        Guid g2 = Assets.PathToGuid("Copy.scene");

        Assert.NotEqual(Guid.Empty, g1);
        Assert.NotEqual(Guid.Empty, g2);
        Assert.NotEqual(g1, g2);
    }

    #endregion

    #region Identity

    [Fact]
    public void Get_EmptyGuid_ReturnsNull() => Assert.Null(AssetDatabase.Get(Guid.Empty));

    [Fact]
    public void Get_UnknownGuid_ReturnsNothingUntyped_AndAMissingAssetTyped()
    {
        Guid unknown = Guid.NewGuid();

        Assert.Null(AssetDatabase.Get(unknown));
        SceneAsset? missing = AssetDatabase.Get<SceneAsset>(unknown);
        Assert.NotNull(missing);
        Assert.True(missing!.IsMissing);
        Assert.Equal(unknown, missing.AssetID);
    }

    [Fact]
    public void Get_ReturnsOneObjectPerGuid_WithoutLoadingIt()
    {
        Guid g = CreateScene("S.scene");
        ReopenDatabase();
        AssetDatabase.ClearForTests();

        Asset? a = AssetDatabase.Get(g);
        Asset? b = AssetDatabase.Get(g);

        Assert.NotNull(a);
        Assert.Same(a, b);
        Assert.Equal(AssetState.Unloaded, a!.State);

        a.Load();
        Assert.True(a.IsLoaded);
        Assert.Same(a, AssetDatabase.Get(g));
    }

    [Fact]
    public void ADatabaseAsset_CannotBeDisposed()
    {
        Material material = CreateMaterial("M.mat");
        Assert.Throws<InvalidOperationException>(material.Dispose);
    }

    [Fact]
    public void AStub_ReadsBackAsTheSameObject()
    {
        Material material = CreateMaterial("M.mat");
        var holder = new GameObject("Holder");
        holder.AddComponent<MaterialHolder>().Material = material;

        EchoObject echo = Serializer.Serialize(typeof(object), holder);
        GameObject copy = Serializer.Deserialize<GameObject>(echo)!;

        Assert.Same(material, copy.GetComponent<MaterialHolder>()!.Material);
    }

    #endregion

    #region Path / Guid Queries

    [Fact]
    public void GuidToPath_Unknown_ReturnsNull() => Assert.Null(Assets.GuidToPath(Guid.NewGuid()));

    [Fact]
    public void PathToGuid_IsCaseInsensitive()
    {
        Guid g = CreateScene("Folder/S.scene");
        Assert.Equal(g, Assets.PathToGuid("folder/s.scene"));
    }

    #endregion

    #region GUID Stability Across Reopen

    [Fact]
    public void Reopen_PicksUpFileAddedOutOfBand()
    {
        File.WriteAllText(AssetAbsolutePath("Extra.scene"),
            Serializer.Serialize(typeof(object), new Scene(SceneMode.Edit)).WriteToString());

        ReopenDatabase();

        Guid g = Assets.PathToGuid("Extra.scene");
        Assert.NotEqual(Guid.Empty, g);
        Assert.NotNull(AssetDatabase.Load<SceneAsset>(g));
    }

    [Fact]
    public void Reopen_DropsFileDeletedOutOfBand()
    {
        Guid g = CreateScene("S.scene");
        File.Delete(AssetAbsolutePath("S.scene"));
        File.Delete(AssetAbsolutePath("S.scene.meta"));

        ReopenDatabase();

        Assert.Equal(Guid.Empty, Assets.PathToGuid("S.scene"));
        Assert.Null(Assets.GetEntry(g));
    }

    [Fact]
    public void DeletingMetaFile_KeepsTheGuid_OnReopen()
    {
        // The asset index still knows the file, so a .meta deleted by mistake comes back with the same GUID.
        Guid original = CreateScene("S.scene");
        File.Delete(AssetAbsolutePath("S.scene.meta"));

        ReopenDatabase();

        Assert.Equal(original, Assets.PathToGuid("S.scene"));
        Assert.Equal(original, MetaFile.Read(AssetAbsolutePath("S.scene.meta")).Guid);
    }

    [Fact]
    public void DeletingMetaFileAndIndex_GivesTheGuidOfItsPath_OnReopen()
    {
        // Losing the .meta where the index doesn't know the file either (e.g. a .meta not committed to version control)
        // gives the file the GUID of its path. One the scan gave a .meta already had it; one created in the editor didn't.
        Guid scanned = CreateScene("S.scene");
        CreateMaterial("M.mat");
        Guid createdGuid = Assets.PathToGuid("M.mat");
        File.Delete(AssetAbsolutePath("S.scene.meta"));
        File.Delete(AssetAbsolutePath("M.mat.meta"));
        File.Delete(Project.MetadataDbPath);

        ReopenDatabase();

        Assert.Equal(MetaFile.PathGuid("S.scene"), scanned);
        Assert.Equal(scanned, Assets.PathToGuid("S.scene"));
        Assert.NotEqual(createdGuid, Assets.PathToGuid("M.mat"));
        Assert.Equal(MetaFile.PathGuid("M.mat"), Assets.PathToGuid("M.mat"));
    }

    #endregion

    #region Scripts Without Meta Files

    [Fact]
    public void Script_IsTrackedWithoutAMeta_UnderAGuidFromItsPath()
    {
        WriteScript("Scripts/Player.cs", "public class Player { }");

        Assets.Refresh();

        Assert.False(File.Exists(AssetAbsolutePath("Scripts/Player.cs.meta")));
        AssetEntry? entry = Assets.GetEntry("Scripts/Player.cs");
        Assert.NotNull(entry);
        Assert.Equal(MetaFile.PathGuid("Scripts/Player.cs"), entry!.Guid);
        Assert.Equal(nameof(ScriptImporter), entry.ImporterType);
    }

    [Fact]
    public void Script_ImportedDirectly_GetsNoMeta()
    {
        WriteScript("Direct.cs", "public class Direct { }");

        Guid guid = Assets.ImportFile("Direct.cs");

        Assert.Equal(MetaFile.PathGuid("Direct.cs"), guid);
        Assert.False(File.Exists(AssetAbsolutePath("Direct.cs.meta")));
    }

    [Fact]
    public void Script_KeepsItsGuid_AcrossReopen_AndWithoutTheMetadataCache()
    {
        WriteScript("Stable.cs", "public class Stable { }");
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("Stable.cs");

        ReopenDatabase();
        Assert.Equal(guid, Assets.PathToGuid("Stable.cs"));

        File.Delete(Project.MetadataDbPath);
        ReopenDatabase();
        Assert.Equal(guid, Assets.PathToGuid("Stable.cs"));
    }

    [Fact]
    public void MovedScript_KeepsItsGuid_AndGetsNoMeta()
    {
        WriteScript("Mover.cs", "public class Mover { }");
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("Mover.cs");

        Assert.True(Assets.MoveAsset("Mover.cs", "Sub/Mover.cs"));
        Assets.Refresh();

        Assert.Equal(guid, Assets.PathToGuid("Sub/Mover.cs"));
        Assert.False(File.Exists(AssetAbsolutePath("Sub/Mover.cs.meta")));
    }

    [Fact]
    public void NewScript_WhereAMovedScriptWas_GetsItsOwnGuid()
    {
        WriteScript("Spot.cs", "public class Spot { }");
        Assets.Refresh();
        Guid moved = Assets.PathToGuid("Spot.cs");
        Assert.True(Assets.MoveAsset("Spot.cs", "Elsewhere.cs"));

        WriteScript("Spot.cs", "public class Spot2 { }");
        Assets.Refresh();

        Guid fresh = Assets.PathToGuid("Spot.cs");
        Assert.NotEqual(Guid.Empty, fresh);
        Assert.NotEqual(moved, fresh);
        Assert.Equal(moved, Assets.PathToGuid("Elsewhere.cs"));
        Assert.False(File.Exists(AssetAbsolutePath("Spot.cs.meta")));
        Assert.False(File.Exists(AssetAbsolutePath("Elsewhere.cs.meta")));
    }

    [Fact]
    public void ScriptRenamedToATypeWithAMeta_KeepsItsGuidInIt()
    {
        WriteScript("Notes.cs", "// notes");
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("Notes.cs");

        Assert.True(Assets.MoveAsset("Notes.cs", "Notes.metatest"));
        Assets.Refresh();

        Assert.Equal(guid, MetaFile.Read(AssetAbsolutePath("Notes.metatest.meta")).Guid);
        Assert.Equal(guid, Assets.PathToGuid("Notes.metatest"));
        Assert.Equal(nameof(MetaTestImporter), Assets.GetEntry("Notes.metatest")!.ImporterType);
    }

    [Fact]
    public void CopiedScript_GetsNoMeta_AndItsOwnGuid()
    {
        WriteScript("Original.cs", "public class Original { }");
        Assets.Refresh();

        Assert.True(Assets.CopyAsset("Original.cs", "Copy.cs"));
        Assets.Refresh();

        Assert.False(File.Exists(AssetAbsolutePath("Copy.cs.meta")));
        Assert.Equal(MetaFile.PathGuid("Copy.cs"), Assets.PathToGuid("Copy.cs"));
        Assert.NotEqual(Assets.PathToGuid("Original.cs"), Assets.PathToGuid("Copy.cs"));
    }

    [Fact]
    public void AMetaThatExists_IsUsed_EvenByAnImporterThatNeedsNone()
    {
        WriteScript("Legacy.cs", "public class Legacy { }");
        MetaFileData meta = MetaFile.CreateNew(nameof(ScriptImporter));
        MetaFile.Write(AssetAbsolutePath("Legacy.cs.meta"), meta);

        Assets.Refresh();

        Assert.Equal(meta.Guid, Assets.PathToGuid("Legacy.cs"));
        Assert.True(File.Exists(AssetAbsolutePath("Legacy.cs.meta")));
    }

    [Fact]
    public void FileWithoutAnImporter_GetsNoMeta()
    {
        File.WriteAllText(AssetAbsolutePath("Readme.txt"), "hello");

        Assets.Refresh();

        Assert.False(File.Exists(AssetAbsolutePath("Readme.txt.meta")));
        Assert.Equal(MetaFile.PathGuid("Readme.txt"), Assets.PathToGuid("Readme.txt"));
        Assert.Equal(nameof(DefaultImporter), Assets.GetEntry("Readme.txt")!.ImporterType);
    }

    [Fact]
    public void FileWithAnImporterThatUsesAMeta_GetsOne()
    {
        File.WriteAllText(AssetAbsolutePath("Data.metatest"), "data");

        Assets.Refresh();

        Assert.Equal(MetaFile.Read(AssetAbsolutePath("Data.metatest.meta")).Guid, Assets.PathToGuid("Data.metatest"));
    }

    [Fact]
    public void Folder_GetsNoMeta()
    {
        Directory.CreateDirectory(AssetAbsolutePath("Plain/Nested"));
        File.WriteAllText(AssetAbsolutePath("Plain/Nested/Data.metatest"), "data");

        Assets.Refresh();

        Assert.False(File.Exists(AssetAbsolutePath("Plain.meta")));
        Assert.False(File.Exists(AssetAbsolutePath("Plain/Nested.meta")));
        Assert.NotEqual(Guid.Empty, Assets.PathToGuid("Plain/Nested/Data.metatest"));
    }

    // A file tracked while no importer claimed its extension moves to the importer a script registers later,
    // and gets a .meta that keeps the GUID it was tracked under.
    [Fact]
    public void FileTrackedWithoutAnImporter_MovesToOneRegisteredLater_KeepingItsGuid()
    {
        File.WriteAllText(AssetAbsolutePath("Late.metatest"), "data");
        Assets.Refresh();
        AssetEntry entry = Assets.GetEntry("Late.metatest")!;
        Guid guid = entry.Guid;
        entry.ImporterType = nameof(DefaultImporter);
        File.Delete(AssetAbsolutePath("Late.metatest.meta"));

        Assets.Refresh();

        Assert.Equal(nameof(MetaTestImporter), entry.ImporterType);
        Assert.Equal(guid, MetaFile.Read(AssetAbsolutePath("Late.metatest.meta")).Guid);
        Assert.Equal(guid, Assets.PathToGuid("Late.metatest"));
    }

    /// <summary>Tracks a file under an importer that is not registered, as a script or package importer is while the editor starts.</summary>
    private AssetEntry TrackUnderUnregisteredImporter(string path)
    {
        File.WriteAllText(AssetAbsolutePath(path), "data");
        Assets.Refresh();
        AssetEntry entry = Assets.GetEntry(path)!;
        entry.ImporterType = "NotYetRegisteredImporter";
        entry.ImporterVersion = 4;

        // A change on disk, so the scan has a reason to import it.
        File.SetLastWriteTimeUtc(AssetAbsolutePath(path), DateTime.UtcNow.AddMinutes(1));
        return entry;
    }

    // A scan can't tell an importer that scripts have yet to register from one that is gone, so it leaves the file be.
    [Fact]
    public void FileWhoseImporterIsNotRegistered_KeepsItWhenScanned()
    {
        AssetEntry entry = TrackUnderUnregisteredImporter("Waiting.awaittest");

        Assets.Refresh();

        Assert.Equal("NotYetRegisteredImporter", entry.ImporterType);
        Assert.Equal(4, entry.ImporterVersion);
        Assert.False(entry.NeedsReimport);
    }

    // A reimport the user asks for decides that the importer is gone, so the file takes its extension's importer.
    [Fact]
    public void FileWhoseImporterIsNotRegistered_TakesItsExtensionsImporterWhenTheUserReimportsIt()
    {
        AssetEntry entry = TrackUnderUnregisteredImporter("Gone.awaittest");

        Assets.ForceReimport(entry.Guid);

        Assert.Equal(nameof(DefaultImporter), entry.ImporterType);
    }

    // A reimport the editor makes by itself, such as after a save or a prefab update, can't tell an importer that
    // scripts have yet to register from one that is gone either, so it leaves the file be.
    [Fact]
    public void FileWhoseImporterIsNotRegistered_KeepsItWhenReimportedOtherwise()
    {
        AssetEntry entry = TrackUnderUnregisteredImporter("Saved.awaittest");

        Assets.Reimport(entry.Guid);

        Assert.Equal("NotYetRegisteredImporter", entry.ImporterType);
        Assert.Equal(4, entry.ImporterVersion);
    }

    /// <summary>Tracks a file under <see cref="VersionTestImporter"/> at the given version, though its extension maps to another importer.</summary>
    private AssetEntry TrackUnderVersionTestImporter(string path, int version)
    {
        File.WriteAllText(AssetAbsolutePath(path), "data");
        Assets.Refresh();
        AssetEntry entry = Assets.GetEntry(path)!;
        entry.ImporterType = nameof(VersionTestImporter);
        entry.ImporterVersion = version;
        VersionTestImporter.ImportCount = 0;
        return entry;
    }

    // An importer that registers as the editor starts, unchanged since the file was imported, gives no reason to
    // import it again, even though the file's extension maps to an importer with another version.
    [Fact]
    public void FileImportedByAnImporterOtherThanItsExtensions_IsNotReimportedWhenNothingChanged()
    {
        AssetEntry entry = TrackUnderVersionTestImporter("Unchanged.awaittest", VersionTestImporter.CurrentVersion);

        Assets.Refresh();

        Assert.Equal(0, VersionTestImporter.ImportCount);
        Assert.Equal(nameof(VersionTestImporter), entry.ImporterType);
    }

    // A code change that bumps the version of the importer a file was imported with imports it again.
    [Fact]
    public void FileImportedByAnImporterOtherThanItsExtensions_IsReimportedWhenItsVersionChanges()
    {
        AssetEntry entry = TrackUnderVersionTestImporter("Bumped.awaittest", VersionTestImporter.CurrentVersion - 1);

        Assets.Refresh();

        Assert.Equal(1, VersionTestImporter.ImportCount);
        Assert.Equal(VersionTestImporter.CurrentVersion, entry.ImporterVersion);
    }

    // Each machine that finds a file without its .meta, such as on a fresh clone, must give it the same GUID.
    [Fact]
    public void FileFoundWithoutTheMetaItsImporterUses_GetsOneWithTheGuidOfItsPath()
    {
        File.WriteAllText(AssetAbsolutePath("Fresh.metatest"), "data");

        Assets.Refresh();

        Assert.Equal(MetaFile.PathGuid("Fresh.metatest"), MetaFile.Read(AssetAbsolutePath("Fresh.metatest.meta")).Guid);
        Assert.Equal(MetaFile.PathGuid("Fresh.metatest"), Assets.PathToGuid("Fresh.metatest"));
    }

    // Covers an importer that starts using a .meta, whose files are tracked without one, as well as a deleted .meta.
    [Fact]
    public void TrackedFileThatLosesItsMeta_GetsOneKeepingItsGuid()
    {
        File.WriteAllText(AssetAbsolutePath("Lost.metatest"), "data");
        MetaFile.Write(AssetAbsolutePath("Lost.metatest.meta"), MetaFile.CreateNew(nameof(MetaTestImporter)));
        Assets.Refresh();
        Guid guid = Assets.PathToGuid("Lost.metatest");
        File.Delete(AssetAbsolutePath("Lost.metatest.meta"));

        Assets.Refresh();

        Assert.Equal(guid, MetaFile.Read(AssetAbsolutePath("Lost.metatest.meta")).Guid);
        Assert.Equal(guid, Assets.PathToGuid("Lost.metatest"));
    }

    // A file copied with its .meta outside the editor shares its GUID; the copy's new one must not depend on the machine.
    [Fact]
    public void FileCopiedWithItsMeta_GetsTheGuidOfItsPath()
    {
        File.WriteAllText(AssetAbsolutePath("Original.metatest"), "data");
        MetaFile.Write(AssetAbsolutePath("Original.metatest.meta"), MetaFile.CreateNew(nameof(MetaTestImporter)));
        Assets.Refresh();
        Guid original = Assets.PathToGuid("Original.metatest");
        File.Copy(AssetAbsolutePath("Original.metatest"), AssetAbsolutePath("Copy.metatest"));
        File.Copy(AssetAbsolutePath("Original.metatest.meta"), AssetAbsolutePath("Copy.metatest.meta"));
        File.SetCreationTimeUtc(AssetAbsolutePath("Copy.metatest"), DateTime.UtcNow.AddMinutes(1));

        Assets.Refresh();

        Assert.Equal(original, Assets.PathToGuid("Original.metatest"));
        Assert.Equal(MetaFile.PathGuid("Copy.metatest"), Assets.PathToGuid("Copy.metatest"));
        Assert.Equal(MetaFile.PathGuid("Copy.metatest"), MetaFile.Read(AssetAbsolutePath("Copy.metatest.meta")).Guid);
    }

    private string WritePackageFile(string package, string pathInPackage, string content)
    {
        string folder = Path.Combine(Project.PackagesPath, package);
        string file = Path.Combine(folder, pathInPackage);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(Path.Combine(folder, "package.json"), "{}");
        File.WriteAllText(file, content);
        return file;
    }

    // Installing a package gives its files StableGuid, so a file it gave none must get the same from the database.
    [Fact]
    public void PackageFileWithoutAnImporter_GetsTheGuidItsPackageWouldGiveIt()
    {
        string file = WritePackageFile("com.acme.notes", "Docs/Readme.txt", "hello");

        Assets.Refresh();

        Assert.False(File.Exists(file + ".meta"));
        Assert.Equal(Packages.PackageFiles.StableGuid("com.acme.notes", "Docs/Readme.txt"), Assets.PathToGuid("Packages:/com.acme.notes/Docs/Readme.txt"));
    }

    // A package installed before the importer for one of its files was registered gave that file no .meta.
    [Fact]
    public void PackageFileGivenNoMetaWhenInstalled_GetsOneWithTheGuidItsPackageWouldGiveIt()
    {
        string file = WritePackageFile("com.acme.data", "Runtime/Data.metatest", "data");

        Assets.Refresh();

        Guid expected = Packages.PackageFiles.StableGuid("com.acme.data", "Runtime/Data.metatest");
        Assert.Equal(expected, MetaFile.Read(file + ".meta").Guid);
        Assert.Equal(expected, Assets.PathToGuid("Packages:/com.acme.data/Runtime/Data.metatest"));
    }

    // Before scripts compile, an importer they register is missing, and its files must not be moved off it.
    [Fact]
    public void FileUnderAnImporterThatIsMissing_KeepsIt()
    {
        File.WriteAllText(AssetAbsolutePath("Kept.metatest"), "data");
        Assets.Refresh();
        AssetEntry entry = Assets.GetEntry("Kept.metatest")!;
        entry.ImporterType = "NotLoadedYetImporter";

        Assets.Refresh();

        Assert.Equal("NotLoadedYetImporter", entry.ImporterType);
    }

    [Fact]
    public void PathGuid_IgnoresCaseAndSlashDirection()
    {
        Assert.Equal(MetaFile.PathGuid("Scripts/Player.cs"), MetaFile.PathGuid("scripts\\PLAYER.cs"));
        Assert.NotEqual(MetaFile.PathGuid("Scripts/Player.cs"), MetaFile.PathGuid("Scripts/Enemy.cs"));
    }

    #endregion

    #region Move / Delete / Save / Reimport

    [Fact]
    public void MoveAsset_PreservesGuid_MovesFileAndMeta()
    {
        Guid g = CreateScene("S.scene");

        bool ok = Assets.MoveAsset("S.scene", "Sub/Moved.scene");

        Assert.True(ok);
        Assert.Equal(g, Assets.PathToGuid("Sub/Moved.scene"));
        Assert.Equal(Guid.Empty, Assets.PathToGuid("S.scene"));
        Assert.False(File.Exists(AssetAbsolutePath("S.scene")));
        Assert.True(File.Exists(AssetAbsolutePath("Sub/Moved.scene")));
        Assert.True(File.Exists(AssetAbsolutePath("Sub/Moved.scene.meta")));
    }

    [Fact]
    public void MoveAsset_KeepsTheObject_AndRenamesIt_EvenUnloaded()
    {
        Guid g = CreateScene("S.scene");
        Asset asset = AssetDatabase.Get(g)!;

        Assert.True(Assets.MoveAsset("S.scene", "Sub/Renamed.scene"));

        Assert.Same(asset, AssetDatabase.Get(g));
        Assert.Equal("Sub/Renamed.scene", asset.AssetPath);
        Assert.Equal("Renamed", asset.Name);
    }

    [Fact]
    public void MoveAsset_ToOccupiedPath_Fails()
    {
        CreateScene("A.scene");
        CreateScene("B.scene");
        Assert.False(Assets.MoveAsset("A.scene", "B.scene"));
    }

    [Fact]
    public void MoveAsset_NonExistent_Fails() => Assert.False(Assets.MoveAsset("nope.scene", "x.scene"));

    // On a case-insensitive filesystem (Windows/macOS default), a case-only rename's target path
    // File.Exists-matches the SOURCE file itself, so it must not be treated as "already occupied by
    // a different file" - the user is fixing casing, not colliding with something else.
    [Fact]
    public void MoveAsset_CaseOnlyRename_Succeeds()
    {
        CreateScene("Texture.scene");
        bool ok = Assets.MoveAsset("Texture.scene", "texture.scene");
        Assert.True(ok, "A case-only rename must be allowed, not treated as a name collision.");
        Assert.Equal("texture.scene", Assets.GetEntry(Assets.PathToGuid("texture.scene"))?.Path);
    }

    [Fact]
    public void CreateAsset_PathTraversal_IsRejected()
    {
        string escapedPath = Path.GetFullPath(Path.Combine(Project.AssetsPath, "../../../Escaped.mat"));
        try
        {
            Assets.CreateAsset(new Material(), "../../../Escaped.mat");

            Assert.False(File.Exists(escapedPath),
                "CreateAsset must not be able to write outside the Assets folder via '..' segments.");
        }
        finally
        {
            File.Delete(escapedPath);
            File.Delete(escapedPath + ".meta");
        }
    }

    [Fact]
    public void MoveFolder_PreservesGuids_RemapsPaths()
    {
        Guid g = CreateScene("Old/S.scene");

        bool ok = Assets.MoveFolder("Old", "New");

        Assert.True(ok);
        Assert.Equal(g, Assets.PathToGuid("New/S.scene"));
        Assert.True(File.Exists(AssetAbsolutePath("New/S.scene")));
        Assert.Equal("New/S.scene", AssetDatabase.Get(g)!.AssetPath);
    }

    [Fact]
    public void MoveFolder_MovesItsMeta()
    {
        CreateScene("Old/S.scene");
        Guid folderGuid = MetaFile.EnsureMeta(AssetAbsolutePath("Old"), "DefaultImporter").Guid;

        Assert.True(Assets.MoveFolder("Old", "New"));

        Assert.False(File.Exists(AssetAbsolutePath("Old.meta")));
        Assert.Equal(folderGuid, MetaFile.Read(AssetAbsolutePath("New.meta")).Guid);
    }

    [Fact]
    public void MoveFolder_ReplacesAnOrphanMetaAtTheTarget()
    {
        CreateScene("Old/S.scene");
        Guid folderGuid = MetaFile.EnsureMeta(AssetAbsolutePath("Old"), "DefaultImporter").Guid;
        MetaFile.EnsureMeta(AssetAbsolutePath("New"), "DefaultImporter");

        Assert.True(Assets.MoveFolder("Old", "New"));

        Assert.Equal(folderGuid, MetaFile.Read(AssetAbsolutePath("New.meta")).Guid);
    }

    // A lightmap bake imports its pages into one folder and then moves them to another.
    [Fact]
    public void ThumbnailOfATextureMovedWhileQueued_IsMadeFromItsNewPath()
    {
        ThumbnailGenerator.DeleteAll();
        Directory.CreateDirectory(AssetAbsolutePath("Old"));
        TestImages.WriteSolidPng(AssetAbsolutePath("Old/Page.png"), 4, 1, 2, 3);
        Guid guid = Assets.ImportFile("Old/Page.png");
        string thumbnail = ThumbnailGenerator.GetThumbnailPath(guid, Project.ThumbnailsPath);
        Assert.Equal(1, ThumbnailGenerator.QueuedCount);

        Assert.True(Assets.MoveFolder("Old", "New"));

        Assert.True(SpinWait.SpinUntil(() =>
        {
            ThumbnailGenerator.ProcessOne();
            return File.Exists(thumbnail);
        }, TimeSpan.FromSeconds(20)));
    }

    // The inspector hides the sRGB setting for a normal map, but the meta keeps what an earlier type was given.
    [Theory]
    [InlineData(TextureCompression.Balanced)]  // BC5, which has no sRGB form
    [InlineData(TextureCompression.None)]      // RGBA8, which has
    public void ANormalMapThatKeptAnSrgbSetting_IsStillData(TextureCompression compression)
    {
        TestImages.WriteSolidPng(AssetAbsolutePath("Bumps.png"), 4, 128, 128, 255);
        EchoObject settings = new TextureImporter().DefaultSettings()!;
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)TextureImportType.NormalMap);
        settings[TextureImportSettings.Keys.Srgb] = new EchoObject(true);
        settings[TextureImportSettings.Keys.Compression] = new EchoObject((int)compression);
        MetaFile.Write(AssetAbsolutePath("Bumps.png.meta"), MetaFile.CreateNew(nameof(TextureImporter), defaultSettings: settings));

        Texture2D texture = Load<Texture2D>(Assets.ImportFile("Bumps.png"))!;

        Assert.Equal(compression == TextureCompression.None ? TextureFormat.RGBA8 : TextureFormat.BC5, texture.Format);
        Assert.False(texture.Srgb);
        Assert.False(texture.HoldsLinearColour);
    }

    // A moved script keeps its content and timestamp, so nothing else asks for a recompile - but the
    // generated csproj still points at the old path and the owning assembly may have changed.
    [Fact]
    public void MoveAsset_Script_RequestsRecompile()
    {
        WriteScript("Moved.cs", "public class Moved { }");
        Assets.Refresh();
        Projects.Scripting.ScriptAssemblyManager.RecompilePending = false;

        Assert.True(Assets.MoveAsset("Moved.cs", "Sub/Moved.cs"));

        Assert.True(Projects.Scripting.ScriptAssemblyManager.RecompilePending);
    }

    [Fact]
    public void MoveFolder_WithScripts_RequestsRecompile()
    {
        WriteScript("Old/Moved.cs", "public class Moved { }");
        Assets.Refresh();
        Projects.Scripting.ScriptAssemblyManager.RecompilePending = false;

        Assert.True(Assets.MoveFolder("Old", "New"));

        Assert.True(Projects.Scripting.ScriptAssemblyManager.RecompilePending);
    }

    [Fact]
    public void ReconcilingARemovedPackageWithScripts_RequestsRecompile()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.gone");
        Directory.CreateDirectory(Path.Combine(package, "Runtime"));
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.gone", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "Runtime", "Gone.cs"), "public class Gone { }");
        Assets.Reconcile("Packages:/com.acme.gone");
        Projects.Scripting.ScriptAssemblyManager.RecompilePending = false;

        Directory.Move(package, Path.Combine(Project.LibraryPath, "gone-backup"));
        Assets.Reconcile("Packages:/com.acme.gone");

        Assert.True(Projects.Scripting.ScriptAssemblyManager.RecompilePending);
    }

    [Fact]
    public void ChangingWeaverSettingsRequestsARecompile()
    {
        string config = Path.Combine(Project.AssetsPath, Packages.Weaving.FodyWeaver.ConfigFile);
        File.WriteAllText(config, "<Weavers />");
        Assets.Refresh();
        Projects.Scripting.ScriptAssemblyManager.RecompilePending = false;

        File.WriteAllText(config, "<Weavers><PropertyChanged /></Weavers>");
        File.SetLastWriteTimeUtc(config, DateTime.UtcNow.AddMinutes(1));
        Assets.Refresh();

        Assert.True(Projects.Scripting.ScriptAssemblyManager.RecompilePending);
    }

    [Fact]
    public void FolderLinksInsideAPackageAreNotFollowed()
    {
        string outside = Path.Combine(Path.GetDirectoryName(Project.RootPath)!, "Outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "Outside.cs"), "public class Outside { }");
        File.WriteAllText(Path.Combine(outside, "Outside.txt"), "outside");
        string package = Path.Combine(Project.PackagesPath, "com.acme.link");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.link", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "Own.cs"), "public class Own { }");
        PackageGuardTests.Link(Path.Combine(package, "Linked"), outside);
        PackageGuardTests.Link(Path.Combine(package, "Loop"), Project.PackagesPath);

        Assets.Refresh();

        Assert.False(File.Exists(Path.Combine(outside, "Outside.txt.meta")));
        Assert.Equal(["Own.cs"], Projects.Scripting.ScriptCompiler.EnumerateScripts(Project).Select(Path.GetFileName));
    }

    [Fact]
    public void WatcherSeesChangesInAFolderDeletedAndMadeAgain()
    {
        string root = Path.Combine(Project.RootPath, "Watched");
        Directory.CreateDirectory(root);
        using var watcher = new AssetWatcher();
        watcher.Start(root);

        Directory.Delete(root, true);
        Directory.CreateDirectory(root);
        Thread.Sleep(200);
        watcher.WatchNewRoots();
        string file = Path.Combine(root, "late.txt");
        File.WriteAllText(file, "x");

        bool seen = false;
        for (int i = 0; i < 30 && !seen; i++)
        {
            Thread.Sleep(100);
            seen = watcher.DrainEvents(force: true).Any(e => e.Path == file);
        }
        Assert.True(seen);
    }

    [Fact]
    public void DeleteAsset_RemovesFileMetaAndIndex_AndLeavesTheObjectMissing()
    {
        Guid g = CreateScene("S.scene");
        Asset asset = AssetDatabase.Load<Asset>(g)!;

        Assets.DeleteAsset("S.scene");

        Assert.False(File.Exists(AssetAbsolutePath("S.scene")));
        Assert.False(File.Exists(AssetAbsolutePath("S.scene.meta")));
        Assert.Equal(Guid.Empty, Assets.PathToGuid("S.scene"));
        Assert.Same(asset, AssetDatabase.Get(g));
        Assert.True(asset.IsMissing);
        Assert.Equal(g, asset.AssetID);
    }

    [Fact]
    public void ADeletedAssetRestored_ComesBackInTheSameObject()
    {
        Material material = CreateMaterial("M.mat", 3f);
        string file = File.ReadAllText(AssetAbsolutePath("M.mat"));
        string meta = File.ReadAllText(AssetAbsolutePath("M.mat.meta"));

        Assets.DeleteAsset("M.mat");
        Assert.True(material.IsMissing);

        File.WriteAllText(AssetAbsolutePath("M.mat"), file);
        File.WriteAllText(AssetAbsolutePath("M.mat.meta"), meta);
        Assets.Refresh();

        Assert.Same(material, AssetDatabase.Load<Material>(material.AssetID));
        Assert.True(material.IsLoaded);
        Assert.Equal(3f, material.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void SaveAsset_RefillsTheSameObject_AndWritesTheFile()
    {
        Material material = CreateMaterial("M.mat");
        material.SetFloat("_Value", 7f);
        int version = material.ContentVersion;

        Assets.SaveAsset(material);

        Assert.Same(material, AssetDatabase.Get(material.AssetID));
        Assert.True(material.ContentVersion > version);
        Assert.Equal(7f, material.Properties.GetFloat("_Value"));

        ReopenDatabase();
        AssetDatabase.ClearForTests();
        Assert.Equal(7f, AssetDatabase.Load<Material>(material.AssetID)!.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void Reimport_PicksUpOnDiskEdit_InTheSameObject()
    {
        Material material = CreateMaterial("M.mat", 1f);
        int version = material.ContentVersion;

        WriteMaterialFile("M.mat", 5f);
        Assets.Reimport(material.AssetID);

        Assert.Same(material, AssetDatabase.Get(material.AssetID));
        Assert.True(material.ContentVersion > version);
        Assert.Equal(5f, material.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void Reimport_OfAnUnloadedAsset_LoadsTheNewContentLater()
    {
        Guid g = CreateMaterial("M.mat", 1f).AssetID;
        ReopenDatabase();
        AssetDatabase.ClearForTests();
        Material shell = AssetDatabase.Get<Material>(g)!;

        WriteMaterialFile("M.mat", 9f);
        Assets.Reimport(g);

        Assert.Equal(AssetState.Unloaded, shell.State);
        shell.Load();
        Assert.Equal(9f, shell.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void RevertToSaved_PutsTheObjectBack_InPlace()
    {
        Material material = CreateMaterial("M.mat", 2f);
        material.SetFloat("_Value", 8f);

        Assets.RevertToSaved(material);

        Assert.Equal(2f, material.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void MoveAssets_ReturnsWhereEachNowLives()
    {
        CreateMaterial("A.mat");
        CreateMaterial("Dest/B.mat");

        List<string> moved = Assets.MoveAssets(["A.mat", "Dest/B.mat"], "Dest");

        Assert.Equal(["Dest/A.mat", "Dest/B.mat"], moved);
        Assert.False(File.Exists(AssetAbsolutePath("A.mat")));
        Assert.True(File.Exists(AssetAbsolutePath("Dest/A.mat")));
    }

    #endregion

    #region Copy

    private Guid MetaGuid(string path) => MetaFile.Read(MetaFile.GetMetaPath(AssetAbsolutePath(path))).Guid;

    [Fact]
    public void CopyAssets_File_GetsFreshGuidAndKeepsValues()
    {
        Material material = CreateMaterial("M.mat", 3f);

        string copy = Assert.Single(Assets.CopyAssets([("M.mat", "")]));

        Guid copyGuid = Assets.PathToGuid(copy);
        Assert.NotEqual(Guid.Empty, copyGuid);
        Assert.NotEqual(material.AssetID, copyGuid);
        Assert.True(File.Exists(AssetAbsolutePath(copy)));
        Assert.True(File.Exists(AssetAbsolutePath(copy) + ".meta"));
        Assert.Equal(3f, Load<Material>(copyGuid)!.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void CopyAssets_LoadedAsset_CopiesUnsavedEdits()
    {
        Material material = CreateMaterial("M.mat", 1f);
        string saved = File.ReadAllText(AssetAbsolutePath("M.mat"));
        material.SetFloat("_Value", 5f);

        string copy = Assert.Single(Assets.CopyAssets([("M.mat", "")]));

        Assert.Equal(5f, Load<Material>(Assets.PathToGuid(copy))!.Properties.GetFloat("_Value"));
        Assert.Equal(saved, File.ReadAllText(AssetAbsolutePath("M.mat")));
    }

    [Fact]
    public void CopyAssets_KeepsImporterSettings()
    {
        CreateMaterial("M.mat");
        string metaPath = AssetAbsolutePath("M.mat.meta");
        MetaFileData source = MetaFile.Read(metaPath);
        EchoObject settings = EchoObject.NewCompound();
        settings["Marker"] = new EchoObject(7);
        source.Settings = settings;
        MetaFile.Write(metaPath, source);

        string copy = Assert.Single(Assets.CopyAssets([("M.mat", "")]));

        MetaFileData copied = MetaFile.Read(AssetAbsolutePath(copy) + ".meta");
        Assert.NotEqual(source.Guid, copied.Guid);
        Assert.True(copied.Settings!.TryGet("Marker", out EchoObject? marker));
        Assert.NotNull(marker);
        Assert.Equal(7, marker.IntValue);
    }

    [Fact]
    public void CopyAssets_Folder_CopiesTreeUnderFreshGuids()
    {
        CreateMaterial("F/A.mat");
        CreateMaterial("F/Sub/B.mat");
        Assets.Refresh();
        string[] sources = ["F/A.mat", "F/Sub/B.mat"];

        string copy = Assert.Single(Assets.CopyAssets([("F", "")]));

        Assert.Equal("F (1)", copy);
        Assert.True(Directory.Exists(AssetAbsolutePath("F (1)/Sub")));
        Assert.False(File.Exists(AssetAbsolutePath("F (1).meta")));
        Assert.False(File.Exists(AssetAbsolutePath("F (1)/Sub.meta")));
        string[] copies = ["F (1)/A.mat", "F (1)/Sub/B.mat"];
        var sourceGuids = sources.Select(MetaGuid).ToHashSet();
        foreach (string path in copies)
        {
            Assert.DoesNotContain(MetaGuid(path), sourceGuids);
            Assert.True(File.Exists(AssetAbsolutePath(path)));
        }
        Assert.Equal(2, copies.Select(MetaGuid).Distinct().Count());
        Assert.Equal(MetaGuid("F (1)/Sub/B.mat"), Assets.PathToGuid("F (1)/Sub/B.mat"));
    }

    [Fact]
    public void CopyAssets_FolderIntoItself_IsSkipped()
    {
        CreateMaterial("F/A.mat");
        Assets.Refresh();
        int before = Directory.GetFileSystemEntries(Project.AssetsPath, "*", SearchOption.AllDirectories).Length;

        Assert.Empty(Assets.CopyAssets([("F", "F")]));
        Assert.Empty(Assets.CopyAssets([("./F", "F")]));
        Assert.False(Assets.CopyAsset("./F", "F/Copy"));

        Assert.Equal(before, Directory.GetFileSystemEntries(Project.AssetsPath, "*", SearchOption.AllDirectories).Length);
    }

    [Fact]
    public void CopyAssets_BesideItself_CountsOn()
    {
        CreateMaterial("M (1).mat");

        string copy = Assert.Single(Assets.CopyAssets([("M (1).mat", "")]));

        Assert.Equal("M (2).mat", copy);
    }

    #endregion

    #region Residency

    [Fact]
    public void AnUnusedAsset_IsUnloaded_AndReloadsInTheSameObject()
    {
        Material material = CreateMaterial("M.mat", 4f);

        AssetDatabase.UnloadUnused();

        Assert.Equal(AssetState.Unloaded, material.State);
        material.Load();
        Assert.Same(material, AssetDatabase.Get(material.AssetID));
        Assert.Equal(4f, material.Properties.GetFloat("_Value"));
    }

    [Fact]
    public void AHeldAsset_StaysLoaded_UntilReleased()
    {
        Material material = CreateMaterial("M.mat");
        object owner = new();

        AssetDatabase.Hold(material, owner);
        AssetDatabase.UnloadUnused();
        Assert.True(material.IsLoaded);

        AssetDatabase.Release(material, owner);
        AssetDatabase.UnloadUnused();
        Assert.False(material.IsLoaded);
    }

    [Fact]
    public void AnAssetALiveSceneUses_StaysLoaded()
    {
        Material material = CreateMaterial("M.mat");
        var scene = new Scene(SceneMode.Edit);
        try
        {
            var go = new GameObject("Holder");
            scene.Add(go);
            go.AddComponent<MaterialHolder>().Material = material;

            AssetDatabase.UnloadUnused();

            Assert.True(material.IsLoaded);
        }
        finally
        {
            scene.Dispose();
        }
    }

    #endregion

    #region Queries

    [Fact]
    public void FindAssetsOfType_FiltersByType()
    {
        CreateScene("S.scene");
        CreatePrefabAsset(new GameObject("P"), "P.prefab");

        var scenes = Assets.FindAssetsOfType<SceneAsset>().ToList();

        Assert.Single(scenes);
        Assert.Equal("S.scene", scenes[0].Path);
    }

    #endregion

    #region Import Batch Resilience

    [Fact]
    public void OneImporterThrowing_DoesNotAbortWholeScan()
    {
        CreateScene("Good.scene");
        File.WriteAllText(AssetAbsolutePath("Bad.throwtest"), "junk");

        Exception? ex = Record.Exception(() => ReopenDatabase());

        Assert.Null(ex);
        Assert.NotEqual(Guid.Empty, Assets.PathToGuid("Good.scene"));
        Assert.NotNull(AssetDatabase.Load<SceneAsset>(Assets.PathToGuid("Good.scene")));
    }

    #endregion

    #region Folder Index Cache

    [Fact]
    public void CreateAsset_IsVisibleInFolderIndex()
    {
        CreateMaterial("A.mat");
        Assets.GetFolderFiles(""); // build the folder index cache

        CreateMaterial("B.mat");

        IReadOnlyList<EditorAssetBackend.FileRecord> files = Assets.GetFolderFiles("");
        Assert.Contains(files, f => f.Name == "B.mat");
    }

    [Fact]
    public void GetFolderFiles_TrailingSlash_StillFindsFiles()
    {
        CreateScene("Sub/S.scene");
        IReadOnlyList<EditorAssetBackend.FileRecord> files = Assets.GetFolderFiles("Sub/");
        Assert.Contains(files, f => f.Name == "S.scene");
    }

    #endregion

    #region Dependencies

    [Fact]
    public void Prefab_TracksAHardDependency_ThroughAPlainField()
    {
        Material material = CreateMaterial("M.mat");

        var go = new GameObject("Holder");
        go.AddComponent<MaterialHolder>().Material = material;
        Guid prefabGuid = CreatePrefabAsset(go, "Holder.prefab");

        AssetEntry entry = Assets.GetEntry(prefabGuid)!;
        Assert.Contains(material.AssetID, entry.Dependencies);
        Assert.DoesNotContain(material.AssetID, entry.SoftDependencies);
    }

    // A .scene copied in from an older project after it migrated is still a live scene on disk.
    [Fact]
    public void LegacyScene_ImportsAsContent_WithItsIdentifiers()
    {
        var world = new Scene(SceneMode.Edit);
        var parent = new GameObject("Parent");
        var child = new GameObject("Child");
        child.SetParent(parent);
        world.Add(parent);
        (string, Guid)[] stored = [("Child", child.Identifier), ("Parent", parent.Identifier)];
        File.WriteAllText(AssetAbsolutePath("Old.scene"), ProjectMigrationTests.LegacyScene(world).WriteToString());

        Guid guid = Assets.ImportFile("Old.scene");
        SceneContent content = AssetDatabase.Load<SceneAsset>(guid)!.ReadContent();

        Assert.Equal(stored, content.Objects.Select(o => (o.Name, o.Identifier)).OrderBy(o => o.Item1));
    }

    [Fact]
    public void SceneFields_StaySoft_InASavedScene()
    {
        Guid next = CreateScene("Next.scene");
        var go = new GameObject("Door");
        go.AddComponent<AssetRefComponent>().Ref = new AssetRef<SceneAsset>(next);
        var world = new Scene(SceneMode.Edit);
        world.Add(go);

        Guid level = CreateSceneAsset(world, "Level.scene");

        AssetEntry entry = Assets.GetEntry(level)!;
        Assert.Contains(next, entry.SoftDependencies);
        Assert.DoesNotContain(next, entry.Dependencies);
    }

    [Fact]
    public void Prefab_TracksASoftDependency_ThroughAnAssetRef()
    {
        Guid sceneGuid = CreateScene("Referenced.scene");

        var go = new GameObject("Holder");
        go.AddComponent<AssetRefComponent>().Ref = new AssetRef<SceneAsset>(sceneGuid);
        Guid prefabGuid = CreatePrefabAsset(go, "Holder.prefab");

        AssetEntry entry = Assets.GetEntry(prefabGuid)!;
        Assert.Contains(sceneGuid, entry.SoftDependencies);
        Assert.DoesNotContain(sceneGuid, entry.Dependencies);
    }

    // An override blob is serialized ahead of time with no tracking context, so only the walk of the
    // stored tree can find what it references.
    [Fact]
    public void Scene_TracksAnAssetInsideAPrefabOverride()
    {
        Material material = CreateMaterial("M.mat");

        var go = new GameObject("Holder");
        go.AddComponent<MaterialHolder>();
        go.PrefabAssetId = Guid.NewGuid();
        go.PrefabOverrides.Add(new PropertyOverride
        {
            Path = "MaterialHolder.Material",
            Value = Serializer.Serialize(typeof(Material), material, new SerializationContext { RootByReference = true })
        });

        var scene = new Scene(SceneMode.Edit);
        scene.Add(go);
        Guid sceneGuid = CreateSceneAsset(scene, "Main.scene");

        Assert.Contains(material.AssetID, Assets.GetEntry(sceneGuid)!.Dependencies);
    }

    // A player never reads which prefab an instance came from, so a prefab only instanced in scenes does not ship.
    [Fact]
    public void Scene_RecordsItsPrefabInstances_AsEditorEdges()
    {
        Guid prefabGuid = CreatePrefabAsset(new GameObject("P"), "P.prefab");
        GameObject instance = GameObject.Instantiate(GetPrefab(prefabGuid)!)!;
        Scene scene = instance.Scene!;
        scene.Remove(instance);

        var holder = new Scene(SceneMode.Edit);
        holder.Add(instance);
        Guid sceneGuid = CreateSceneAsset(holder, "Main.scene");

        AssetEntry entry = Assets.GetEntry(sceneGuid)!;
        Assert.Contains(prefabGuid, entry.EditorDependencies);
        Assert.DoesNotContain(prefabGuid, entry.Dependencies);
        Assert.DoesNotContain(prefabGuid, Assets.Dependencies.GetDependencies(sceneGuid));
    }

    #endregion

    #region Sub-Assets

    private (Guid texGuid, Guid spriteGuid) CreateTextureWithSprite(string path)
    {
        string pngPath = AssetAbsolutePath(path);
        TestImages.WriteSolidPng(pngPath, 4, 1, 2, 3);
        Guid texGuid = Assets.ImportFile(path);
        Assert.NotEqual(Guid.Empty, texGuid);

        TextureSpriteMeta.Save(texGuid, new SpriteImportSettings { Mode = SpriteMode.Single });
        Guid spriteGuid = Assets.GetSubAssets(texGuid)[0].Guid;
        return (texGuid, spriteGuid);
    }

    // A sub-asset has its own cache, so it loads, unloads and refills on its own.
    [Fact]
    public void ASubAsset_LoadsOnItsOwn_AndRefillsOnReimport()
    {
        (Guid texGuid, Guid spriteGuid) = CreateTextureWithSprite("Sprite.png");

        Sprite sprite = AssetDatabase.Load<Sprite>(spriteGuid)!;
        Assert.True(sprite.IsLoaded);
        int version = sprite.ContentVersion;

        Assets.Reimport(texGuid);

        Assert.Same(sprite, AssetDatabase.Get(spriteGuid));
        Assert.True(sprite.ContentVersion > version);
        Assert.Same(AssetDatabase.Get(texGuid), sprite.Texture);
    }

    [Fact]
    public void ASubAssetAReimportDrops_IsMissing()
    {
        (Guid texGuid, Guid spriteGuid) = CreateTextureWithSprite("Sprite.png");
        Sprite sprite = AssetDatabase.Load<Sprite>(spriteGuid)!;

        TextureSpriteMeta.Save(texGuid, new SpriteImportSettings { Mode = SpriteMode.None });

        Assert.True(sprite.IsMissing);
        Assert.Same(sprite, AssetDatabase.Get(spriteGuid));
    }

    #endregion

    #region Saving

    [Fact]
    public void SavingATexture_NeverWritesOverItsImage()
    {
        TestImages.WriteSolidPng(AssetAbsolutePath("Grass.png"), 4, 1, 2, 3);
        Guid guid = Assets.ImportFile("Grass.png");
        byte[] image = File.ReadAllBytes(AssetAbsolutePath("Grass.png"));
        Texture2D texture = AssetDatabase.Load<Texture2D>(guid)!;

        Assert.False(Assets.SaveAsset(texture));
        Assert.Equal(image, File.ReadAllBytes(AssetAbsolutePath("Grass.png")));
    }

    #endregion

    #region Edge Cases

    [Fact]
    public void UnknownExtension_IsTrackedButNotResolvable()
    {
        // DefaultImporter tracks the file but produces no runtime asset.
        File.WriteAllText(AssetAbsolutePath("notes.xyz"), "hello");
        ReopenDatabase();

        Guid g = Assets.PathToGuid("notes.xyz");
        Assert.NotEqual(Guid.Empty, g);
        Assert.Null(AssetDatabase.Get(g));
    }

    /// <summary>
    /// A .navmesh is written and read as binary Echo. Its payload is compressed voxelization
    /// blobs, which as text become base64 - bigger, slower to parse, and no more readable. A
    /// text one does not parse as binary, so it fails the import outright rather than loading
    /// as something wrong; rebaking is the migration.
    /// </summary>
    [Fact]
    public void NavMesh_RoundTripsAsBinary_AndRejectsText()
    {
        NavMeshData? baked = NavMeshBuilder.Build(new NavMeshBuildSettings(), [FlatQuad(20f)], cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(baked);
        EchoObject echo = Serializer.Serialize(typeof(object), baked!);

        echo.WriteToBinary(new FileInfo(AssetAbsolutePath("Baked.navmesh")));
        Guid guid = Assets.ImportFile("Baked.navmesh");
        Assert.NotEqual(Guid.Empty, guid);

        NavMeshData? loaded = AssetDatabase.Load<NavMeshData>(guid);
        Assert.NotNull(loaded);
        Assert.Equal(baked!.CacheLayers.Count, loaded!.CacheLayers.Count);

        File.WriteAllText(AssetAbsolutePath("Legacy.navmesh"), echo.WriteToString());
        Assert.Null(AssetDatabase.Get(Assets.ImportFile("Legacy.navmesh")));
    }

    /// <summary>A rebake goes over the asset the surface references, so renaming the file does not
    /// leave the next bake writing a second asset beside it.</summary>
    [Fact]
    public void NavMeshBake_TargetsTheAssignedAssetWhateverItIsNamed()
    {
        NavMeshData? baked = NavMeshBuilder.Build(new NavMeshBuildSettings(), [FlatQuad(20f)], cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(baked);
        Serializer.Serialize(typeof(object), baked!).WriteToBinary(new FileInfo(AssetAbsolutePath("Renamed By User.navmesh")));
        Guid guid = Assets.ImportFile("Renamed By User.navmesh");
        Assert.NotEqual(Guid.Empty, guid);

        var go = new GameObject("Surface");
        NavMeshSurface surface = go.AddComponent<NavMeshSurface>();

        // No asset yet: the first bake picks a name from the scene and agent type.
        Assert.EndsWith(".navmesh", Navigation.NavMeshBakeService.BakePath(surface));
        Assert.DoesNotContain("Renamed By User", Navigation.NavMeshBakeService.BakePath(surface));

        surface.NavMeshData = AssetDatabase.Get<NavMeshData>(guid);

        Assert.Equal("Renamed By User.navmesh", Navigation.NavMeshBakeService.BakePath(surface));
    }

    /// <summary>A duplicated surface shares its original's asset reference, and rebaking it must not
    /// overwrite the file the original still uses.</summary>
    [Fact]
    public void NavMeshBake_DuplicatedSurface_GetsItsOwnFile()
    {
        NavMeshData? baked = NavMeshBuilder.Build(new NavMeshBuildSettings(), [FlatQuad(20f)], cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(baked);
        Serializer.Serialize(typeof(object), baked!).WriteToBinary(new FileInfo(AssetAbsolutePath("Shared.navmesh")));
        Guid guid = Assets.ImportFile("Shared.navmesh");
        Assert.NotEqual(Guid.Empty, guid);

        var scene = new Scene(SceneMode.Edit);
        try
        {
            var original = new GameObject("Original");
            scene.Add(original);
            NavMeshSurface originalSurface = original.AddComponent<NavMeshSurface>();
            originalSurface.NavMeshData = AssetDatabase.Get<NavMeshData>(guid);

            var duplicate = new GameObject("Duplicate");
            scene.Add(duplicate);
            NavMeshSurface duplicateSurface = duplicate.AddComponent<NavMeshSurface>();
            duplicateSurface.NavMeshData = AssetDatabase.Get<NavMeshData>(guid);

            Assert.NotEqual("Shared.navmesh", Navigation.NavMeshBakeService.BakePath(duplicateSurface));

            // Once nothing else references it, the surface bakes over its own file again.
            duplicateSurface.NavMeshData = null;
            Assert.Equal("Shared.navmesh", Navigation.NavMeshBakeService.BakePath(originalSurface));
        }
        finally
        {
            scene.Dispose();
        }
    }

    [Fact]
    public void NavMeshBake_RunsInTheBackground_ThenSavesAndAssignsTheAsset()
    {
        var scene = new Scene(SceneMode.Edit);
        scene.Activate();
        try
        {
            var floor = new GameObject("Floor");
            scene.Add(floor);
            floor.AddComponent<BoxCollider>().Size = new Prowl.Vector.Float3(20, 1, 20);
            floor.Transform.Position = new Prowl.Vector.Float3(0, -0.5f, 0);

            var go = new GameObject("Surface");
            scene.Add(go);
            NavMeshSurface surface = go.AddComponent<NavMeshSurface>();
            surface.UseGeometry = NavMeshCollectGeometry.PhysicsColliders;
            surface.BuildOverrides.OverrideVoxelSize = true;
            surface.BuildOverrides.VoxelSize = 0.25f;

            NavMeshBakeService bake = Navigation.NavMeshBakeService.Instance;
            Assert.True(bake.Start(surface));
            Assert.Same(surface, bake.TargetSurface);
            var tasks = new List<IBackgroundTask>();
            BackgroundTasks.CopyTo(tasks);
            IBackgroundTask shown = Assert.Single(tasks, t => t.Icon == Theming.EditorIcons.Map);

            var timeout = System.Diagnostics.Stopwatch.StartNew();
            while (bake.IsBaking && timeout.Elapsed < TimeSpan.FromSeconds(60))
            {
                bake.Poll();
                System.Threading.Thread.Sleep(10);
            }

            Assert.Equal("Done", bake.Status);
            Assert.True(shown.IsDone);
            Assert.NotNull(surface.NavMeshData);
            Assert.NotEqual(Guid.Empty, surface.NavMeshData!.AssetID);
            Assert.StartsWith("Scene_navmesh/", Navigation.NavMeshBakeService.BakePath(surface));
            Assert.NotNull(surface.Instance);
        }
        finally
        {
            scene.Dispose();
        }
    }

    /// <summary>Checks that a bake ends when its module shuts down, as on a script reload, so that another can start.</summary>
    [Fact]
    public void NavMeshBakeIsCancelledWhenItsModuleShutsDown()
    {
        var scene = new Scene(SceneMode.Edit);
        NavMeshBakeService bake = Navigation.NavMeshBakeService.Instance;
        try
        {
            var go = new GameObject("Surface");
            scene.Add(go);
            NavMeshSurface surface = go.AddComponent<NavMeshSurface>();
            Assert.True(bake.Start(surface));
            var tasks = new List<IBackgroundTask>();
            BackgroundTasks.CopyTo(tasks);
            IBackgroundTask shown = Assert.Single(tasks, t => t.Icon == Theming.EditorIcons.Map);

            new NavMeshBakeModule().Shutdown();
            Assert.False(bake.IsBaking);
            Assert.True(shown.IsDone);
            Assert.True(bake.Start(surface));
        }
        finally
        {
            bake.Cancel();
            scene.Dispose();
        }
    }

    private static NavMeshGeometrySource FlatQuad(float size)
    {
        Prowl.Vector.Float3[] verts = [new(0, 0, 0), new(0, 0, size), new(size, 0, size), new(size, 0, 0)];
        return new NavMeshGeometrySource(verts, [0, 1, 2, 0, 2, 3], Prowl.Vector.Float4x4.Identity);
    }

    #endregion
}
