// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;
using Prowl.Editor.Theming;

using Xunit;

namespace Prowl.Editor.Test;

[Collection("Packages")]
public sealed class PackagePreferencesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "ProwlPackagePrefs", Guid.NewGuid().ToString("N"));
    private readonly string _previousFolder = Preferences.FolderPath;
    private readonly HashSet<string> _enabled = [.. PackageSources.Providers.Enabled];

    public PackagePreferencesTests()
    {
        Preferences.FolderPath = _folder;
        PackageSources.EnsureDefaults();
    }

    public void Dispose()
    {
        Preferences.FolderPath = _previousFolder;
        PackageSources.Providers.Enabled.Clear();
        foreach (string name in _enabled) PackageSources.Providers.Enabled.Add(name);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    [Fact]
    public void GitGitHubAndNuGetAreThereToBeginWith()
    {
        var prefs = (PackagePreferences)Preferences.Create(typeof(PackagePreferences)).Instance;

        Assert.Equal([typeof(GitSourceSettings), typeof(GitHubSourceSettings), typeof(NuGetSourceSettings)], prefs.Sources.Select(s => s.GetType()));
        Assert.All(["git", "github", "nuget"], scheme => Assert.True(PackageSources.IsEnabled(scheme)));
    }

    [Fact]
    public void RemovedSourceStaysRemovedAndOptionsAreKeptAcrossALoad()
    {
        PreferencesSection section = Preferences.Create(typeof(PackagePreferences));
        var prefs = (PackagePreferences)section.Instance;
        prefs.Sources.RemoveAll(s => s is GitHubSourceSettings);
        prefs.Sources.OfType<NuGetSourceSettings>().Single().Feed = "https://feed.example.test/v3/index.json";
        prefs.Sources.OfType<GitSourceSettings>().Single().Enabled = false;
        Preferences.Changed(section);

        var loaded = (PackagePreferences)Preferences.Create(typeof(PackagePreferences)).Instance;

        Assert.Equal([typeof(GitSourceSettings), typeof(NuGetSourceSettings)], loaded.Sources.Select(s => s.GetType()));
        Assert.Equal("https://feed.example.test/v3/index.json", loaded.Sources.OfType<NuGetSourceSettings>().Single().Feed);
        Assert.False(loaded.Sources.OfType<GitSourceSettings>().Single().Enabled);
        Assert.False(PackageSources.IsEnabled("github"));
        Assert.False(PackageSources.IsEnabled("git"));
        Assert.True(PackageSources.IsEnabled("nuget"));
    }
}
