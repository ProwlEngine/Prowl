// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public class PackageSourceTests
{
    [Fact]
    public void ASpecWithAnUnknownSourceNamesItAndListsTheKnownOnes()
    {
        PackageSources.Register(new FakePackageSource());

        PackageException ex = Assert.Throws<PackageException>(() => PackageSources.For("svn:https://example.test/repo"));

        Assert.Contains("'svn'", ex.Message);
        Assert.Contains("fake", ex.Message);
    }

    [Fact]
    public void TheManifestReadsSourceAndVersionAndKeepsUnknownProperties()
    {
        using var folder = new TempFolder();
        string path = folder["manifest.json"];
        File.WriteAllText(path, """
            { "dependencies": { "com.a.b": { "source": "git:acme/b", "version": "v1" } }, "editable": ["com.a.b"], "scopes": [1] }
            """);

        ProjectManifest manifest = ProjectManifest.Load(path);
        manifest.Save(path);

        Assert.Equal(new PackageDependency("git:acme/b", "v1"), manifest.Dependencies["com.a.b"]);
        Assert.Contains("com.a.b", manifest.Editable);
        Assert.Contains("\"scopes\"", File.ReadAllText(path));
    }
}
