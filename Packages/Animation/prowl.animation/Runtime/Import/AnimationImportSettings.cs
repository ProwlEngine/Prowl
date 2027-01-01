// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Vector;

namespace Prowl.Runtime.AssetImporting;

/// <summary>
/// How a model's rig and clips are imported, stored under <see cref="AnimationModelImport.SettingsKey"/> in its import
/// settings. Written with the key names the model importer used before these moved, so old settings move over as they are.
/// </summary>
public sealed class AnimationImportSettings : ISerializable
{
    public const string ImportAnimationsKey = "importAnimations";
    public const string LoopAnimationsKey = "loopAnimations";
    public const string RigTypeKey = "rigType";
    public const string SampleRateKey = "animationSampleRate";
    public const string CompressAnimationsKey = "compressAnimations";

    /// <summary>Per clip settings, keyed by the clip's name in the file.</summary>
    public const string ClipsKey = "clips";

    /// <summary>Humanoid bone name to the skeleton bone playing it, as set in the Avatar editor.</summary>
    public const string HumanoidMapKey = "humanoidMap";

    public const string ClipName = "name";
    public const string ClipLoop = "loop";
    public const string ClipTrimStart = "trimStart";
    public const string ClipTrimEnd = "trimEnd";
    public const string ClipRotationOffset = "rotationOffset";
    public const string ClipRootTravel = "rootTravel";
    public const string ClipRootTurn = "rootTurn";
    public const string ClipRootHeight = "rootHeight";
    public const string ClipEvents = "events";

    /// <summary>Every key these settings use, in the order they are written.</summary>
    public static readonly string[] Keys =
        [ImportAnimationsKey, LoopAnimationsKey, RigTypeKey, SampleRateKey, CompressAnimationsKey, ClipsKey, HumanoidMapKey];

    /// <summary>Build the animation clips the file describes, and the component that plays them.</summary>
    public bool ImportAnimations = true;

    /// <summary>
    /// Whether imported clips loop. Model formats carry no looping flag of their own, so this is a
    /// choice the importer has to make rather than read. Looping suits the cycles most character
    /// animation ships as; a one-shot clip (a door, a chest, an emote) does not.
    /// </summary>
    public bool LoopAnimations = true;

    /// <summary>
    /// How the rig is built. Generic drives the bones as the file names them; Humanoid also maps them
    /// to the human body, so clips retarget onto any humanoid rig whatever its proportions.
    /// </summary>
    public ModelRigType RigType = ModelRigType.Generic;

    /// <summary>
    /// Frames per second clips are sampled at. Curves are resampled on import because a shipped game
    /// only ever samples, and frames compress and blend where curves do neither. Zero or less samples
    /// each clip at the rate it was authored at, or 30 if the file doesn't say.
    /// </summary>
    public float AnimationSampleRate = 0f;

    /// <summary>
    /// Whether animation clips are stored in a compressed format. Compressed clips are many times
    /// smaller, at the cost of slightly lower precision. A value of <see langword="false"/> keeps every
    /// frame at full precision. Humanoid clips are never compressed.
    /// </summary>
    public bool CompressAnimations = true;

    /// <summary>
    /// Per clip overrides, keyed by the name the clip has in the file. A clip with no entry takes the
    /// settings above.
    /// </summary>
    public Dictionary<string, ModelClipSettings>? ClipOverrides;

    /// <summary>
    /// Humanoid bone name to the skeleton bone playing it, applied over whatever the auto mapper found.
    /// An empty value clears a bone the auto mapper got wrong. Only read for a humanoid rig.
    /// </summary>
    public Dictionary<string, string>? HumanoidBoneMap;

    public void Serialize(ref EchoObject compound, SerializationContext ctx)
    {
        compound[ImportAnimationsKey] = new EchoObject(ImportAnimations);
        compound[LoopAnimationsKey] = new EchoObject(LoopAnimations);
        compound[RigTypeKey] = new EchoObject((int)RigType);
        compound[SampleRateKey] = new EchoObject(AnimationSampleRate);
        compound[CompressAnimationsKey] = new EchoObject(CompressAnimations);

        EchoObject clips = EchoObject.NewCompound();
        if (ClipOverrides != null)
            foreach (KeyValuePair<string, ModelClipSettings> entry in ClipOverrides)
                clips[entry.Key] = WriteClip(entry.Value);
        compound[ClipsKey] = clips;

        if (HumanoidBoneMap is { Count: > 0 })
        {
            EchoObject map = EchoObject.NewCompound();
            foreach (KeyValuePair<string, string> entry in HumanoidBoneMap)
                map[entry.Key] = new EchoObject(entry.Value);
            compound[HumanoidMapKey] = map;
        }
    }

    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        ImportAnimations = !value.TryGet(ImportAnimationsKey, out EchoObject? ia) || ia.BoolValue;
        LoopAnimations = !value.TryGet(LoopAnimationsKey, out EchoObject? la) || la.BoolValue;
        RigType = (ModelRigType)(value.TryGet(RigTypeKey, out EchoObject? rt) ? rt.IntValue : (int)ModelRigType.Generic);
        AnimationSampleRate = value.TryGet(SampleRateKey, out EchoObject? asr) ? asr.FloatValue : 0f;
        CompressAnimations = !value.TryGet(CompressAnimationsKey, out EchoObject? ca) || ca.BoolValue;
        ClipOverrides = ReadClips(value);
        HumanoidBoneMap = ReadHumanoidMap(value);
    }

    private static Dictionary<string, ModelClipSettings>? ReadClips(EchoObject settings)
    {
        if (!settings.TryGet(ClipsKey, out EchoObject clips) || clips.TagType != EchoType.Compound || clips.Tags.Count == 0) return null;

        var result = new Dictionary<string, ModelClipSettings>(clips.Tags.Count);
        foreach (KeyValuePair<string, EchoObject> entry in clips.Tags)
        {
            EchoObject value = entry.Value;
            result[entry.Key] = new ModelClipSettings
            {
                Name = value.TryGet(ClipName, out EchoObject n) && !string.IsNullOrWhiteSpace(n.StringValue) ? n.StringValue : null,
                Loop = value.TryGet(ClipLoop, out EchoObject l) ? l.BoolValue : null,
                TrimStart = value.TryGet(ClipTrimStart, out EchoObject ts) ? ts.FloatValue : 0f,
                TrimEnd = value.TryGet(ClipTrimEnd, out EchoObject te) ? te.FloatValue : 0f,
                RotationOffset = value.TryGet(ClipRotationOffset, out EchoObject ro) ? Serializer.Deserialize<Float3>(ro) : Float3.Zero,
                RootTravel = value.TryGet(ClipRootTravel, out EchoObject rt) ? rt.BoolValue : null,
                RootTurn = value.TryGet(ClipRootTurn, out EchoObject rr) ? rr.BoolValue : null,
                RootHeight = value.TryGet(ClipRootHeight, out EchoObject rh) ? rh.BoolValue : null,
                Events = ReadEvents(value) is { Count: > 0 } events ? events : null,
            };
        }
        return result;
    }

    private static EchoObject WriteClip(ModelClipSettings clip)
    {
        EchoObject block = EchoObject.NewCompound();
        if (clip.Name != null) block[ClipName] = new EchoObject(clip.Name);
        if (clip.Loop is bool loop) block[ClipLoop] = new EchoObject(loop);
        if (clip.TrimStart != 0f) block[ClipTrimStart] = new EchoObject(clip.TrimStart);
        if (clip.TrimEnd != 0f) block[ClipTrimEnd] = new EchoObject(clip.TrimEnd);
        if (!clip.RotationOffset.Equals(Float3.Zero)) block[ClipRotationOffset] = Serializer.Serialize(clip.RotationOffset);
        if (clip.RootTravel is bool travel) block[ClipRootTravel] = new EchoObject(travel);
        if (clip.RootTurn is bool turn) block[ClipRootTurn] = new EchoObject(turn);
        if (clip.RootHeight is bool height) block[ClipRootHeight] = new EchoObject(height);
        if (clip.Events is { Count: > 0 } events) block[ClipEvents] = WriteEvents(events);
        return block;
    }

    /// <summary>A clip's events, timed in seconds of the take. The kind is stored by name.</summary>
    public static List<ClipEvent> ReadEvents(EchoObject? clipBlock)
    {
        var events = new List<ClipEvent>();
        if (clipBlock == null || !clipBlock.TryGet(ClipEvents, out EchoObject list) || list.TagType != EchoType.List)
            return events;

        foreach (EchoObject entry in list.List)
        {
            if (!entry.TryGet("kind", out EchoObject kind) || !Enum.TryParse(kind.StringValue, out ClipEventKind parsed)) continue;
            events.Add(new ClipEvent
            {
                Kind = parsed,
                Time = entry.TryGet("time", out EchoObject t) ? t.FloatValue : 0f,
                Length = entry.TryGet("length", out EchoObject l) ? l.FloatValue : 0f,
                Name = entry.TryGet("name", out EchoObject n) ? n.StringValue : string.Empty,
                Option = entry.TryGet("option", out EchoObject o) ? o.IntValue : 0,
                BlendTime = entry.TryGet("blend", out EchoObject b) ? b.FloatValue : 0.1f,
            });
        }
        return events;
    }

    /// <summary>The list <see cref="ReadEvents"/> reads back.</summary>
    public static EchoObject WriteEvents(IReadOnlyList<ClipEvent> events)
    {
        EchoObject list = EchoObject.NewList();
        foreach (ClipEvent e in events)
        {
            EchoObject entry = EchoObject.NewCompound();
            entry["kind"] = new EchoObject(e.Kind.ToString());
            entry["time"] = new EchoObject(e.Time);
            entry["length"] = new EchoObject(e.Length);
            entry["name"] = new EchoObject(e.Name);
            entry["option"] = new EchoObject(e.Option);
            entry["blend"] = new EchoObject(e.BlendTime);
            list.ListAdd(entry);
        }
        return list;
    }

    private static Dictionary<string, string>? ReadHumanoidMap(EchoObject settings)
    {
        if (!settings.TryGet(HumanoidMapKey, out EchoObject map) || map.TagType != EchoType.Compound || map.Tags.Count == 0) return null;

        var result = new Dictionary<string, string>(map.Tags.Count);
        foreach (KeyValuePair<string, EchoObject> entry in map.Tags)
            result[entry.Key] = entry.Value.StringValue ?? string.Empty;
        return result;
    }
}

/// <summary>
/// What one clip of a model should become, for the clips that want something other than the defaults.
/// </summary>
public struct ModelClipSettings
{
    /// <summary>A new name for the clip, or null to keep the one in the file.</summary>
    public string? Name;

    /// <summary>Whether this clip loops, or null to take the import's setting.</summary>
    public bool? Loop;

    /// <summary>Seconds trimmed from the start of the clip.</summary>
    public float TrimStart;

    /// <summary>The clip's new end, in seconds from its original start. Zero keeps the original end.</summary>
    public float TrimEnd;

    /// <summary>
    /// Euler angles in degrees the whole character is turned by, about the model's origin. Its root motion
    /// turns with it, so a clip authored facing the wrong way both faces and travels the right way.
    /// </summary>
    public Float3 RotationOffset;

    /// <summary>
    /// Whether the body's travel across the ground moves the character instead of staying in the pose,
    /// or null for the default, which is on.
    /// </summary>
    public bool? RootTravel;

    /// <summary>Whether the body's turn moves the character, or null for the default, which is on.</summary>
    public bool? RootTurn;

    /// <summary>
    /// The clip's markers, timed in seconds of the take as the file holds it rather than of the trimmed
    /// clip, so changing the trim leaves each one on the moment it marks. Any the trim cuts away are dropped.
    /// </summary>
    public List<ClipEvent>? Events;

    /// <summary>
    /// Whether the body's rise and fall moves the character, or null for the default, which is off: a
    /// jump usually wants its height in the pose, over a controller that stays on the ground.
    /// </summary>
    public bool? RootHeight;

    public ModelClipSettings() { }
}

/// <summary>How a model's rig is built on import.</summary>
public enum ModelRigType
{
    /// <summary>No skeleton and no clips, for a model that is only geometry.</summary>
    None,
    /// <summary>Bones as the file names them.</summary>
    Generic,
    /// <summary>Bones mapped to the human body, so clips retarget across rigs.</summary>
    Humanoid,
}
