// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Tests for the pure pieces of the asset-database layer that don't need a live project:
/// <see cref="MetaFile"/> read/write/ensure, sub-asset GUID derivation, and path normalization.
/// </summary>
public class MetaFileTests : IDisposable
{
    private readonly string _dir;

    public MetaFileTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ProwlMetaTest", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
        GC.SuppressFinalize(this);
    }

    private string AssetPath(string name)
    {
        string p = Path.Combine(_dir, name);
        File.WriteAllText(p, "dummy");
        return p;
    }

    [Fact]
    public void EnsureMeta_CreatesMetaFileWithGuid()
    {
        string asset = AssetPath("thing.scene");

        MetaFileData meta = MetaFile.EnsureMeta(asset, "SceneImporter", 2);

        Assert.True(File.Exists(asset + ".meta"));
        // Re-read from disk so we verify what was actually written, not just the returned object.
        MetaFileData onDisk = MetaFile.Read(asset + ".meta");
        Assert.NotEqual(Guid.Empty, onDisk.Guid);
        Assert.Equal(meta.Guid, onDisk.Guid);
        Assert.Equal("SceneImporter", onDisk.ImporterType);
        Assert.Equal(2, onDisk.ImporterVersion);
    }

    [Fact]
    public void ReadWrite_RoundTripsAllFields()
    {
        string metaPath = Path.Combine(_dir, "x.meta");
        var settings = EchoObject.NewCompound();
        settings["foo"] = new EchoObject(42);
        var data = new MetaFileData { Guid = Guid.NewGuid(), ImporterType = "TextureImporter", ImporterVersion = 7, Settings = settings };

        MetaFile.Write(metaPath, data);
        MetaFileData read = MetaFile.Read(metaPath);

        Assert.Equal(data.Guid, read.Guid);
        Assert.Equal("TextureImporter", read.ImporterType);
        Assert.Equal(7, read.ImporterVersion);
        Assert.NotNull(read.Settings);
        Assert.Equal(42, read.Settings!["foo"].IntValue);
    }

    [Fact]
    public void EnsureMeta_HonorsPreCommittedGuid()
    {
        // Simulates a .meta committed to version control: its GUID must be used verbatim.
        string asset = AssetPath("shared.prefab");
        var fixedGuid = Guid.NewGuid();
        MetaFile.Write(asset + ".meta", new MetaFileData { Guid = fixedGuid, ImporterType = "PrefabImporter", ImporterVersion = 1 });

        MetaFileData meta = MetaFile.EnsureMeta(asset, "PrefabImporter");

        Assert.Equal(fixedGuid, meta.Guid);
    }

    [Fact]
    public void EnsureMeta_RegeneratesCorruptMeta()
    {
        string asset = AssetPath("broken.scene");
        File.WriteAllText(asset + ".meta", "}{ this is not valid echo");

        MetaFileData meta = MetaFile.EnsureMeta(asset, "SceneImporter");

        // The corrupt .meta must be rewritten to a valid, re-readable file - not just returned in-memory.
        MetaFileData recovered = MetaFile.Read(asset + ".meta");
        Assert.NotEqual(Guid.Empty, recovered.Guid);
        Assert.Equal(meta.Guid, recovered.Guid);
        Assert.Equal("SceneImporter", recovered.ImporterType);
    }

    [Fact]
    public void EnsureMeta_RegeneratesMetaWithEmptyGuid()
    {
        // A .meta that parses but has a blank/missing GUID would collide with every other Guid.Empty
        // asset, so it must be regenerated rather than accepted.
        string asset = AssetPath("blank.bytes");
        MetaFile.Write(asset + ".meta", new MetaFileData { Guid = Guid.Empty, ImporterType = "DefaultImporter" });

        MetaFileData meta = MetaFile.EnsureMeta(asset, "DefaultImporter");

        Assert.NotEqual(Guid.Empty, meta.Guid);
        Assert.NotEqual(Guid.Empty, MetaFile.Read(asset + ".meta").Guid); // persisted back
    }

    [Fact]
    public void DeriveSubAssetGuid_IsDeterministic_AndNameSensitive()
    {
        var parent = Guid.NewGuid();

        Assert.Equal(AssetEntry.DeriveSubAssetGuid(parent, "Mesh_0"), AssetEntry.DeriveSubAssetGuid(parent, "Mesh_0"));
        Assert.NotEqual(AssetEntry.DeriveSubAssetGuid(parent, "Mesh_0"), AssetEntry.DeriveSubAssetGuid(parent, "Mesh_1"));
        Assert.NotEqual(AssetEntry.DeriveSubAssetGuid(parent, "Mesh_0"), AssetEntry.DeriveSubAssetGuid(Guid.NewGuid(), "Mesh_0"));
    }

    [Fact]
    public void NormalizePath_UsesForwardSlashes()
    {
        Assert.Equal("Foo/Bar/Baz.scene", EditorAssetBackend.NormalizePath("Foo\\Bar\\Baz.scene"));
    }

    [Fact]
    public void MergeMissingDefaults_FillsMissingNestedDefaultsWhilePreservingExistingValues()
    {
        var settings = EchoObject.NewCompound();
        settings["scale"] = new EchoObject(2);
        settings["custom"] = new EchoObject("keep");
        settings["FilterMode"] = new EchoObject("Point");

        var settingsSprite = EchoObject.NewCompound();
        settingsSprite["Mode"] = new EchoObject(1);
        settings["sprite"] = settingsSprite;

        var wrappedSettings = EchoObject.NewCompound();
        wrappedSettings["$type"] = new EchoObject("WrappedType");
        var wrappedSettingsValue = EchoObject.NewCompound();
        wrappedSettingsValue["A"] = new EchoObject(9);
        wrappedSettings["$value"] = wrappedSettingsValue;
        settings["wrapped"] = wrappedSettings;

        var defaults = EchoObject.NewCompound();
        defaults["$type"] = new EchoObject("SkipMetadata");
        defaults["scale"] = new EchoObject(1);
        defaults["generateMipMaps"] = new EchoObject(true);
        defaults["filterMode"] = new EchoObject("Bilinear");

        var defaultSprite = EchoObject.NewCompound();
        defaultSprite["$type"] = new EchoObject("SpriteSettings");
        defaultSprite["Mode"] = new EchoObject(0);
        defaultSprite["PixelsPerUnit"] = new EchoObject(100f);
        var defaultPivot = EchoObject.NewCompound();
        defaultPivot["X"] = new EchoObject(0.5f);
        defaultPivot["Y"] = new EchoObject(0.5f);
        defaultSprite["Pivot"] = defaultPivot;
        defaults["sprite"] = defaultSprite;

        var wrappedDefaults = EchoObject.NewCompound();
        wrappedDefaults["$type"] = new EchoObject("WrappedType");
        var wrappedDefaultsValue = EchoObject.NewCompound();
        wrappedDefaultsValue["A"] = new EchoObject(1);
        wrappedDefaultsValue["B"] = new EchoObject(2);
        wrappedDefaults["$value"] = wrappedDefaultsValue;
        defaults["wrapped"] = wrappedDefaults;

        MetaFile.MergeMissingDefaults(settings, defaults);

        Assert.Equal(2, settings["scale"].IntValue);
        Assert.Equal("keep", settings["custom"].StringValue);
        Assert.True(settings["generateMipMaps"].BoolValue);
        Assert.False(settings.Contains("$type"));

        // Case-insensitive match preserves the existing key without adding a lowercase duplicate.
        Assert.Equal("Point", settings["FilterMode"].StringValue);
        Assert.False(settings.TryGet("filterMode", out _));

        EchoObject mergedSprite = settings["sprite"];
        Assert.Equal(1, mergedSprite["Mode"].IntValue);
        Assert.Equal(100f, mergedSprite["PixelsPerUnit"].FloatValue);
        Assert.Equal(0.5f, mergedSprite["Pivot"]["X"].FloatValue);
        Assert.Equal(0.5f, mergedSprite["Pivot"]["Y"].FloatValue);
        Assert.False(mergedSprite.Contains("$type"));

        EchoObject mergedWrappedValue = settings["wrapped"]["$value"];
        Assert.Equal(9, mergedWrappedValue["A"].IntValue);
        Assert.Equal(2, mergedWrappedValue["B"].IntValue);
    }
}
