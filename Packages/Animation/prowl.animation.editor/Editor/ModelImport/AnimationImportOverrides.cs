// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;

namespace Prowl.Editor.Importers;

/// <summary>Reads and writes the animation block of a model's import settings: the clips, events and humanoid map.</summary>
public static class AnimationImportOverrides
{
    /// <summary>The animation block of a model's settings, or null when there is none yet.</summary>
    public static EchoObject? ReadAnimationBlock(EchoObject settings)
        => settings.TryGet(AnimationModelImport.SettingsKey, out EchoObject block) && block.TagType == EchoType.Compound ? block : null;

    /// <summary>The animation block of a model's settings, created on first write.</summary>
    public static EchoObject AnimationBlock(EchoObject settings)
    {
        if (ReadAnimationBlock(settings) is { } block) return block;
        block = EchoObject.NewCompound();
        settings[AnimationModelImport.SettingsKey] = block;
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

    /// <summary>Reads component method events (<see cref="AnimationClipEvent"/>) timed in seconds of the take.</summary>
    public static List<AnimationClipEvent> ReadPropertyEvents(EchoObject? clipBlock) => AnimationImportSettings.ReadPropertyEvents(clipBlock);

    public static void WritePropertyEvents(EchoObject settings, string clipName, IReadOnlyList<AnimationClipEvent> events)
    {
        EchoObject block = ClipBlock(settings, clipName);
        if (events.Count == 0)
            block.Remove(AnimationImportSettings.ClipPropertyEvents);
        else
            block[AnimationImportSettings.ClipPropertyEvents] = AnimationImportSettings.WritePropertyEvents(events);
    }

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
}
