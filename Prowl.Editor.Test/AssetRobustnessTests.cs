// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.


using Prowl.Editor.Importers;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// A transiently unreadable or unwritable file must never be treated as a permanent verdict about an
/// asset's identity or its imported state - both are how references silently die.
/// </summary>
[Trait("Category", "Build")]
public class AssetRobustnessTests : EditorTestHarness
{
    private Guid MakeTexture(string relativePath)
    {
        string abs = AssetAbsolutePath(relativePath);
        TestImages.WriteSolidPng(abs, 8, 20, 40, 60);
        Guid guid = Assets.ImportFile(relativePath);
        Assert.NotEqual(Guid.Empty, guid);
        return guid;
    }

    [Fact]
    public void DeleteEventForAFileThatIsBackKeepsTheAsset()
    {
        Guid guid = MakeTexture("Back.png");
        var toImport = new List<AssetEntry>();
        var deleted = new List<string>();

        Assets.ProcessFileEvent(new FileEvent { Type = FileEventType.Deleted, Path = AssetAbsolutePath("Back.png") }, toImport, deleted);

        Assert.Empty(deleted);
        Assert.Equal(guid, Assets.PathToGuid("Back.png"));
    }

    // A .meta that exists but momentarily cannot be read (antivirus, a sync client, a backup agent
    // holding it) must not be replaced with a fresh GUID - that orphans the asset and every sub-asset.
    [Fact]
    public void UnreadableMetaFile_DoesNotRegenerateTheGuid()
    {
        Guid texGuid = MakeTexture("Locked.png");
        string metaPath = MetaFile.GetMetaPath(AssetAbsolutePath("Locked.png"));
        Assert.True(File.Exists(metaPath));

        using (File.Open(metaPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // Refuse outright rather than mint a replacement identity.
            Assert.Throws<IOException>(
                () => MetaFile.EnsureMeta(AssetAbsolutePath("Locked.png"), nameof(TextureImporter)));

            // And a full refresh over the locked file has to skip it, not orphan it.
            Assets.Refresh();
        }

        Assert.Equal(texGuid, MetaFile.Read(metaPath).Guid);
        Assert.Equal(texGuid, Assets.PathToGuid("Locked.png"));
    }

    // Duplicating an asset (file + .meta) gives two files one GUID. The copy must be the one re-minted;
    // if the original is picked instead, every reference in the project silently retargets.
    [Fact]
    public void DuplicatedMetaFile_ReMintsTheCopyNotTheOriginal()
    {
        // Named so the copy sorts first, which is the order a directory walk hands them over in.
        Guid originalGuid = MakeTexture("Original.png");
        string originalAbs = AssetAbsolutePath("Original.png");

        File.Copy(originalAbs, AssetAbsolutePath("Copy.png"));
        File.Copy(MetaFile.GetMetaPath(originalAbs), MetaFile.GetMetaPath(AssetAbsolutePath("Copy.png")));

        // File.Copy keeps the write time and Linux reports creation as the older of the two, so a copy
        // would tie the original. A file manager copy gets a new write time; do the same.
        File.SetLastWriteTimeUtc(AssetAbsolutePath("Copy.png"), DateTime.UtcNow);

        // Simulate a fresh checkout: no metadata.db, so the scan has only the .meta files to go on.
        File.Delete(Project.MetadataDbPath);
        ReopenDatabase();

        Assert.Equal(originalGuid, Assets.PathToGuid("Original.png"));
        Assert.NotEqual(originalGuid, Assets.PathToGuid("Copy.png"));
        Assert.NotEqual(Guid.Empty, Assets.PathToGuid("Copy.png"));
    }

    // If the import cannot write its cache, the entry must not be recorded as freshly imported -
    // it would leave the previous cache in place while claiming to be current, which is what a build ships.
    [Fact]
    public void FailedCacheWrite_LeavesTheAssetMarkedStale()
    {
        Guid texGuid = MakeTexture("Cached.png");
        string cachePath = Path.Combine(Project.CachePath, $"{texGuid}.asset");
        Assert.True(File.Exists(cachePath));

        // Touch the source so the reimport has something new to write, then block the write.
        string abs = AssetAbsolutePath("Cached.png");
        File.SetLastWriteTimeUtc(abs, DateTime.UtcNow.AddSeconds(5));

        // A directory in the way of the temp file fails the write on every OS. Holding the cache file
        // open does not, since the write is a rename and Unix allows renaming over an open file.
        string tempDir = cachePath + ".tmp";
        Directory.CreateDirectory(tempDir);
        try { Assets.Reimport(texGuid); }
        finally { Directory.Delete(tempDir); }

        Assert.True(Assets.EnsureCacheUpToDate(texGuid),
            "An import whose cache write failed must still be considered stale.");
    }
    [Fact]
    public void AWatchedRootCreatedAfterStartIsWatchedOnceAskedAgain()
    {
        string root = Path.Combine(Path.GetTempPath(), "prowl-watch-" + Guid.NewGuid().ToString("N"));
        using var watcher = new AssetWatcher();
        watcher.Start(root);
        Directory.CreateDirectory(root);
        try
        {
            watcher.WatchNewRoots();
            File.WriteAllText(Path.Combine(root, "a.txt"), "a");

            bool seen = false;
            for (int i = 0; i < 50 && !seen; i++)
            {
                Thread.Sleep(50);
                seen = watcher.DrainEvents(force: true).Any(e => e.Path.EndsWith("a.txt"));
            }
            Assert.True(seen);
        }
        finally
        {
            watcher.Stop();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void EditingAPackagesWeaversRequestsRecompile()
    {
        string package = Path.Combine(Project.PackagesPath, "com.acme.weaves");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "package.json"), """{ "name": "com.acme.weaves", "version": "1.0.0" }""");
        File.WriteAllText(Path.Combine(package, "weavers.json"), """{ "weavers": [] }""");
        Assets.Reconcile("Packages:/com.acme.weaves");
        Projects.Scripting.ScriptAssemblyManager.RecompilePending = false;

        File.WriteAllText(Path.Combine(package, "weavers.json"), """{ "weavers": [ { "run": ["dotnet", "x.dll", "{assembly}"] } ] }""");
        Assets.ProcessFileEvent(new FileEvent { Type = FileEventType.Modified, Path = Path.Combine(package, "weavers.json") }, [], []);

        Assert.True(Projects.Scripting.ScriptAssemblyManager.RecompilePending);
    }

    [Fact]
    public void AWatchedRootDeletedAndMadeAgainIsWatchedOnceAskedAgain()
    {
        string root = Path.Combine(Path.GetTempPath(), "prowl-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var watcher = new AssetWatcher();
        watcher.Start(root);
        Directory.Delete(root);
        Thread.Sleep(100);
        Directory.CreateDirectory(root);
        try
        {
            watcher.WatchNewRoots();
            watcher.DrainEvents(force: true);
            File.WriteAllText(Path.Combine(root, "b.txt"), "b");

            bool seen = false;
            for (int i = 0; i < 50 && !seen; i++)
            {
                Thread.Sleep(50);
                seen = watcher.DrainEvents(force: true).Any(e => e.Path.EndsWith("b.txt"));
            }
            Assert.True(seen);
        }
        finally
        {
            watcher.Stop();
            Directory.Delete(root, true);
        }
    }

}
