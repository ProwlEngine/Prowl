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
    public void HashMismatchDropsTheEntry()
    {
        var cache = new PackageCache(Path.Combine(_root, "c"));
        cache.Add(_pkg, Download("one"));
        Assert.Null(cache.TryGet(_pkg, "sha256:" + new string('0', 64)));
        Assert.Null(cache.TryGet(_pkg));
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
}
