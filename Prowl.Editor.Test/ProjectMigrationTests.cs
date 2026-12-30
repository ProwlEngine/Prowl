// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text.Json.Nodes;

using Prowl.Cli;
using Prowl.Echo;
using Prowl.Editor.Core;
using Prowl.Editor.Migration;
using Prowl.Editor.Migration.Releases;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Settings;
using Prowl.Runtime;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Editor.Test;

public class ProjectMigrationTests : IDisposable
{
    private readonly string _root;

    public ProjectMigrationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "ProwlMigrationTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        // Without a version, so that opening it offers every migration step.
        WriteProwlFile(null);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path.GetDirectoryName(_root)!, true); } catch { }
        GC.SuppressFinalize(this);
    }

    /// <summary>Finds the 1.0 migration step whose name starts with the given text, failing the test if there is none.</summary>
    private static int GetStepIndex<T>(string namePrefix) where T : MigrationRelease, new()
    {
        int index = Array.FindIndex(new T().Steps, s => s.Name.StartsWith(namePrefix, StringComparison.Ordinal));
        Assert.True(index >= 0, $"No {typeof(T).Name} migration step is named \"{namePrefix}...\".");
        return index;
    }

    private void WriteProwlFile(string? version, int? appliedSteps = null)
    {
        var data = new JsonObject { ["name"] = "Old", ["engine"] = "Prowl" };
        if (version != null) data["version"] = version;
        if (appliedSteps != null) data["appliedSteps"] = appliedSteps;
        File.WriteAllText(Path.Combine(_root, "Old.prowl"), data.ToJsonString());
    }

    // Every file a migration could harm, by its path in the project. The rest are caches, logs and the backups.
    private Dictionary<string, byte[]> ReadProjectFiles()
    {
        string[] generated = ["Library", "Temp", "Logs", "Backups"];
        return Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(_root, file))
            .Where(file => !generated.Contains(file.Split(Path.DirectorySeparatorChar)[0]))
            .ToDictionary(file => file, file => File.ReadAllBytes(Path.Combine(_root, file)));
    }

    /// <summary>Migrates the test's project, failing the test if a step changed or deleted a file without its original being backed up.</summary>
    /// <returns>The backup folder.</returns>
    private string Migrate(Project? project = null)
    {
        project ??= Project.Open(_root);
        Dictionary<string, byte[]> before = ReadProjectFiles();
        HashSet<string> olderBackups = Directory.Exists(project.BackupsPath) ? [.. Directory.GetDirectories(project.BackupsPath)] : [];

        ProjectMigration.Migrate(project);

        string backup = Assert.Single(Directory.GetDirectories(project.BackupsPath), folder => !olderBackups.Contains(folder));
        Dictionary<string, byte[]> after = ReadProjectFiles();
        foreach ((string file, byte[] original) in before)
        {
            if (after.TryGetValue(file, out byte[]? now) && now.AsSpan().SequenceEqual(original)) continue;
            string copy = Path.Combine(backup, file);
            Assert.True(File.Exists(copy), $"{file} was changed without being backed up. Steps must change files through MigrationContext.Write.");
            Assert.Equal(original, File.ReadAllBytes(copy));
        }
        return backup;
    }

    private string WriteAsset(string name, string content, string importer)
    {
        string path = Path.Combine(_root, "Assets", name);
        File.WriteAllText(path, content);
        MetaFile.Write(path + ".meta", MetaFile.CreateNew(importer));
        return path;
    }

    // A component as an older release saved it, its settings under their old names
    private static EchoObject OldComponent(string type, Guid id, params (string Name, EchoObject Value)[] fields)
    {
        var component = EchoObject.NewCompound();
        component["$type"] = new EchoObject($"Prowl.Runtime.{type}, Prowl.Runtime");
        component["_identifier"] = new EchoObject(id.ToString());
        foreach ((string name, EchoObject value) in fields)
            component[name] = value;
        return component;
    }

    private static string Scene(params EchoObject[] items)
    {
        var list = EchoObject.NewList();
        foreach (EchoObject item in items)
            list.ListAdd(item);
        var root = EchoObject.NewCompound();
        root["Items"] = list;
        return root.WriteToString();
    }

    private static EchoObject Item(string path) => EchoObject.ReadFromString(File.ReadAllText(path))["Items"];

    [Theory]
    [InlineData("1.0-preview.4", "1.0-preview.5")]
    [InlineData("1.0-preview.5", "1.0")]
    [InlineData("1.0", "1.0a")]
    [InlineData("1.0a", "1.0b")]
    [InlineData("1.0z", "1.0aa")]
    [InlineData("1.0b", "1.1-preview.1")]
    [InlineData("1.1", "1.1a")]
    [InlineData("1.9", "1.10")]
    [InlineData("1.10a", "2.0")]
    [InlineData("", "0.1")]
    public void EngineVersion_Orders(string older, string newer)
    {
        EngineVersion a = EngineVersion.Parse(older), b = EngineVersion.Parse(newer);
        Assert.True(a < b);
        Assert.True(b > a);
    }

    [Theory]
    [InlineData("1.0-preview.5")]
    [InlineData("1.0")]
    [InlineData("1.1a")]
    [InlineData("2.3bc-preview.12")]
    public void EngineVersion_RoundTrips(string text) => Assert.Equal(text, EngineVersion.Parse(text).ToString());

    [Theory]
    [InlineData("1")]
    [InlineData("1.0.1")]
    [InlineData("1.0-preview.0")]
    [InlineData("1.0-beta.1")]
    [InlineData("v1.0")]
    public void EngineVersion_RejectsUnknownFormats(string text) => Assert.False(EngineVersion.TryParse(text, out _));

    [Fact]
    public void Releases_AreUniqueNotNewerThanCurrent_AndHaveSteps()
    {
        IReadOnlyList<MigrationRelease> releases = ProjectMigration.Releases;
        Assert.NotEmpty(releases);
        Assert.Equal(releases.Count, releases.Select(r => r.Version).Distinct().Count());
        foreach (MigrationRelease release in releases)
        {
            Assert.True(release.Version <= Project.CurrentVersion, $"{release.Name} is newer than {Project.CurrentVersion}");
            Assert.NotEmpty(release.Steps);
        }
    }

    [Fact]
    public void UnversionedProject_MigratesToCurrent()
    {
        string scene = WriteAsset("Main.scene", Scene(OldComponent("MeshRenderer", Guid.NewGuid(), ("ShadowCasting", new EchoObject(0L)))), "Prowl.Editor.Assets.SceneImporter");
        Directory.CreateDirectory(Path.Combine(_root, "Library", "cache"));
        File.WriteAllText(Path.Combine(_root, "Library", "cache", "stale.bin"), "x");

        Project project = Project.Open(_root);
        Assert.True(project.Version.IsUnknown);
        Assert.True(project.NeedsMigration);

        Migrate(project);

        EchoObject renderer = Item(scene)[0];
        Assert.Equal(0L, renderer["shadowCasting"].LongValue);
        Assert.False(renderer.TryGet("ShadowCasting", out _));
        Assert.False(File.Exists(Path.Combine(_root, "Library", "cache", "stale.bin")));

        Project reopened = Project.Open(_root);
        Assert.Equal(Project.CurrentVersion, reopened.Version);
        Assert.False(reopened.NeedsMigration);
    }

    private string WritePackageScene(string package, bool fromSource)
    {
        string folder = Path.Combine(_root, "Packages", package);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "package.json"), $"{{ \"name\": \"{package}\", \"version\": \"1.0.0\" }}");
        if (fromSource) FolderLock.Write(folder, true, "installed", new JsonObject { ["spec"] = "fake:x", ["resolved"] = "1" });
        string scene = Path.Combine(folder, "Main.scene");
        File.WriteAllText(scene, Scene(OldComponent("MeshRenderer", Guid.NewGuid(), ("ShadowCasting", new EchoObject(0L)))));
        MetaFile.Write(scene + ".meta", MetaFile.CreateNew("SceneImporter"));
        return scene;
    }

    [Fact]
    public void PackageFromASourceKeepsItsContentButALocalPackageIsMigrated()
    {
        string held = WritePackageScene("com.acme.source", fromSource: true);
        string own = WritePackageScene("com.acme.own", fromSource: false);

        Migrate();

        Assert.True(Item(held)[0].TryGet("ShadowCasting", out _));
        Assert.Equal(0L, Item(own)[0]["shadowCasting"].LongValue);
    }

    [Fact]
    public void PartlyMigratedProject_ResumesAtTheNextStep()
    {
        string scene = WriteAsset("Main.scene", Scene(
            OldComponent("MeshRenderer", Guid.NewGuid(), ("ShadowCasting", new EchoObject(0L))),
            OldComponent("Light", Guid.NewGuid(), ("Intensity", new EchoObject(3f)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 1);

        Project project = Project.Open(_root);
        List<(MigrationRelease Release, int Index)> pending = ProjectMigration.PendingSteps(project);
        Assert.Equal(1, pending[0].Index);
        Assert.All(pending, p => Assert.True(p.Index >= 1));

        Migrate(project);

        EchoObject items = Item(scene);
        Assert.True(items[0].TryGet("ShadowCasting", out _));
        Assert.Equal(3f * Release_1_0.LegacyLight, items[1]["intensity"].FloatValue);
    }

    [Fact]
    public void CameraBackgroundDepthAndTarget_MoveBehindTheirProperties()
    {
        string scene = WriteAsset("Cam.scene", Scene(OldComponent("Camera", Guid.NewGuid(), ("Depth", new EchoObject(3L)), ("Background", new EchoObject(2L)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Camera background"));

        Migrate();

        EchoObject camera = Item(scene)[0];
        Assert.Equal(3L, camera["depth"].LongValue);
        Assert.Equal(2L, camera["background"].LongValue);
        Assert.False(camera.TryGet("Depth", out _));
    }

    [Fact]
    public void CamerasWithTheirOwnRenderingSettings_OverrideTheProjectDefaults()
    {
        string scene = WriteAsset("Cams.scene", Scene(
            OldComponent("Camera", Guid.NewGuid(), ("RenderingPath", new EchoObject(0L))),
            OldComponent("Camera", Guid.NewGuid(), ("HDR", new EchoObject(false))),
            OldComponent("Camera", Guid.NewGuid(), ("EarlyDepth", new EchoObject(1L))),
            OldComponent("Camera", Guid.NewGuid(), ("HDR", new EchoObject(true)),
                ("RenderingPath", new EchoObject(1L)),
                ("EarlyDepth", new EchoObject(0L)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Cameras that set their own"));

        Migrate();

        EchoObject cameras = Item(scene);
        for (int i = 0; i < 3; i++)
            Assert.True(cameras[i]["OverrideRendering"].BoolValue);
        Assert.False(cameras[3].TryGet("OverrideRendering", out _));
        Assert.Null(Release_1_0.CameraRenderingOverride(EchoObject.ReadFromString(File.ReadAllText(scene))));
    }

    [Fact]
    public void PrefabOverridesOnRenamedSettings_FollowTheRename()
    {
        Guid light = Guid.NewGuid(), renderer = Guid.NewGuid(), unrelated = Guid.NewGuid();
        WriteAsset("Lamp.prefab", Scene(OldComponent("Light", light), OldComponent("MeshRenderer", renderer)), "PrefabImporter");
        EchoObject Override(string path)
        {
            var entry = EchoObject.NewCompound();
            entry["Path"] = new EchoObject(path);
            entry["Value"] = new EchoObject(1f);
            return entry;
        }
        string target = Guid.NewGuid().ToString();
        string scene = WriteAsset("Main.scene", Scene(
            Override($"{target}/{light}/Color.R"),
            Override($"{target}/{renderer}/ReceiveShadows"),
            Override($"{target}/{unrelated}/Color.R")), "SceneImporter");
        WriteProwlFile("1.0-preview.5");

        Migrate();

        EchoObject items = Item(scene);
        Assert.Equal($"{target}/{light}/color.R", items[0]["Path"].StringValue);
        Assert.Equal($"{target}/{renderer}/receiveShadows", items[1]["Path"].StringValue);
        Assert.Equal($"{target}/{unrelated}/Color.R", items[2]["Path"].StringValue);
    }

    private static EchoObject Profile(params EchoObject[] components)
    {
        var values = EchoObject.NewList();
        foreach (EchoObject component in components)
            values.ListAdd(component);
        var list = EchoObject.NewCompound();
        list["$values"] = values;
        var profile = EchoObject.NewCompound();
        profile["Components"] = list;
        profile["Name"] = new EchoObject("Profile");
        return profile;
    }

    private static EchoObject VolumeComponent(string type, long? mode = null)
    {
        var component = EchoObject.NewCompound();
        component["$type"] = new EchoObject($"Prowl.Runtime.Rendering.{type}, Prowl.Runtime");
        if (mode is long value)
        {
            var parameter = EchoObject.NewCompound();
            parameter["Value"] = new EchoObject(value);
            parameter["Override"] = new EchoObject(true);
            component["Mode"] = parameter;
        }
        component["Active"] = new EchoObject(true);
        return component;
    }

    private static EchoObject[] ProfileComponents(EchoObject camera) => [.. camera["Profile"]["Components"]["$values"].List];

    private static long TonemappingMode(EchoObject camera)
        => ProfileComponents(camera).Single(c => c["$type"].StringValue.StartsWith("Prowl.Runtime.Rendering.Tonemapping,", StringComparison.Ordinal)).Get("Mode")!["Value"].LongValue;

    [Fact]
    public void CameraTonemapping_MovesIntoTheBaseProfile()
    {
        EchoObject sharedAsset = Profile();
        sharedAsset["$type"] = new EchoObject("Prowl.Runtime.Rendering.VolumeProfile, Prowl.Runtime");
        string profilePath = WriteAsset("Shared.volume", sharedAsset.WriteToString(), "CustomAssetImporter");
        Guid shared = MetaFile.Read(profilePath + ".meta").Guid;
        var sharedRef = EchoObject.NewCompound();
        sharedRef["$asset"] = new EchoObject(shared.ToString());

        string scene = WriteAsset("Main.scene", Scene(
            OldComponent("Camera", Guid.NewGuid(), ("Tonemapping", new EchoObject(0L))),
            OldComponent("Camera", Guid.NewGuid(), ("Tonemapping", new EchoObject(2L)), ("HDR", new EchoObject(false))),
            OldComponent("Camera", Guid.NewGuid(), ("Profile", Profile(VolumeComponent("Bloom")))),
            OldComponent("Camera", Guid.NewGuid(), ("Tonemapping", new EchoObject(3L)), ("Profile", Profile(VolumeComponent("Tonemapping", 5L)))),
            OldComponent("Camera", Guid.NewGuid(), ("Tonemapping", new EchoObject(5L)), ("Profile", sharedRef))), "SceneImporter");
        WriteProwlFile("1.0-preview.5");

        Migrate();

        EchoObject[] cameras = [.. Item(scene).List];
        Assert.All(cameras, c => Assert.False(c.TryGet("Tonemapping", out _)));
        Assert.Equal(1L, TonemappingMode(cameras[0]));
        Assert.False(cameras[1].TryGet("Profile", out _));
        Assert.Equal(3L, TonemappingMode(cameras[2]));
        Assert.Equal(2, ProfileComponents(cameras[2]).Length);
        Assert.Equal(5L, TonemappingMode(cameras[3]));
        Assert.Single(ProfileComponents(cameras[3]));
        Assert.Equal(shared.ToString(), cameras[4]["Profile"]["$asset"].StringValue);

        EchoObject sharedProfile = EchoObject.ReadFromString(File.ReadAllText(profilePath));
        Assert.Equal(6L, Assert.Single(sharedProfile["Components"]["$values"].List).Get("Mode")!["Value"].LongValue);

        var profile = Serializer.Deserialize<Prowl.Runtime.Rendering.VolumeProfile>(cameras[0]["Profile"])!;
        var tonemapping = profile.Get<Prowl.Runtime.Rendering.Tonemapping>()!;
        Assert.Equal(Prowl.Runtime.Rendering.TonemappingMode.ACES, tonemapping.Mode.Value);
        Assert.True(tonemapping.Mode.Override);
    }

    [Fact]
    public void CameraTonemappingOverrides_AreDropped_AndTheStepCanRunAgain()
    {
        Guid camera = Guid.NewGuid();
        WriteAsset("Rig.prefab", Scene(OldComponent("Camera", camera, ("Tonemapping", new EchoObject(1L)))), "PrefabImporter");
        EchoObject Override(string path)
        {
            var entry = EchoObject.NewCompound();
            entry["Path"] = new EchoObject(path);
            entry["Value"] = new EchoObject(4L);
            return entry;
        }
        string target = Guid.NewGuid().ToString();
        string scene = WriteAsset("Main.scene", Scene(Override($"{target}/{camera}/Tonemapping"), Override($"{target}/{camera}/HDR")), "SceneImporter");
        WriteProwlFile("1.0-preview.5");

        Migrate();
        Migration.Releases.Release_1_0.CameraTonemappingToProfile(new MigrationContext(Project.Open(_root)));

        Assert.Equal($"{target}/{camera}/HDR", Assert.Single(Item(scene).List)["Path"].StringValue);
        EchoObject rig = Item(Path.Combine(_root, "Assets", "Rig.prefab"))[0];
        Assert.Equal(2L, TonemappingMode(rig));
        Assert.Single(ProfileComponents(rig));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderWithoutAProwlFile_OpensAsANewProject(bool hasAssets)
    {
        File.Delete(Path.Combine(_root, "Old.prowl"));
        if (hasAssets) File.WriteAllText(Path.Combine(_root, "Assets", "notes.txt"), "x");
        Assert.Equal(Project.CurrentVersion.ToString(), Project.ReadVersion(_root));

        Project project = Project.Open(_root);
        Assert.False(project.NeedsMigration);

        JsonNode saved = JsonNode.Parse(File.ReadAllText(project.ProwlFilePath))!;
        Assert.Equal(Project.CurrentVersion.ToString(), (string?)saved["version"]);
        Assert.Equal(ProjectMigration.StepCount(Project.CurrentVersion), (int?)saved["appliedSteps"]);
    }

    [Fact]
    public void NewProjectOpenedWithATrailingSlash_IsNamedAfterItsFolder()
    {
        File.Delete(Path.Combine(_root, "Old.prowl"));
        Assert.Equal(Path.GetFileName(_root), Project.Open(_root + Path.DirectorySeparatorChar).Name);
    }

    [Fact]
    public void Backup_HoldsOnlyTheFilesThatChange()
    {
        WriteAsset("Main.scene", Scene(OldComponent("MeshRenderer", Guid.NewGuid(), ("ShadowCasting", new EchoObject(0L)))), "SceneImporter");
        WriteAsset("Player.cs", "class Player {}", "ScriptImporter");
        WriteAsset("Music.ogg", "x", "AudioImporter");

        string backup = Migrate();

        string[] files = [.. Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(backup, f).Replace('\\', '/'))];
        Assert.Equal(["Assets/Main.scene", "Assets/Player.cs.meta", "Old.prowl"], files.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MigratingWithoutABackup_KeepsNoOriginals()
    {
        string script = WriteAsset("Player.cs", "class Player {}", "ScriptImporter");

        Project project = Project.Open(_root);
        ProjectMigration.Migrate(project, MigrationBackupMethod.None);

        Assert.False(project.NeedsMigration);
        Assert.False(File.Exists(script + ".meta"));
        Assert.False(Directory.Exists(project.BackupsPath));
    }

    [Fact]
    public void LegacyPreviewProject_NeedsMigration()
    {
        WriteProwlFile("preview-5");
        Project project = Project.Open(_root);
        Assert.Equal(EngineVersion.Parse("1.0-preview.5"), project.Version);
        Assert.True(project.NeedsMigration);
        Assert.False(project.IsFromNewerEngine);
    }

    [Theory]
    [InlineData("99.0", null)]
    [InlineData("1.0", 99)]
    public void NewerProject_IsRefusedAndLeftAlone(string version, int? appliedSteps)
    {
        WriteProwlFile(version, appliedSteps);
        string before = File.ReadAllText(Path.Combine(_root, "Old.prowl"));

        Project project = Project.Open(_root);
        Assert.True(project.IsFromNewerEngine);
        Assert.False(project.NeedsMigration);
        Assert.Throws<InvalidOperationException>(() => Migrate(project));
        Assert.Equal(before, File.ReadAllText(Path.Combine(_root, "Old.prowl")));
    }

    [Fact]
    public void UnreadableProwlFile_IsRefusedNotTakenForUnversioned()
    {
        string path = Path.Combine(_root, "Old.prowl");
        File.WriteAllText(path, "{ \"name\": \"Old\", \"version\": \"1.0\", \"appliedS");

        Assert.Throws<InvalidOperationException>(() => Project.Open(_root));
        Assert.StartsWith("{ \"name\"", File.ReadAllText(path));
    }

    // Two scenes the step that scales light intensities changes, so converting either one twice would show.
    private (string First, string Second) WriteLightScenes()
    {
        string first = WriteAsset("A.scene", Scene(OldComponent("Light", Guid.NewGuid(), ("intensity", new EchoObject(3f)))), "SceneImporter");
        string second = WriteAsset("B.scene", Scene(OldComponent("Light", Guid.NewGuid(), ("intensity", new EchoObject(3f)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Light, ambient and fog intensities"));
        return (first, second);
    }

    [Theory]
    [InlineData(MigrationBackupMethod.Minimal)]
    [InlineData(MigrationBackupMethod.None)]
    public void FailedMigration_LeavesTheProjectAsItWas(MigrationBackupMethod method)
    {
        (string first, string second) = WriteLightScenes();
        File.WriteAllText(second, "{ \"Items\": [ {"); // Cut off partway
        WriteAsset("Player.cs", "class Player {}", "ScriptImporter");
        Project project = Project.Open(_root);
        Dictionary<string, byte[]> before = ReadProjectFiles();

        var error = Assert.Throws<InvalidOperationException>(() => ProjectMigration.Migrate(project, method));

        Assert.Contains("B.scene", error.Message);
        Assert.Equal(before, ReadProjectFiles());
        Assert.False(Directory.Exists(project.BackupsPath));
        Assert.True(project.NeedsMigration);

        File.Delete(second);
        Migrate();
        Assert.Equal(3f * Release_1_0.LegacyLight, Item(first)[0]["intensity"].FloatValue);
    }

    /// <summary>Leaves the project as if the editor was killed partway through a migration, with one scene converted, one script meta deleted and one file created.</summary>
    /// <returns>The project's files before the migration.</returns>
    private Dictionary<string, byte[]> CutShortMigration(string scene)
    {
        string script = WriteAsset("Player.cs", "class Player {}", "ScriptImporter");
        Project project = Project.Open(_root);
        Dictionary<string, byte[]> before = ReadProjectFiles();

        MigrationBackup backup = MigrationBackup.Start(project);
        backup.Write(scene, () => File.WriteAllText(scene, "converted"));
        backup.Write(script + ".meta", () => File.Delete(script + ".meta"));
        string created = Path.Combine(_root, "Assets", "New.scene");
        backup.Write(created, () => File.WriteAllText(created, "created"));
        backup.Write(created, () => File.WriteAllText(created, "changed by a later step"));
        return before;
    }

    [Fact]
    public void MigrationCutShort_IsUndoneWhenTheProjectIsOpened()
    {
        (string first, _) = WriteLightScenes();
        Dictionary<string, byte[]> before = CutShortMigration(first);

        Project project = Project.Open(_root);

        Assert.Equal(before, ReadProjectFiles());
        Assert.False(Directory.Exists(project.BackupsPath));
        Migrate(project);
        Assert.Equal(3f * Release_1_0.LegacyLight, Item(first)[0]["intensity"].FloatValue);
    }

    [Fact]
    public void FileEditedAfterAMigrationWasCutShort_IsKeptBesideTheBackup()
    {
        (string first, _) = WriteLightScenes();
        Dictionary<string, byte[]> before = CutShortMigration(first);
        File.WriteAllText(first, "edited");

        Project project = Project.Open(_root);

        Assert.Equal(before, ReadProjectFiles());
        string kept = Assert.Single(Directory.GetFiles(project.BackupsPath, "*", SearchOption.AllDirectories));
        Assert.Equal("A.scene", Path.GetFileName(kept));
        Assert.Equal("edited", File.ReadAllText(kept));
    }

    [Fact]
    public void MigrationCutShortWhileWritingAFile_IsUndone()
    {
        (string first, string second) = WriteLightScenes();
        Project project = Project.Open(_root);
        Dictionary<string, byte[]> before = ReadProjectFiles();
        MigrationBackup backup = MigrationBackup.Start(project);
        backup.Write(first, () => File.WriteAllText(first, "half of a conv"));

        // Without the line that records the finished write, and with part of the line for a file that was not touched yet
        string journal = Path.Combine(backup.Folder, MigrationBackup.JournalName);
        File.WriteAllText(journal, File.ReadAllLines(journal)[0] + $"\ncreated||{Path.GetRelativePath(_root, second)}");

        Project.Open(_root);

        Assert.Equal(before, ReadProjectFiles());
    }

    [Fact]
    public void UndoCutShort_KeepsTheEditedFileTheFirstTrySaved()
    {
        (string first, _) = WriteLightScenes();
        Dictionary<string, byte[]> before = CutShortMigration(first);
        string backup = Assert.Single(Directory.GetDirectories(Path.Combine(_root, "Backups")));
        string saved = Path.Combine(backup + "_edited", "Assets", "A.scene");
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllText(saved, "edited");
        File.WriteAllText(first, "ed"); // Neither the original nor what the migration wrote

        Project.Open(_root);

        Assert.Equal(before, ReadProjectFiles());
        Assert.Equal("edited", File.ReadAllText(saved));
    }

    [Fact]
    public void OpeningAProjectAnotherEditorIsMigrating_IsRefusedWithoutDisturbingIt()
    {
        (string first, _) = WriteLightScenes();
        Project project = Project.Open(_root);
        CutShortMigration(first);
        string journal = Path.Combine(Assert.Single(Directory.GetDirectories(project.BackupsPath)), MigrationBackup.JournalName);
        using (ProjectMigration.Lock(project))
        using (File.Open(journal, FileMode.Append, FileAccess.Write, FileShare.None)) // Fails the test if it is read
        {
            var error = Assert.Throws<InvalidOperationException>(() => Project.Open(_root));
            Assert.Contains("another editor", error.Message);
        }
        Assert.Equal("converted", File.ReadAllText(first));
    }

    [Fact]
    public void RenamedProwlFile_IsUpdatedInPlace()
    {
        string renamed = Path.Combine(_root, "New.prowl");
        File.Move(Path.Combine(_root, "Old.prowl"), renamed);

        Migrate();

        Assert.Equal([renamed], Directory.GetFiles(_root, "*.prowl"));
        Project reopened = Project.Open(_root);
        Assert.False(reopened.NeedsMigration);
        Assert.Equal("Old", reopened.Name);
    }

    [Fact]
    public void EditorArguments_ChooseTheBackup()
    {
        Program.ReadArguments(["--migrate"]);
        Assert.Equal(MigrationBackupMethod.Minimal, Program.Migrate);
        Program.ReadArguments(["--migrate", "--no-backup"]);
        Assert.Equal(MigrationBackupMethod.None, Program.Migrate);
        Program.ReadArguments([]);
        Assert.Null(Program.Migrate);
    }

    [Fact]
    public void MigrationCutShortAfterChangingTheVersion_IsNotUndone()
    {
        (string first, _) = WriteLightScenes();
        CutShortMigration(first);
        WriteProwlFile("1.0", ProjectMigration.StepCount(Project.CurrentVersion));

        Project project = Project.Open(_root);

        Assert.False(project.NeedsMigration);
        Assert.Equal("converted", File.ReadAllText(first));
    }

    [Fact]
    public void UndoListingAFileOutsideTheProject_ChangesNothing()
    {
        (string first, _) = WriteLightScenes();
        CutShortMigration(first);
        string outside = _root + ".txt";
        File.WriteAllText(outside, "not part of the project");
        string backup = Assert.Single(Directory.GetDirectories(Path.Combine(_root, "Backups")));
        File.AppendAllText(Path.Combine(backup, MigrationBackup.JournalName), $"created||../{Path.GetFileName(outside)}\n");

        var error = Assert.Throws<InvalidOperationException>(() => Project.Open(_root));

        Assert.Contains(backup, error.Message);
        Assert.Equal("not part of the project", File.ReadAllText(outside));
        Assert.Equal("converted", File.ReadAllText(first));
        Assert.True(File.Exists(Path.Combine(backup, MigrationBackup.JournalName)));
    }

    [Fact]
    public void FileThatCannotBePutBack_KeepsTheOriginalsForTheNextTry()
    {
        (string first, _) = WriteLightScenes();
        Dictionary<string, byte[]> before = CutShortMigration(first);
        File.Delete(first);
        Directory.CreateDirectory(first); // In the way on every platform, unlike a read-only file

        var error = Assert.Throws<InvalidOperationException>(() => Project.Open(_root));
        Directory.Delete(first);
        Assert.Contains("A.scene", error.Message);

        Project.Open(_root);
        Assert.Equal(before, ReadProjectFiles());
    }

    [Fact]
    public void RestoredBackup_CanBeMigratedAgain()
    {
        (string first, string second) = WriteLightScenes();
        string backup = Migrate();

        foreach (string file in Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(_root, Path.GetRelativePath(backup, file)), overwrite: true);
        Assert.Equal(3f, Item(first)[0]["intensity"].FloatValue);
        Migrate();

        Assert.Equal(3f * Release_1_0.LegacyLight, Item(first)[0]["intensity"].FloatValue);
        Assert.Equal(3f * Release_1_0.LegacyLight, Item(second)[0]["intensity"].FloatValue);
    }

    [Fact]
    public void StartupProject_IsOnlyMigratedWhenAsked()
    {
        WriteLightScenes();
        Project.Open(_root); // Creates the project's folders
        Dictionary<string, byte[]> before = ReadProjectFiles();

        StartupProject refused = StartupProject.Open(_root, migrate: null);
        Assert.Equal(StartupProjectState.NeedsMigration, refused.State);
        Assert.Equal(CliProtocol.NeedsMigrationExitCode, refused.ExitCode);
        Assert.Null(refused.Project);
        Assert.Contains("--migrate", refused.Error);
        Assert.Equal(before, ReadProjectFiles());

        StartupProject migrated = StartupProject.Open(_root, MigrationBackupMethod.Minimal);
        Assert.Equal(StartupProjectState.Ready, migrated.State);
        Assert.False(migrated.Project!.NeedsMigration);
        Assert.Single(Directory.GetDirectories(migrated.Project.BackupsPath));
    }

    [Fact]
    public void StartupProjectThatCannotBeUsed_SaysWhy()
    {
        (_, string second) = WriteLightScenes();
        File.WriteAllText(second, "{ \"Items\": [ {"); // Cut off partway
        StartupProject broken = StartupProject.Open(_root, MigrationBackupMethod.None);
        WriteProwlFile("99.0");
        StartupProject newer = StartupProject.Open(_root, MigrationBackupMethod.None);
        StartupProject missing = StartupProject.Open(Path.Combine(_root, "Nowhere"), MigrationBackupMethod.None);

        Assert.Equal(
            [StartupProjectState.MigrationFailed, StartupProjectState.FromNewerVersion, StartupProjectState.CannotOpen],
            [broken.State, newer.State, missing.State]);
        Assert.Contains("B.scene", broken.Error);
        Assert.All([broken, newer, missing], startup =>
        {
            Assert.Null(startup.Project);
            Assert.Equal(1, startup.ExitCode);
            Assert.NotEmpty(startup.Error);
        });
    }

    [Fact]
    public void ProjectBeingMigrated_IsRefused()
    {
        Project project = Project.Open(_root);
        using (ProjectMigration.Lock(project))
            Assert.Throws<InvalidOperationException>(() => ProjectMigration.Migrate(project));
        Assert.True(Project.Open(_root).NeedsMigration);

        Migrate(project);
    }

    [Fact]
    public void ProjectMigratedByAnotherEditorSinceItWasOpened_IsNotMigratedAgain()
    {
        string scene = WriteAsset("A.scene", Scene(OldComponent("Light", Guid.NewGuid(), ("intensity", new EchoObject(3f)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Light, ambient and fog intensities"));
        Project openedEarlier = Project.Open(_root);
        Migrate();
        string migrated = File.ReadAllText(scene);

        ProjectMigration.Migrate(openedEarlier);

        Assert.Equal(migrated, File.ReadAllText(scene));
        Assert.False(openedEarlier.NeedsMigration);
    }

    [Fact]
    public void UnrecognizedVersion_FailsToOpen()
    {
        WriteProwlFile("banana");
        Assert.Throws<InvalidOperationException>(() => Project.Open(_root));
    }

    [Fact]
    public void TextureMetas_MoveMasksAndSpritesOntoTheNewTypes_AndKeepTheirSize()
    {
        string mask = WriteAsset("Mask.png", "", "TextureImporter");
        string sheet = WriteAsset("Sheet.png", "", "TextureImporter");
        string limited = WriteAsset("Limited.png", "", "TextureImporter");
        WriteSettings(mask, s => s["textureType"] = new EchoObject(2));
        WriteSettings(sheet, s => { EchoObject sprite = EchoObject.NewCompound(); sprite["Mode"] = new EchoObject(2L); s["sprite"] = sprite; });
        WriteSettings(limited, s => { s["textureType"] = new EchoObject(0); s["maxSize"] = new EchoObject(512); });

        Migrate();

        EchoObject maskSettings = MetaFile.Read(mask + ".meta").Settings!;
        Assert.Equal(0, maskSettings["textureType"].IntValue);
        Assert.False(maskSettings["srgb"].BoolValue);
        Assert.Equal(16384, maskSettings["maxSize"].IntValue);
        Assert.Equal(3, MetaFile.Read(sheet + ".meta").Settings!["textureType"].IntValue);
        Assert.Equal(512, MetaFile.Read(limited + ".meta").Settings!["maxSize"].IntValue);

        EchoObject again = MetaFile.Read(mask + ".meta").Settings!;
        Assert.Null(Migration.Releases.Release_1_0.TextureImportTypes(mask, again));
    }

    [Fact]
    public void TextureMetas_WithoutSettings_AndLightmapPages_AreMigrated()
    {
        string bare = WriteAsset("Bare.png", "", "TextureImporter");
        Directory.CreateDirectory(Path.Combine(_root, "Assets", "Main_lightmaps"));
        string page = WriteAsset(Path.Combine("Main_lightmaps", "Lightmap-0.png"), "", "TextureImporter");
        MetaFileData meta = MetaFile.Read(bare + ".meta");
        meta.Settings = null;
        MetaFile.Write(bare + ".meta", meta);

        Migrate();

        Assert.Equal(16384, MetaFile.Read(bare + ".meta").Settings!["maxSize"].IntValue);
        Assert.Equal(7, MetaFile.Read(page + ".meta").Settings!["textureType"].IntValue);
    }

    private string WriteMaterial(string name, EchoObject material) => WriteAsset(name, material.WriteToString(), "MaterialImporter");

    private static Material ReadMaterial(string path) => Serializer.Deserialize<Material>(EchoObject.ReadFromString(File.ReadAllText(path)))!;

    private static Guid GuidOf(DefaultShader shader) => BuiltInAssets.GuidFor(shader);

    // A material as a release before OpenPBR saved it, its values set under the old names, saved before overrides were tracked
    private static EchoObject OldMaterial(DefaultShader shader, Action<Material> set, SurfaceSettings? surface = null)
    {
        Material material = new(Shader.LoadDefault(shader));
        if (surface != null) material.Surface = surface;
        set(material);
        material.Overrides.Clear();
        return WithLegacyMaterialFieldNames(Serializer.Serialize(material));
    }

    /// <summary>Renames every material's Properties and Overrides back to the _properties and _overrides that releases before 1.0 saved.</summary>
    private static EchoObject WithLegacyMaterialFieldNames(EchoObject echo)
    {
        if (echo.TagType == EchoType.List)
        {
            foreach (EchoObject item in echo.List) WithLegacyMaterialFieldNames(item);
        }
        else if (echo.TagType == EchoType.Compound)
        {
            bool isMaterial = echo.TryGet("$type", out EchoObject? type)
                ? type.StringValue.StartsWith("Prowl.Runtime.Resources.Material,", StringComparison.Ordinal)
                : echo.Contains("_shader");
            if (isMaterial)
            {
                if (echo.Contains("Properties")) echo.Rename("Properties", "_properties");
                if (echo.Contains("Overrides")) echo.Rename("Overrides", "_overrides");
            }
            foreach (EchoObject child in echo.GetAllTags().ToList()) WithLegacyMaterialFieldNames(child);
        }
        return echo;
    }

    // Saved by a release before Graphite: keyed dictionaries and no overrides
    private static string PreGraphiteMaterial(string shader, string textures) => $$"""
        {
          "$id": 1,
          "$type": "Prowl.Runtime.Resources.Material, Prowl.Runtime, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
          "_shader": { "$asset": "{{BuiltInAssets.DeterministicGuid($"$Default:Shader/{shader}")}}" },
          "_properties": {
            "$id": 2,
            "_colors": { "_MainColor": { "R": 1F, "G": 0.5F, "B": 0.25F, "A": 0.5F } },
            "_floats": { "_Metallic": 0.8F, "_Anisotropy": 0.3F },
            "_textures": { {{textures}} }
          },
          "Name": "Old"
        }
        """;

    [Fact]
    public void MigrationLiterals_MatchTheBuiltInAssets()
    {
        Assert.Equal(GuidOf(DefaultShader.Lit), Release_1_0.s_litShader);
        Assert.Equal(GuidOf(DefaultShader.Unlit), Release_1_0.s_unlitShader);
        Assert.Equal(new[] { GuidOf(DefaultShader.ProceduralSky), GuidOf(DefaultShader.CubemapSky), GuidOf(DefaultShader.PanoramaSky), GuidOf(DefaultShader.SixSidedSky) },
            Release_1_0.s_exposedSkyShaders);
        Assert.Equal(new[] { BuiltInAssets.GuidFor(DefaultTexture.White), BuiltInAssets.GuidFor(DefaultTexture.Gray18), BuiltInAssets.GuidFor(DefaultTexture.Normal),
            BuiltInAssets.DeterministicGuid("$Default:Texture/Surface"), BuiltInAssets.GuidFor(DefaultTexture.Emission) }, Release_1_0.s_placeholderTextures);
        Assert.Equal(17, Release_1_0.s_legacyShaders.Count);
        foreach ((Guid guid, (string name, _)) in Release_1_0.s_legacyShaders)
            Assert.Equal(BuiltInAssets.DeterministicGuid($"$Default:Shader/{name}"), guid);
    }

    [Fact]
    public void LitMaterialFromBeforeOpenPbr_MovesItsValuesOntoTheNewNames()
    {
        Texture2D grid = Texture2D.LoadDefault(DefaultTexture.Grid)!;
        string path = WriteMaterial("Old.mat", OldMaterial(DefaultShader.Lit, m =>
        {
            m.SetColor("_MainColor", new Color(0.5f, 0.4f, 0.3f, 0.6f));
            m.SetFloat("_Roughness", 0.2f);
            m.SetFloat("_Metallic", 0.7f);
            m.SetInt("_Emission", 1);
            m.SetFloat("_EmissionIntensity", 3f);
            m.SetTexture("_MainTex", grid);
            m.SetVector("_MainTex_ST", new Float4(2, 3, 0.5f, 0.25f));
            m.SetTexture("_SurfaceTex", grid);
            m.SetInt("_SurfaceTexUV", 1);
            m.SetTexture("_OcclusionTex", grid);
            m.SetFloat("_OcclusionStrength", 0.35f);
            m.SetFloat("_Custom", 4f);
        }, new SurfaceSettings(SurfaceType.Cutout)));

        Migrate();

        Material material = ReadMaterial(path);
        Assert.Equal(new Color(0.5f, 0.4f, 0.3f, 0.6f), material.GetColor("base_color"));
        Assert.Equal(0.2f, material.GetFloat("specular_roughness"));
        Assert.Equal(0.7f, material.GetFloat("base_metalness"));
        Assert.Equal(0.6f, material.GetFloat("geometry_opacity"));
        Assert.Equal(3f * Release_1_0.LegacyLuminance, material.GetFloat("emission_luminance"));
        Assert.Equal(Color.White, material.GetColor("emission_color"));
        Assert.False(material.IsOverridden("_Roughness"));
        Assert.False(material.IsOverridden("_Emission"));
        Assert.False(material.Properties.HasFloat("_EmissionIntensity"));

        Assert.Equal(grid.AssetID, material.GetTexture("base_color_map")!.AssetID);
        Assert.Equal(new Float4(2, 3, 0.5f, 0.25f), material.GetTextureScaleOffset("base_color_map"));
        Assert.Equal(grid.AssetID, material.GetTexture("geometry_opacity_map")!.AssetID);
        Assert.Equal(3, material.GetTextureChannel("geometry_opacity_map"));
        Assert.Equal(new Float4(2, 3, 0.5f, 0.25f), material.GetTextureScaleOffset("geometry_opacity_map"));
        Assert.Equal(1, material.GetTextureChannel("specular_roughness_map"));
        Assert.Equal(2, material.GetTextureChannel("base_metalness_map"));
        Assert.Equal(1, material.GetTextureUVSet("specular_roughness_map"));
        Assert.Equal(1, material.GetTextureUVSet("base_metalness_map"));
        Assert.Equal(grid.AssetID, material.GetTexture("ambient_occlusion_map")!.AssetID);
        Assert.Equal(0.35f, material.GetFloat("ambient_occlusion_map_strength"));
        Assert.False(material.Properties.HasFloat("_OcclusionStrength"));
        Assert.Null(material.Properties.GetTexture("_MainTex"));
        Assert.Null(material.Properties.GetTexture("_SurfaceTex"));
        Assert.False(material.Properties.HasVector4("_MainTex_ST"));

        // A value saved before overrides were tracked stays set beside the moved ones
        Assert.True(material.IsOverridden("_Custom"));
        Assert.Equal(4f, material.GetFloat("_Custom"));
    }

    [Fact]
    public void UnlitMaterialWithoutALuminance_TakesTheLegacyOne_AndOneWithItKeepsIt()
    {
        string old = WriteMaterial("Old.mat", OldMaterial(DefaultShader.Unlit, m => m.SetColor("_MainColor", new Color(0.1f, 0.2f, 0.3f, 1f))));
        string set = WriteMaterial("Set.mat", OldMaterial(DefaultShader.Unlit, m => m.SetFloat("emission_luminance", 500f)));

        Migrate();

        Material oldMaterial = ReadMaterial(old);
        Assert.Equal(Release_1_0.LegacyLuminance, oldMaterial.GetFloat("emission_luminance"));
        Assert.Equal(new Color(0.1f, 0.2f, 0.3f, 1f), oldMaterial.GetColor("base_color"));
        Assert.False(oldMaterial.Properties.HasFloat("geometry_opacity"));
        Assert.Equal(500f, ReadMaterial(set).GetFloat("emission_luminance"));
    }

    [Theory]
    [InlineData("StandardCutoutDoubleSided", DefaultShader.Lit, SurfaceType.Cutout, SurfaceCull.Off)]
    [InlineData("StandardTransparent", DefaultShader.Lit, SurfaceType.Transparent, SurfaceCull.Back)]
    [InlineData("UnlitDoubleSided", DefaultShader.Unlit, SurfaceType.Opaque, SurfaceCull.Off)]
    public void MaterialOfAShaderFromBeforeGraphite_MovesOntoLitOrUnlit(string oldShader, DefaultShader expected, SurfaceType type, SurfaceCull cull)
    {
        string path = WriteAsset("Old.mat", PreGraphiteMaterial(oldShader, ""), "MaterialImporter");

        Migrate();

        Material loaded = ReadMaterial(path);
        Assert.Same(Shader.LoadDefault(expected), loaded.Shader);
        Assert.Equal(new SurfaceSettings(type, SurfaceBlend.Alpha, cull), loaded.Surface);
        Assert.Equal(new Color(1f, 0.5f, 0.25f, 0.5f), loaded.GetColor("base_color"));
    }

    [Fact]
    public void LitMaterialWithOnlyANormalMap_KeepsTheMap()
    {
        string normal = BuiltInAssets.GuidFor(DefaultTexture.Grid).ToString();
        string path = WriteAsset("Normal.mat", PreGraphiteMaterial("Standard", $"\"_NormalTex\": {{ \"$asset\": \"{normal}\" }}")
            .Replace("\"_colors\": { \"_MainColor\": { \"R\": 1F, \"G\": 0.5F, \"B\": 0.25F, \"A\": 0.5F } },", "")
            .Replace("\"_Metallic\": 0.8F, ", ""), "MaterialImporter");

        Migrate();

        Material material = ReadMaterial(path);
        Assert.Equal(normal, material.GetTexture("geometry_normal_map")!.AssetID.ToString());
        Assert.Null(material.Properties.GetTexture("_NormalTex"));
    }

    [Fact]
    public void MaterialFromBeforeGraphite_DropsPlaceholders_AndTurnsEmissionOnForAnEmissionMap()
    {
        string white = BuiltInAssets.GuidFor(DefaultTexture.White).ToString();
        string grid = BuiltInAssets.GuidFor(DefaultTexture.Grid).ToString();
        string path = WriteAsset("Old.mat", PreGraphiteMaterial("StandardAnisotropic",
            $"\"_MainTex\": {{ \"$asset\": \"{white}\" }}, \"_EmissionTex\": {{ \"$asset\": \"{grid}\" }}"), "MaterialImporter");
        string plain = WriteAsset("Plain.mat", PreGraphiteMaterial("Standard", ""), "MaterialImporter");

        Migrate();

        Material material = ReadMaterial(path);
        Assert.Null(material.Properties.GetTexture("base_color_map"));
        Assert.Null(material.Properties.GetTexture("_MainTex"));
        Assert.Equal(grid, material.GetTexture("emission_color_map")!.AssetID.ToString());
        Assert.Equal(Release_1_0.LegacyLuminance, material.GetFloat("emission_luminance"));
        Assert.False(material.Properties.HasFloat("base_metalness"));
        float ratio = 0.7f / 1.3f;
        Assert.Equal(1f - ratio * ratio, material.GetFloat("specular_roughness_anisotropy"), 5);
        Assert.False(material.Properties.HasFloat("_Anisotropy"));
        Assert.False(material.Properties.HasFloat("tangent_rotation"));

        Material standard = ReadMaterial(plain);
        Assert.False(standard.Properties.HasFloat("_Anisotropy"));
        Assert.False(standard.Properties.HasFloat("specular_roughness_anisotropy"));
        Assert.False(standard.Properties.HasFloat("base_metalness"));
        Assert.False(standard.Properties.HasFloat("emission_luminance"));
    }

    [Fact]
    public void LitAnisotropy_KeepsItsStretch_DirectionMapAndBitangentAxis()
    {
        Texture2D grid = Texture2D.LoadDefault(DefaultTexture.Grid)!;
        string path = WriteMaterial("Brushed.mat", OldMaterial(DefaultShader.Lit, m =>
        {
            m.SetFloat("_Anisotropy", -0.5f);
            m.SetTexture("_AnisoDirectionMap", grid);
            m.SetVector("_AnisoDirectionMap_ST", new Float4(2, 2, 0, 0));
        }));

        Migrate();

        Material material = ReadMaterial(path);
        Assert.Equal(8f / 9f, material.GetFloat("specular_roughness_anisotropy"), 5);
        Assert.Equal(MathF.PI * 0.5f, material.GetFloat("tangent_rotation"), 5);
        Assert.Equal(grid.AssetID, material.GetTexture("geometry_tangent_map")!.AssetID);
        Assert.Equal(new Float4(2, 2, 0, 0), material.GetTextureScaleOffset("geometry_tangent_map"));
        Assert.False(material.Properties.HasFloat("_Anisotropy"));
        Assert.Null(material.Properties.GetTexture("_AnisoDirectionMap"));
    }

    [Fact]
    public void SkyMaterials_TakeTheirNewNames()
    {
        string sky = WriteMaterial("Sky.mat", OldMaterial(DefaultShader.PanoramaSky, m => m.SetFloat("_Exposure", 2f)));
        string cubemap = WriteMaterial("Cubemap.mat", OldMaterial(DefaultShader.CubemapSky, m => m.SetFloat("_Rotation", 90f)));
        string procedural = WriteMaterial("Procedural.mat", OldMaterial(DefaultShader.ProceduralSky, m => m.SetFloat("_Exposure", 3f)));

        Migrate();

        Material skyMaterial = ReadMaterial(sky);
        Assert.Equal(2f * Release_1_0.LegacyLuminance, skyMaterial.GetFloat("intensity"));
        Assert.False(skyMaterial.Properties.HasFloat("_Exposure"));
        Assert.Equal(Release_1_0.LegacyLuminance, ReadMaterial(cubemap).GetFloat("intensity"));
        Assert.Equal(3f, ReadMaterial(procedural).GetFloat("intensity"));
    }

    private static EchoObject OldScene(SceneEnvironment environment, params EchoObject[] items)
    {
        EchoObject scene = EchoObject.ReadFromString(Scene(items));
        scene["$type"] = new EchoObject("Prowl.Runtime.Resources.Scene, Prowl.Runtime");
        scene["Environment"] = WithLegacyMaterialFieldNames(Serializer.Serialize(environment));
        return scene;
    }

    private static SceneEnvironment ReadEnvironment(string scene)
        => Serializer.Deserialize<SceneEnvironment>(EchoObject.ReadFromString(File.ReadAllText(scene))["Environment"])!;

    [Fact]
    public void SceneEnvironment_AndItsInlineSkyMaterial_CarryOntoPhysicalUnits()
    {
        var uniform = new SceneEnvironment();
        uniform.Ambient.Mode = AmbientMode.Uniform;
        uniform.Ambient.Intensity = 2f;
        uniform.SkyMaterial!.SetFloat("_Exposure", 1.5f);
        string uniformScene = WriteAsset("Uniform.scene", OldScene(uniform).WriteToString(), "SceneImporter");

        var sky = new SceneEnvironment();
        sky.Ambient.Intensity = 2f;
        EchoObject withoutFog = OldScene(sky);
        withoutFog["Environment"].Remove("Fog");
        string skyScene = WriteAsset("Sky.scene", withoutFog.WriteToString(), "SceneImporter");

        Migrate();

        SceneEnvironment migrated = ReadEnvironment(uniformScene);
        Assert.Equal(2f * Release_1_0.LegacyLuminance, migrated.Ambient.Intensity);
        Assert.Equal(Release_1_0.LegacyLuminance, migrated.Fog.Intensity);
        Assert.Equal(1.5f, migrated.SkyMaterial!.GetFloat("intensity"));
        Assert.False(migrated.SkyMaterial.Properties.HasFloat("_Exposure"));

        SceneEnvironment skyLit = ReadEnvironment(skyScene);
        Assert.Equal(2f, skyLit.Ambient.Intensity);
        Assert.Equal(Release_1_0.LegacyLuminance, skyLit.Fog.Intensity);
        Assert.Equal(new SceneEnvironment().Fog.Density, skyLit.Fog.Density);
    }

    private static EchoObject Override(string path, EchoObject value)
    {
        var entry = EchoObject.NewCompound();
        entry["Path"] = new EchoObject(path);
        entry["Value"] = value;
        return entry;
    }

    [Fact]
    public void LightIntensities_AndTheirPrefabOverrides_CarryOntoPhysicalUnits()
    {
        Guid source = Guid.NewGuid(), other = Guid.NewGuid();
        EchoObject instance = OldComponent("Light", Guid.NewGuid(), ("intensity", new EchoObject(2f)));
        instance["_prefabTemplateIdentity"] = new EchoObject(source.ToString());
        string target = Guid.NewGuid().ToString();
        string scene = WriteAsset("Main.scene", Scene(
            instance,
            Override($"{target}/{source}/intensity", new EchoObject(4f)),
            Override($"{target}/{source}/range", new EchoObject(4f)),
            Override($"{target}/{other}/intensity", new EchoObject(4f))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 4);

        Migrate();

        EchoObject items = Item(scene);
        Assert.Equal(2f * Release_1_0.LegacyLight, items[0]["intensity"].FloatValue);
        Assert.Equal(4f * Release_1_0.LegacyLight, items[1]["Value"].FloatValue);
        Assert.Equal(4f, items[2]["Value"].FloatValue);
        Assert.Equal(4f, items[3]["Value"].FloatValue);

        var light = (Light)Serializer.Deserialize<Component>(items[0])!;
        Assert.Equal(2f * Release_1_0.LegacyLight, light.Intensity);
    }

    private static EchoObject BakedScene(float lightmapScale)
    {
        var scene = new Scene(SceneMode.Edit);
        scene.Lighting.ProbePositions = [Float3.Zero];
        scene.Lighting.ProbeSH = [new SphericalHarmonicsL2 { C0 = new Float3(1f, 2f, 3f), C8 = new Float3(0.5f, 0.5f, 0.5f) }];
        scene.Lighting.LightmapScale = lightmapScale;
        return LegacyScene(scene);
    }

    // A scene as engines before SceneContent saved it: the live scene itself, with a flat serializeObj array.
    internal static EchoObject LegacyScene(Scene scene)
    {
        EchoObject echo = scene.ActiveSection.CaptureTree();
        scene.Dispose();
        echo["$type"] = new EchoObject("Prowl.Runtime.Resources.Scene, Prowl.Runtime");
        echo["serializeObj"] = echo["Objects"].Clone();
        echo.Remove("Objects");
        echo["BakedLighting"] = echo["Lighting"].Clone();
        echo.Remove("Lighting");
        return echo;
    }

    private static SceneLighting LightingOf(EchoObject scene)
        => Serializer.Deserialize<SceneLighting>(scene.TryGet("Lighting", out EchoObject? lighting) ? lighting! : scene["BakedLighting"])!;

    [Fact]
    public void BakesFromBeforePhysicalLight_KeepTheirLook_AndOnlyUnscaledPhysicalOnesNeedARebake()
    {
        EchoObject old = BakedScene(1f);
        old["BakedLighting"].Remove("LightmapScale");
        string oldPath = WriteAsset("Old.scene", old.WriteToString(), "SceneImporter");

        EchoObject unscaled = BakedScene(1f);
        unscaled["BakedLighting"].Remove("LightmapScale");
        Assert.True(Release_1_0.NeedsRebake(unscaled));
        WriteAsset("Unscaled.scene", unscaled.WriteToString(), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 6);

        Migrate();

        EchoObject migrated = EchoObject.ReadFromString(File.ReadAllText(oldPath));
        Assert.False(Release_1_0.NeedsRebake(migrated));
        SceneLighting lighting = LightingOf(migrated);
        Assert.Equal(Release_1_0.LegacyLuminance, lighting.LightmapScale);
        Assert.Equal(new Float3(1f, 2f, 3f) * Release_1_0.LegacyLuminance, lighting.ProbeSH[0].C0);
        Assert.Equal(new Float3(0.5f, 0.5f, 0.5f) * Release_1_0.LegacyLuminance, lighting.ProbeSH[0].C8);
        Assert.Equal(Float3.Zero, lighting.ProbePositions[0]);

        Assert.False(Release_1_0.NeedsRebake(BakedScene(3f)));
        Assert.False(Release_1_0.NeedsRebake(LegacyScene(new Scene(SceneMode.Edit))));
    }

    [Fact]
    public void LegacyScenes_BecomeSceneContent_WithTheSameObjectsAndIdentifiers()
    {
        var world = new Scene(SceneMode.Edit);
        var parent = new GameObject("Parent");
        var child = new GameObject("Child");
        child.SetParent(parent);
        world.Add(parent);
        world.Lighting.LightmapScale = 2f;
        world.LightmapBake.Bounces = 5;
        (string, Guid)[] stored = [("Child", child.Identifier), ("Parent", parent.Identifier)];
        string scene = WriteAsset("Main.scene", LegacyScene(world).WriteToString(), "SceneImporter");

        EchoObject holder = EchoObject.NewCompound();
        holder["$type"] = new EchoObject("Prowl.Runtime.Resources.SceneAsset, Prowl.Runtime");
        holder["Placements"] = EchoObject.NewCompound();
        holder["Placements"]["$type"] = new EchoObject("System.Collections.Generic.Dictionary`2[[System.Guid, System.Private.CoreLib],[Prowl.Runtime.Resources.Scene+LightmapPlacement, Prowl.Runtime]], System.Private.CoreLib");
        string prefab = WriteAsset("Holder.prefab", holder.WriteToString(), "PrefabImporter");
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Scenes stored as SceneContent"));

        Migrate();

        EchoObject migrated = EchoObject.ReadFromString(File.ReadAllText(scene));
        Assert.Equal("Prowl.Runtime.Resources.SceneContent, Prowl.Runtime", migrated["$type"].StringValue);
        Assert.False(migrated.Contains("serializeObj"));
        Assert.False(migrated.Contains("BakedLighting"));
        SceneContent content = SceneContent.Read(migrated);
        Assert.Equal(stored, content.Objects.Select(o => (o.Name, o.Identifier)).OrderBy(o => o.Item1));
        Assert.Equal(2f, content.Lighting.LightmapScale);
        Assert.Equal(5, content.LightmapBake.Bounces);

        EchoObject renamed = EchoObject.ReadFromString(File.ReadAllText(prefab));
        Assert.Equal("Prowl.Runtime.Resources.SceneAsset, Prowl.Runtime", renamed["$type"].StringValue);
        Assert.Contains("[Prowl.Runtime.Resources.LightmapPlacement, Prowl.Runtime]", renamed["Placements"]["$type"].StringValue);
    }

    [Fact]
    public void StepsBesidesPhysicalUnits_RunAgain_ChangeNothing()
    {
        WriteMaterial("Lit.mat", OldMaterial(DefaultShader.Lit, m => { m.SetColor("_MainColor", Color.White); m.SetInt("_Emission", 1); }));
        WriteMaterial("Unlit.mat", OldMaterial(DefaultShader.Unlit, m => m.SetColor("_MainColor", Color.White)));
        WriteAsset("Legacy.mat", PreGraphiteMaterial("StandardCutout", ""), "MaterialImporter");
        var environment = new SceneEnvironment();
        environment.Ambient.Mode = AmbientMode.Hemisphere;
        EchoObject light = OldComponent("Light", Guid.NewGuid(), ("intensity", new EchoObject(2f)));
        WriteAsset("Main.scene", OldScene(environment, light, Override($"{Guid.NewGuid()}/{light["_identifier"].StringValue}/intensity", new EchoObject(1f))).WriteToString(), "SceneImporter");
        WriteProwlFile("1.0-preview.5");

        Migrate();
        Dictionary<string, string> migrated = Directory.GetFiles(Path.Combine(_root, "Assets")).ToDictionary(f => f, File.ReadAllText);

        var again = new MigrationContext(Project.Open(_root));
        foreach (MigrationStep step in ProjectMigration.Releases.Single(r => r.Name == "1.0").Steps)
        {
            if (!step.Name.StartsWith("Light, ambient and fog intensities", StringComparison.Ordinal)) step.Run(again);
        }

        Assert.Empty(again.ChangedFiles);
        foreach ((string file, string text) in migrated)
            Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void LightCones_BecomeAnAngleAndSoftness_RangesGoAutomatic_AndColoursStayOffTemperature()
    {
        string scene = WriteAsset("Main.scene", Scene(
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(2L)), ("innerAngle", new EchoObject(20f)), ("outerAngle", new EchoObject(40f)),
                ("range", new EchoObject(7f)), ("color", Serializer.Serialize(new Color(1f, 0.5f, 0.25f, 1f)))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(2L)), ("outerAngle", new EchoObject(60f))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(2L)), ("innerAngle", new EchoObject(10f)), ("outerAngle", new EchoObject(0f))),
            OldComponent("Light", Guid.NewGuid(), ("range", new EchoObject(3f)))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 8);

        Migrate();

        EchoObject items = Item(scene);
        foreach (EchoObject item in items.List)
        {
            Assert.False(item.TryGet("innerAngle", out _));
            Assert.False(item.TryGet("outerAngle", out _));
            Assert.False(item.TryGet("range", out _));
            Assert.False(item["useTemperature"].BoolValue);
        }
        Assert.Equal(80f, items[0]["spotAngle"].FloatValue);
        Assert.Equal(0.5f, items[0]["spotSoftness"].FloatValue);
        Assert.Equal(120f, items[1]["spotAngle"].FloatValue);
        Assert.Equal(0.5f, items[1]["spotSoftness"].FloatValue);
        Assert.Equal(0f, items[2]["spotAngle"].FloatValue);
        Assert.Equal(0f, items[2]["spotSoftness"].FloatValue);
        Assert.False(items[3].TryGet("spotAngle", out _));

        var spot = Assert.IsType<SpotLight>(Serializer.Deserialize<Component>(items[0]));
        Assert.Equal(80f, spot.SpotAngle);
        Assert.Equal(0.5f, spot.SpotSoftness);
        Assert.False(spot.OverrideRange);
        Assert.False(spot.UseTemperature);
        Assert.Equal(new Color(1f, 0.5f, 0.25f, 1f), spot.FinalColor);

        var untouched = Assert.IsType<PointLight>(Serializer.Deserialize<Component>(items[3]));
        Assert.False(untouched.OverrideRange);
        Assert.Equal(2700f, untouched.Temperature);
    }

    [Fact]
    public void LightConeOverrides_BecomeSpotAngleAndSoftnessOverrides_AndTheStepCanRunAgain()
    {
        Guid light = Guid.NewGuid();
        WriteAsset("Lamp.prefab", Scene(OldComponent("Light", light, ("type", new EchoObject(2L)), ("innerAngle", new EchoObject(20f)), ("outerAngle", new EchoObject(40f)))), "PrefabImporter");
        string both = Guid.NewGuid().ToString(), outer = Guid.NewGuid().ToString(), inner = Guid.NewGuid().ToString();
        string scene = WriteAsset("Main.scene", Scene(
            Override($"{both}/{light}/innerAngle", new EchoObject(15f)),
            Override($"{both}/{light}/outerAngle", new EchoObject(30f)),
            Override($"{outer}/{light}/outerAngle", new EchoObject(60f)),
            Override($"{inner}/{light}/innerAngle", new EchoObject(10f)),
            Override($"{inner}/{light}/range", new EchoObject(5f)),
            Override($"{inner}/{Guid.NewGuid()}/innerAngle", new EchoObject(10f))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 8);

        Migrate();

        Dictionary<string, float> overrides = Item(scene).List.ToDictionary(o => o["Path"].StringValue, o => o["Value"].FloatValue);
        Assert.Equal(7, overrides.Count);
        Assert.Equal(0.5f, overrides[$"{both}/{light}/spotSoftness"]);
        Assert.Equal(60f, overrides[$"{both}/{light}/spotAngle"]);
        Assert.Equal(120f, overrides[$"{outer}/{light}/spotAngle"]);
        Assert.Equal(1f - 20f / 60f, overrides[$"{outer}/{light}/spotSoftness"], 5);
        Assert.Equal(0.75f, overrides[$"{inner}/{light}/spotSoftness"]);
        Assert.False(overrides.ContainsKey($"{inner}/{light}/spotAngle"));
        Assert.Equal(5f, overrides[$"{inner}/{light}/range"]);
        Assert.Contains(overrides.Keys, k => k.EndsWith("/innerAngle", StringComparison.Ordinal) && !k.Contains(light.ToString()));

        Dictionary<string, string> migrated = Directory.GetFiles(Path.Combine(_root, "Assets")).ToDictionary(f => f, File.ReadAllText);
        var again = new MigrationContext(Project.Open(_root));
        Release_1_0.LightConesAndTemperature(again);
        Assert.Empty(again.ChangedFiles);
        foreach ((string file, string text) in migrated)
            Assert.Equal(text, File.ReadAllText(file));
    }

    [Fact]
    public void Lights_SplitIntoAComponentForEachKind_KeepingTheirFields_AndTheStepCanRunAgain()
    {
        string scene = WriteAsset("Main.scene", Scene(
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(0L)), ("useTemperature", new EchoObject(true)), ("angularRadius", new EchoObject(0.5f)),
                ("spotAngle", new EchoObject(30f)), ("range", new EchoObject(4f)), ("units", new EchoObject(1))),
            OldComponent("Light", Guid.NewGuid(), ("useTemperature", new EchoObject(true)), ("sourceRadius", new EchoObject(0.1f)), ("width", new EchoObject(3f))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(2L)), ("useTemperature", new EchoObject(true)), ("spotAngle", new EchoObject(30f))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(3L)), ("useTemperature", new EchoObject(true)), ("height", new EchoObject(2f))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(4L)), ("useTemperature", new EchoObject(true)), ("width", new EchoObject(0.4f))),
            OldComponent("Light", Guid.NewGuid(), ("type", new EchoObject(5L)), ("useTemperature", new EchoObject(true)), ("sourceRadius", new EchoObject(0.05f)), ("length", new EchoObject(2f)))),
            "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 10);

        Migrate();

        EchoObject items = Item(scene);
        Component Load(int i) => Serializer.Deserialize<Component>(items[i])!;

        var sun = Assert.IsType<DirectionalLight>(Load(0));
        Assert.Equal(0.5f, sun.AngularRadius);
        Assert.Equal(2700f, sun.Temperature);
        Assert.Equal(800f / (4f * MathF.PI), sun.Intensity, 4);
        foreach (string gone in new[] { "type", "units", "spotAngle", "range" })
            Assert.False(items[0].TryGet(gone, out _), gone);

        var point = Assert.IsType<PointLight>(Load(1));
        Assert.Equal(0.1f, point.SourceRadius);
        Assert.False(items[1].TryGet("width", out _));

        var spot = Assert.IsType<SpotLight>(Load(2));
        Assert.Equal(30f, spot.SpotAngle);
        Assert.Equal(1f / 3f, spot.SpotSoftness, 5);

        var rect = Assert.IsType<RectLight>(Load(3));
        Assert.Equal(1f, rect.Width);
        Assert.Equal(2f, rect.Height);

        var disk = Assert.IsType<DiskLight>(Load(4));
        Assert.Equal(0.4f, disk.Diameter);

        var tube = Assert.IsType<TubeLight>(Load(5));
        Assert.Equal(0.05f, tube.Radius);
        Assert.Equal(2f, tube.Length);

        string migrated = File.ReadAllText(scene);
        var again = new MigrationContext(Project.Open(_root));
        Release_1_0.SplitLights(again);
        Assert.Empty(again.ChangedFiles);
        Assert.Equal(migrated, File.ReadAllText(scene));
    }

    [Fact]
    public void LightOverrides_FollowTheSplit_AndThoseOfFieldsTheKindLacksAreDropped()
    {
        Guid disk = Guid.NewGuid(), point = Guid.NewGuid();
        WriteAsset("Lamp.prefab", Scene(
            OldComponent("Light", disk, ("type", new EchoObject(4L)), ("useTemperature", new EchoObject(true))),
            OldComponent("Light", point, ("useTemperature", new EchoObject(true)))), "PrefabImporter");
        string target = Guid.NewGuid().ToString();
        string scene = WriteAsset("Main.scene", Scene(
            Override($"{target}/{disk}/width", new EchoObject(2f)),
            Override($"{target}/{disk}/range", new EchoObject(6f)),
            Override($"{target}/{point}/spotAngle", new EchoObject(20f)),
            Override($"{target}/{point}/type", new EchoObject(2L)),
            Override($"{target}/{point}/color.R", new EchoObject(0.5f))), "SceneImporter");
        WriteProwlFile("1.0", appliedSteps: 10);

        Migrate();

        Dictionary<string, float> overrides = Item(scene).List.ToDictionary(o => o["Path"].StringValue, o => o["Value"].FloatValue);
        Assert.Equal(3, overrides.Count);
        Assert.Equal(2f, overrides[$"{target}/{disk}/diameter"]);
        Assert.Equal(6f, overrides[$"{target}/{disk}/range"]);
        Assert.Equal(0.5f, overrides[$"{target}/{point}/color.R"]);
    }

    [Fact]
    public void ShadersUsingOldLitNames_AreListed_AndLeftAlone()
    {
        const string Source = """
            #include "Prowl/Lit.glsl"
            uniform vec4 _MainColor;
            uniform sampler2D _SurfaceTex;
            uniform vec4 _NormalTex_ST;
            uniform float _MyRoughness;
            uniform float _ParallaxSteps;
            """;
        List<string> found = Release_1_0.OldShaderNames(Source);
        Assert.Contains("the Prowl/Lit.glsl include", found);
        Assert.Contains("_MainColor is now base_color", found);
        Assert.Contains(found, f => f.StartsWith("_SurfaceTex is now", StringComparison.Ordinal));
        Assert.Contains("_NormalTex is now geometry_normal_map", found);
        Assert.DoesNotContain(found, f => f.StartsWith("_Roughness ", StringComparison.Ordinal));
        Assert.DoesNotContain(found, f => f.StartsWith("_Parallax ", StringComparison.Ordinal));
        Assert.Empty(Release_1_0.OldShaderNames("uniform vec4 base_color;"));

        string shader = WriteAsset("Custom.shader", Source, "ShaderImporter");
        var warnings = new List<string>();
        void Collect(LogEvent e)
        {
            if (e.Severity == LogSeverity.Warning && e.Message.Contains("Custom.shader", StringComparison.Ordinal))
                lock (warnings) warnings.Add(e.Message);
        }
        Prowl.Runtime.Debug.OnLog += Collect;
        try { Migrate(); }
        finally { Prowl.Runtime.Debug.OnLog -= Collect; }

        Assert.Equal(Source, File.ReadAllText(shader));
        Assert.Contains("_MainColor is now base_color", Assert.Single(warnings));
    }

    private static void WriteSettings(string asset, Action<EchoObject> edit)
    {
        MetaFileData meta = MetaFile.Read(asset + ".meta");
        meta.Settings ??= EchoObject.NewCompound();
        edit(meta.Settings);
        MetaFile.Write(asset + ".meta", meta);
    }

    // The one remembered scene becomes a remembered setup holding it, which reads back into the settings.
    [Fact]
    public void LastScenePath_BecomesARememberedSetup()
    {
        string settingsFolder = Path.Combine(_root, "ProjectSettings");
        Directory.CreateDirectory(settingsFolder);
        var settings = EchoObject.NewCompound();
        settings["$type"] = new EchoObject("Prowl.Editor.Projects.Settings.GeneralSettings, Prowl.Editor, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
        settings["ProductName"] = new EchoObject("Kept");
        settings["LastScenePath"] = new EchoObject("Scenes/Level.scene");
        string path = Path.Combine(settingsFolder, "General.yaml");
        File.WriteAllText(path, settings.WriteToYaml());
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("The last opened scene"));

        Migrate();

        EchoObject migrated = EchoObject.ReadFromYaml(File.ReadAllText(path));
        Assert.False(migrated.TryGet("LastScenePath", out _));
        var read = (GeneralSettings)Serializer.Deserialize(migrated, typeof(GeneralSettings))!;
        Assert.Equal("Kept", read.ProductName);
        GUI.SceneView.SceneSetup entry = Assert.Single(read.LastSetup);
        Assert.Equal("Scenes/Level.scene", entry.Path);
        Assert.True(entry.IsLoaded);
        Assert.True(entry.IsActive);
    }

    private static EchoObject PlaneEcho(float x, float y, float z, float d)
    {
        var normal = EchoObject.NewCompound();
        normal["X"] = new EchoObject(x);
        normal["Y"] = new EchoObject(y);
        normal["Z"] = new EchoObject(z);
        var plane = EchoObject.NewCompound();
        plane["Normal"] = normal;
        plane["D"] = new EchoObject(d);
        return plane;
    }

    private static EchoObject ArrayEcho(IEnumerable<EchoObject> items)
    {
        var list = EchoObject.NewList();
        foreach (EchoObject item in items) list.ListAdd(item);
        var array = EchoObject.NewCompound();
        array["array"] = list;
        return array;
    }

    private static EchoObject SurfaceEcho(float marker)
    {
        var offset = EchoObject.NewCompound();
        offset["X"] = new EchoObject(marker);
        offset["Y"] = new EchoObject(0f);
        var surface = EchoObject.NewCompound();
        surface["Offset"] = offset;
        return surface;
    }

    [Fact]
    public void BrushesSavedAsPlanesAreSavedAsPointsAndFaces()
    {
        // A two unit box, and a seventh plane far outside it that makes no face. Each surface is marked with its plane.
        EchoObject[] planes =
        [
            PlaneEcho(1, 0, 0, 1), PlaneEcho(-1, 0, 0, 1), PlaneEcho(0, 1, 0, 1),
            PlaneEcho(0, -1, 0, 1), PlaneEcho(0, 0, 1, 1), PlaneEcho(0, 0, -1, 1), PlaneEcho(1, 0, 0, 50),
        ];
        string scene = WriteAsset("Main.scene", Scene(OldComponent("CSG.CSGBrush", Guid.NewGuid(),
            ("planes", ArrayEcho(planes)),
            ("surfaces", ArrayEcho(Enumerable.Range(0, 7).Select(i => SurfaceEcho(i)))))), "SceneImporter");

        Migrate();

        EchoObject brush = Item(scene)[0];
        Assert.False(brush.TryGet("planes", out _));

        EchoObject mesh = brush["controlMesh"];
        Assert.Equal(8, mesh["points"]["$values"].List.Count);
        Assert.Equal(6, mesh["polygons"]["$values"].List.Count);

        // Each face keeps the surface of the plane it lies on, the empty plane's surface is gone
        var markers = brush["surfaces"]["array"].List.Select(s => (int)s["Offset"]["X"].FloatValue).ToList();
        Assert.Equal(6, markers.Count);
        Assert.DoesNotContain(6, markers);
        Assert.Equal(6, markers.Distinct().Count());

        // And it loads back as the same box
        var loaded = Serializer.Deserialize<Prowl.Runtime.CSG.CSGBrush>(brush)!;
        Assert.True(loaded.IsShapeValid);
        Assert.Equal(8f, loaded.ControlMesh.Volume(), 3);
    }

    [Fact]
    public void BrushesAlreadySavedWithPointsKeepThem()
    {
        var points = EchoObject.NewCompound();
        points["$values"] = EchoObject.NewList();
        var mesh = EchoObject.NewCompound();
        mesh["points"] = points;
        string scene = WriteAsset("Main.scene", Scene(OldComponent("CSG.CSGBrush", Guid.NewGuid(),
            ("planes", ArrayEcho([PlaneEcho(1, 0, 0, 1)])),
            ("controlMesh", mesh))), "SceneImporter");

        Migrate();

        EchoObject brush = Item(scene)[0];
        Assert.False(brush.TryGet("planes", out _));
        Assert.True(brush["controlMesh"].TryGet("points", out _));
    }

    private string GitIgnorePath => Path.Combine(_root, ".gitignore");

    private static readonly MigrationStep s_gitIgnoreStep =
        ProjectMigration.Releases.Single(r => r.Name == "1.0").Steps.Single(s => s.Name.StartsWith("A .gitignore left as Prowl wrote it", StringComparison.Ordinal));

    public static TheoryData<int, bool> OldGitIgnores()
    {
        var data = new TheoryData<int, bool>();
        for (int i = 0; i < Release_1_0.s_oldDefaultGitIgnores.Length; i++)
        {
            data.Add(i, false);
            data.Add(i, true);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(OldGitIgnores))]
    public void DefaultGitIgnore_IsReplaced_InThePlatformsLineEndings(int index, bool crlf)
    {
        string old = Release_1_0.s_oldDefaultGitIgnores[index];
        File.WriteAllText(GitIgnorePath, old.ReplaceLineEndings(crlf ? "\r\n" : "\n"));
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("A .gitignore left as Prowl wrote it"));

        Migrate();

        Assert.Equal(Project.GitIgnoreTemplate.ReplaceLineEndings(), File.ReadAllText(GitIgnorePath));
    }

    public static TheoryData<string> EditedGitIgnores() => new(
        Release_1_0.s_oldDefaultGitIgnores[^1].ReplaceLineEndings() + "Secrets/" + Environment.NewLine,
        Release_1_0.s_oldDefaultGitIgnores[^1].ReplaceLineEndings().TrimEnd(),
        "");

    [Theory]
    [MemberData(nameof(EditedGitIgnores))]
    public void EditedGitIgnore_IsLeftAlone(string edited)
    {
        File.WriteAllText(GitIgnorePath, edited);
        var ctx = new MigrationContext(Project.Open(_root));

        s_gitIgnoreStep.Run(ctx);

        Assert.Equal(edited, File.ReadAllText(GitIgnorePath));
        Assert.Empty(ctx.ChangedFiles);
    }

    [Fact]
    public void MissingGitIgnore_IsNotCreated()
    {
        var ctx = new MigrationContext(Project.Open(_root));

        s_gitIgnoreStep.Run(ctx);

        Assert.False(File.Exists(GitIgnorePath));
        Assert.Empty(ctx.ChangedFiles);
    }

    [Fact]
    public void GitIgnoreStep_WritesTheCurrentTemplate_AndANewProjectsGitIgnoreIsLeftAlone()
    {
        // A new template needs a new step, as projects with this step applied would otherwise keep the old one.
        Assert.Equal(Project.GitIgnoreTemplate.ReplaceLineEndings(), Release_1_0.DefaultGitIgnore.ReplaceLineEndings());

        string parent = Path.Combine(_root, "New");
        Project project = Project.Create(parent, "Fresh");
        Assert.Equal(Project.GitIgnoreTemplate.ReplaceLineEndings(), File.ReadAllText(Path.Combine(project.RootPath, ".gitignore")));
        Assert.False(project.NeedsMigration);

        var ctx = new MigrationContext(project);
        s_gitIgnoreStep.Run(ctx);
        Assert.Empty(ctx.ChangedFiles);
    }

    [Fact]
    public void ScriptAndFolderMetas_AreDeleted_AndOtherMetasKept()
    {
        string script = WriteAsset("Player.cs", "class Player {}", "ScriptImporter");
        string json = WriteAsset("data.json", "{}", "DefaultImporter");
        string folder = Path.Combine(_root, "Assets", "Scripts");
        Directory.CreateDirectory(folder);
        MetaFile.Write(folder + ".meta", MetaFile.CreateNew("DefaultImporter"));
        string nested = Path.Combine(folder, "Enemy.cs");
        File.WriteAllText(nested, "class Enemy {}");
        MetaFile.Write(nested + ".meta", MetaFile.CreateNew("ScriptImporter"));
        File.SetAttributes(nested + ".meta", FileAttributes.ReadOnly);
        WriteProwlFile("1.0", appliedSteps: GetStepIndex<Release_1_0>("Scripts and folders tracked without a .meta"));

        Migrate();

        Assert.False(File.Exists(script + ".meta"));
        Assert.False(File.Exists(nested + ".meta"));
        Assert.False(File.Exists(folder + ".meta"));
        Assert.True(File.Exists(script));
        Assert.True(File.Exists(nested));
        Assert.True(Directory.Exists(folder));
        Assert.True(File.Exists(json + ".meta"));
    }
}
