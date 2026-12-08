// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

public class PackageCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "prowl-cache-" + Guid.NewGuid().ToString("N"));
    private readonly ResolvedPackage _pkg = new("fake", "fake:a", "a@1", "1");

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private string Download(string text)
    {
        Directory.CreateDirectory(_root);
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".dl");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void AddedArchiveIsFoundByItsResolvedId()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        (string hash, string path) = cache.Add(_pkg, Download("one"));
        Assert.Equal(path, cache.TryGet(_pkg, hash));
        Assert.Null(cache.TryGet(_pkg with { Resolved = "a@2" }));
    }

    [Fact]
    public void AnArchiveFromAnotherFeedIsNotServed()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        var nuget = new ResolvedPackage("nuget", "nuget:foo", "1.0.0", "1.0.0");
        string privateFeed = new NuGetSource(new NuGetClient("https://private.test/v3/index.json")).CacheScope;
        string publicFeed = new NuGetSource(new NuGetClient("https://api.nuget.org/v3/index.json")).CacheScope;
        cache.Add(nuget, Download("private"), privateFeed);

        Assert.Null(cache.TryGet(nuget, null, publicFeed));
        Assert.NotNull(cache.TryGet(nuget, null, privateFeed));
    }

    [Fact]
    public void HashMismatchDropsTheEntry()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        cache.Add(_pkg, Download("one"));
        Assert.Null(cache.TryGet(_pkg, "sha256:" + new string('0', 64)));
        Assert.Null(cache.TryGet(_pkg));
    }

    [Fact]
    public void ArchiveWhoseBytesChangedIsDropped()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        (string hash, string path) = cache.Add(_pkg, Download("one"));
        File.WriteAllText(path, "tampered");
        Assert.Null(cache.TryGet(_pkg, hash));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void EvictKeepsProtectedArchives()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        (string keepHash, _) = cache.Add(_pkg, Download("keep me"));
        var other = _pkg with { Resolved = "a@2" };
        cache.Add(other, Download("drop me"));
        cache.Evict(0, new HashSet<string> { keepHash });
        Assert.NotNull(cache.TryGet(_pkg));
        Assert.Null(cache.TryGet(other));
    }

    [Fact]
    public void OldFallbackFoldersAreSweptButNotOthers()
    {
        string temp = Path.GetTempPath();
        string stale = Path.Combine(temp, "prowl-" + Guid.NewGuid().ToString("N"));
        string inUse = Path.Combine(temp, "prowl-" + Guid.NewGuid().ToString("N"));
        string fresh = Path.Combine(temp, "prowl-" + Guid.NewGuid().ToString("N"));
        string unrelated = Path.Combine(temp, "prowl-other-" + Guid.NewGuid().ToString("N"));
        string[] all = [stale, inUse, fresh, unrelated];
        try
        {
            Directory.CreateDirectory(Path.Combine(stale, "git"));
            Directory.CreateDirectory(Path.Combine(inUse, "git", "work"));
            Directory.CreateDirectory(fresh);
            Directory.CreateDirectory(unrelated);
            foreach (string folder in new[] { stale, Path.Combine(stale, "git"), inUse, Path.Combine(inUse, "git"), unrelated })
                Directory.SetLastWriteTimeUtc(folder, DateTime.UtcNow.AddDays(-2));

            PackageCache.DeleteOldFallbackFolders();

            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(inUse));
            Assert.True(Directory.Exists(fresh));
            Assert.True(Directory.Exists(unrelated));
        }
        finally
        {
            foreach (string folder in all) if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void IndexThatIsNotAHashIsIgnored_AndNothingOutsideTheCacheIsDeleted()
    {
        string cacheRoot = Path.Combine(_root, "c");
        var cache = new PackageCache(cacheRoot);
        cache.Add(_pkg, Download("one"));
        string victim = Path.Combine(_root, "victim.zip");
        File.WriteAllText(victim, "keep");
        File.WriteAllText(Directory.GetFiles(Path.Combine(cacheRoot, "index"), "*.idx").Single(), "../../victim");

        Assert.Null(cache.TryGet(_pkg));
        cache.Evict(0);
        Assert.True(File.Exists(victim));
    }
}
