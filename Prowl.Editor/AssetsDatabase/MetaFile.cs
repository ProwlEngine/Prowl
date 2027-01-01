using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

using Prowl.Echo;

namespace Prowl.Editor;

/// <summary>
/// Data stored in a .meta companion file.
/// </summary>
public class MetaFileData
{
    /// <summary> The stable GUID that identifies the asset across reimports. </summary>
    public Guid Guid;
    /// <summary> The name of the importer type used for this asset. </summary>
    public string ImporterType = "";
    /// <summary> The version number of the importer that last imported this asset. </summary>
    public int ImporterVersion;
    /// <summary> The importer settings stored for this asset, or null if none. </summary>
    public EchoObject? Settings;
}

/// <summary>
/// Reads and writes .meta companion files in Echo string format (human-readable).
/// An asset file whose importer uses one (see <see cref="Importers.AssetImporter.UsesMetaFile"/>) gets a .meta
/// companion containing its stable GUID and import settings.
/// </summary>
public static class MetaFile
{
    public static string GetMetaPath(string assetPath) => assetPath + ".meta";

    /// <summary>
    /// The GUID for an asset outside a package kept without a .meta, derived from its path so it comes out the same on
    /// every machine and after the asset index is rebuilt. Paths differing only in case give the same GUID, matching the
    /// database. A package's files get <see cref="Packages.PackageFiles.StableGuid"/> instead, as installing it does.
    /// </summary>
    /// <param name="relativePath">The asset path, like <c>Assets/Scripts/Player.cs</c>.</param>
    /// <returns>A name-based (version 5) GUID for the path.</returns>
    public static Guid PathGuid(string relativePath)
    {
        string normalized = relativePath.Replace('\\', '/').ToLowerInvariant();
        byte[] hash = SHA1.HashData(Encoding.UTF8.GetBytes($"prowl-asset:{normalized}"));
        byte[] bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50); // version 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(bytes, bigEndian: true);
    }

    public static bool Exists(string assetPath) => File.Exists(GetMetaPath(assetPath));

    /// <summary> Reads a .meta file from disk and parses it into a MetaFileData. </summary>
    public static MetaFileData Read(string metaFilePath) => Parse(File.ReadAllText(metaFilePath));

    private static MetaFileData Parse(string text)
    {
        var echo = EchoObject.ReadFromString(text);

        var data = new MetaFileData();

        if (echo.TryGet("guid", out EchoObject? guidTag))
            _ = Guid.TryParse(guidTag.StringValue, out data.Guid);

        if (echo.TryGet("importer", out EchoObject? importerTag))
            data.ImporterType = importerTag.StringValue;

        if (echo.TryGet("importerVersion", out EchoObject? versionTag))
            data.ImporterVersion = versionTag.IntValue;

        if (echo.TryGet("settings", out EchoObject? settingsTag))
            data.Settings = settingsTag;

        return data;
    }

    /// <summary> Writes a MetaFileData to a .meta file using an atomic temp-file rename to prevent truncation on crash. </summary>
    public static void Write(string metaFilePath, MetaFileData data)
    {
        var echo = EchoObject.NewCompound();
        echo["guid"] = new EchoObject(data.Guid.ToString());
        echo["importer"] = new EchoObject(data.ImporterType);
        echo["importerVersion"] = new EchoObject(data.ImporterVersion);

        if (data.Settings != null)
            echo["settings"] = data.Settings.Clone();

        // Write to a temp file and rename into place so a crash/power-loss mid-write can't
        // leave a truncated .meta file EnsureMeta would otherwise mint a new GUID for it,
        // permanently breaking every reference to the asset.
        string tempPath = metaFilePath + ".tmp";
        File.WriteAllText(tempPath, echo.WriteToString());
        Packages.PackageFiles.ReplaceFile(tempPath, metaFilePath);
    }

    /// <summary> Creates a new MetaFileData with a fresh GUID and the given importer type, version, and optional default settings. </summary>
    public static MetaFileData CreateNew(string importerTypeName, int importerVersion = 1, EchoObject? defaultSettings = null)
    {
        return new MetaFileData
        {
            Guid = Guid.NewGuid(),
            ImporterType = importerTypeName,
            ImporterVersion = importerVersion,
            Settings = defaultSettings
        };
    }

    /// <summary>
    /// Ensure a .meta file exists for the given asset. Creates one if missing.
    /// Returns the meta data.
    /// </summary>
    public static MetaFileData EnsureMeta(string absoluteAssetPath, string importerTypeName, int importerVersion = 1, EchoObject? defaultSettings = null)
    {
        string metaPath = GetMetaPath(absoluteAssetPath);
        if (File.Exists(metaPath))
        {
            // Reading the bytes and understanding them are separate failures and must stay that way.
            // A file we cannot read at all is this asset's identity temporarily out of reach - a lock
            // held by a sync client, scanner, or editor - and minting a fresh GUID there would orphan
            // every reference to the asset and its sub-assets, silently and permanently. Refuse, and
            // let the caller skip the file until it can be read.
            string text;
            try
            {
                text = File.ReadAllText(metaPath);
            }
            catch (Exception ex)
            {
                throw new IOException(
                    $"Could not read '{metaPath}'. Refusing to regenerate it, which would break every " +
                    "existing reference to this asset. Restore or delete the .meta file.", ex);
            }

            // Content we can read but not parse (or that carries no GUID) has no identity left to
            // preserve, so minting one is the only way forward - but say so, because any existing
            // reference to this asset is about to stop resolving.
            MetaFileData? existing = null;
            try { existing = Parse(text); }
            catch { /* unparseable */ }

            if (existing != null && existing.Guid != Guid.Empty)
                return existing;

            Runtime.Debug.LogError(
                $"'{metaPath}' is corrupt or carries no GUID. Assigning a new one - existing references " +
                "to this asset will no longer resolve. Restore the .meta from source control to recover them.");
        }

        MetaFileData data = CreateNew(importerTypeName, importerVersion, defaultSettings);
        Write(metaPath, data);
        return data;
    }

    /// <summary>
    /// Merges missing keys from <paramref name="defaults"/> into <paramref name="settings"/> recursively without
    /// overwriting existing values, skipping <c>$</c> metadata keys and matching keys case-insensitively.
    /// </summary>
    public static void MergeMissingDefaults(EchoObject settings, EchoObject defaults)
    {
        if (Unwrap(settings) is not { TagType: EchoType.Compound } target) return;
        if (Unwrap(defaults) is not { TagType: EchoType.Compound } source) return;

        foreach ((string? key, EchoObject? value) in source.Tags)
        {
            if (key.StartsWith('$')) continue;
            string? existing = KeyFor(target, key);
            if (existing == null)
            {
                target[key] = value.Clone();
            }
            else if (Unwrap(target[existing]).TagType == EchoType.Compound && Unwrap(value).TagType == EchoType.Compound)
            {
                MergeMissingDefaults(target[existing], value);
            }
        }
    }

    internal static EchoObject Unwrap(EchoObject node)
    {
        while (node.TagType == EchoType.Compound)
        {
            if (node.TryGet("$value", out EchoObject? value) && node.Contains("$type")) node = value!;
            else if (node.TryGet("$v", out EchoObject? compact) && node.Contains("$t")) node = compact!;
            else if (node.TryGet("$values", out EchoObject? values)) node = values!;
            else break;
        }
        return node;
    }

    internal static string? KeyFor(EchoObject compound, string name)
        => compound.Tags.Keys.FirstOrDefault(k => k == name)
        ?? compound.Tags.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase));
}
