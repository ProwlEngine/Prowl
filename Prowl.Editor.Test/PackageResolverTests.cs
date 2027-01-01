// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public class PackageResolverTests
{
    private sealed class FakeStager(Dictionary<string, string[]> deps) : IPackageStager
    {
        public Task<StagedPackage> StageAsync(string name, string spec, string? pin, CancellationToken cancel, IReadOnlyList<string>? ranges = null)
        {
            var d = (deps.TryGetValue($"{name}@{pin}", out string[]? list) ? list : [])
                .ToDictionary(x => x.Split('@')[0], x => new PackageDependency("fake:" + x.Split('@')[0], x.Split('@')[1]));
            var meta = new PackageDescriptor { Name = name, Version = pin ?? "", Dependencies = new(d, StringComparer.OrdinalIgnoreCase) };
            return Task.FromResult(new StagedPackage(name, new ResolvedPackage("fake", spec, $"{name}@{pin}", pin), "h", 1, "", meta));
        }

        public void Discard(StagedPackage package) { }
    }

    static PackageResolverTests() => PackageSources.Register(new FakePackageSource());

    private static Dictionary<string, PackageDependency> Roots(params string[] items)
        => items.ToDictionary(x => x.Split('@')[0], x => new PackageDependency("fake:" + x.Split('@')[0], x.Split('@')[1]));

    [Fact]
    public async Task DependenciesComeFirstAndAreMarkedAddedFor()
    {
        var stager = new FakeStager(new() { ["app@1"] = ["lib@2"] });
        var plan = await new PackageResolver(stager).ResolveAsync(Roots("app@1"), TestContext.Current.CancellationToken);
        Assert.Equal(["lib", "app"], plan.Select(p => p.Name));
        Assert.Equal(["app"], plan[0].AddedFor);
        Assert.Empty(plan[1].AddedFor);
    }

    [Fact]
    public async Task TwoPinsOfOnePackageAreAnError()
    {
        var stager = new FakeStager(new() { ["app@1"] = ["lib@2"] });
        var ex = await Assert.ThrowsAsync<PackageException>(() => new PackageResolver(stager).ResolveAsync(Roots("app@1", "lib@3"), TestContext.Current.CancellationToken));
        Assert.Contains("two versions", ex.Message);
    }

    [Fact]
    public async Task CyclesAreRejected()
    {
        var stager = new FakeStager(new() { ["a@1"] = ["b@1"], ["b@1"] = ["a@1"] });
        var ex = await Assert.ThrowsAsync<PackageException>(() => new PackageResolver(stager).ResolveAsync(Roots("a@1"), TestContext.Current.CancellationToken));
        Assert.Contains("cycle", ex.Message);
    }
}
