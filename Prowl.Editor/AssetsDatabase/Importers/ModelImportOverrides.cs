// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.Importers;

/// <summary>The import settings blocks the model inspector writes and the importer reads back.</summary>
public static class ModelImportKeys
{
    /// <summary>Material name to the GUID of the asset it was extracted into.</summary>
    public const string MaterialRemap = "materialRemap";

    /// <summary>The <see cref="AnimationImportSettings"/> block, under the animation import extension's key.</summary>
    public const string Animation = AnimationModelImport.SettingsKey;
}

/// <summary>
/// Points a material slot at an asset extracted out of the model. A reference that no longer resolves
/// falls back to the embedded material.
/// </summary>
public sealed class ExtractedMaterialResolver : IModelMaterialResolver
{
    private readonly Dictionary<string, Guid> _remap = [];

    public ExtractedMaterialResolver(EchoObject settings)
    {
        if (!settings.TryGet(ModelImportKeys.MaterialRemap, out EchoObject remap)) return;

        foreach (KeyValuePair<string, EchoObject> entry in remap.Tags)
            if (Guid.TryParse(entry.Value.StringValue, out Guid guid) && guid != Guid.Empty)
                _remap[entry.Key] = guid;
    }

    public Material? Resolve(string materialName)
    {
        if (!_remap.TryGetValue(materialName, out Guid guid)) return null;
        if (EditorAssetBackend.Instance?.GuidToPath(guid) == null)
        {
            Debug.LogWarning($"[Model] The extracted material '{materialName}' is missing, so the import rebuilt it. Extract it again to point at an asset.");
            return null;
        }
        return AssetDatabase.Get<Material>(guid);
    }
}

/// <summary>Reads and writes the per clip and per material blocks of a model's import settings.</summary>
public static class ModelImportOverrides
{
    /// <summary>The animation block of a model's settings, or null when there is none yet.</summary>
    public static EchoObject? ReadAnimationBlock(EchoObject settings)
        => settings.TryGet(ModelImportKeys.Animation, out EchoObject block) && block.TagType == EchoType.Compound ? block : null;

    /// <summary>The animation block of a model's settings, created on first write.</summary>
    public static EchoObject AnimationBlock(EchoObject settings)
    {
        if (ReadAnimationBlock(settings) is { } block) return block;
        block = EchoObject.NewCompound();
        settings[ModelImportKeys.Animation] = block;
        return block;
    }

    /// <summary>The block holding one clip's settings, created on first write.</summary>
    public static EchoObject ClipBlock(EchoObject settings, string clipName)
    {
        EchoObject animation = AnimationBlock(settings);
        if (!animation.TryGet(AnimationImportSettings.ClipsKey, out EchoObject clips))
        {
            clips = EchoObject.NewCompound();
            animation[AnimationImportSettings.ClipsKey] = clips;
        }
        if (!clips.TryGet(clipName, out EchoObject clip))
        {
            clip = EchoObject.NewCompound();
            clips[clipName] = clip;
        }
        return clip;
    }

    public static EchoObject? ReadClipBlock(EchoObject settings, string clipName)
        => ReadAnimationBlock(settings) is { } animation && animation.TryGet(AnimationImportSettings.ClipsKey, out EchoObject clips)
            && clips.TryGet(clipName, out EchoObject clip) ? clip : null;

    /// <summary>A clip's events, timed in seconds of the take.</summary>
    public static List<ClipEvent> ReadEvents(EchoObject? clipBlock) => AnimationImportSettings.ReadEvents(clipBlock);

    public static void WriteEvents(EchoObject settings, string clipName, IReadOnlyList<ClipEvent> events)
        => ClipBlock(settings, clipName)[AnimationImportSettings.ClipEvents] = AnimationImportSettings.WriteEvents(events);

    public static Dictionary<string, string>? ReadHumanoidMap(EchoObject settings)
        => ReadAnimationBlock(settings) is { } block ? ReadSettings(block).HumanoidBoneMap : null;

    /// <summary>Replaces the stored humanoid map. An empty map goes back to the auto mapper.</summary>
    public static void WriteHumanoidMap(EchoObject settings, IReadOnlyDictionary<string, string> map)
    {
        var block = EchoObject.NewCompound();
        foreach (KeyValuePair<string, string> entry in map)
            block[entry.Key] = new EchoObject(entry.Value);
        AnimationBlock(settings)[AnimationImportSettings.HumanoidMapKey] = block;
    }

    /// <summary>The animation settings a model's settings hold, as the import reads them.</summary>
    public static AnimationImportSettings ReadSettings(EchoObject animationBlock)
    {
        var read = new AnimationImportSettings();
        read.Deserialize(animationBlock, new SerializationContext());
        return read;
    }

    public static Guid ExtractedMaterial(EchoObject settings, string materialName)
    {
        if (!settings.TryGet(ModelImportKeys.MaterialRemap, out EchoObject remap)) return Guid.Empty;
        if (!remap.TryGet(materialName, out EchoObject entry)) return Guid.Empty;
        return Guid.TryParse(entry.StringValue, out Guid guid) ? guid : Guid.Empty;
    }

    public static void SetExtractedMaterial(EchoObject settings, string materialName, Guid guid)
    {
        if (!settings.TryGet(ModelImportKeys.MaterialRemap, out EchoObject remap))
        {
            remap = EchoObject.NewCompound();
            settings[ModelImportKeys.MaterialRemap] = remap;
        }

        if (guid == Guid.Empty) remap.Remove(materialName);
        else remap[materialName] = new EchoObject(guid.ToString());
    }

    /// <summary>Writes a material out to a Materials folder beside the model and returns its GUID, or empty on failure.</summary>
    public static Guid ExtractMaterial(Material material, string modelRelativePath, string materialName)
    {
        EditorAssetBackend? backend = EditorAssetBackend.Instance;
        if (backend == null || Projects.Project.Current == null) return Guid.Empty;

        try
        {
            string modelFolder = Path.GetDirectoryName(modelRelativePath)?.Replace('\\', '/') ?? "";
            string relativeFolder = string.IsNullOrEmpty(modelFolder) ? "Materials" : modelFolder + "/Materials";
            string absoluteFolder = Projects.Project.Current.GetAbsolutePath(relativeFolder.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(absoluteFolder);

            string fileName = Utils.UniqueNames.ForFile(absoluteFolder, Sanitize(materialName), ".mat");
            EchoObject echo = Serializer.Serialize(typeof(object), material);
            File.WriteAllText(Path.Combine(absoluteFolder, fileName), echo.WriteToString());

            backend.InvalidateFolderIndex();
            return backend.ImportFile(relativeFolder + "/" + fileName);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Model] Could not extract the material '{materialName}': {ex.Message}");
            return Guid.Empty;
        }
    }

    private static string Sanitize(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars())
            name = name.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(name) ? "Material" : name;
    }
}
