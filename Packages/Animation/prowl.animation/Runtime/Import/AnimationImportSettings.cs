// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;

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
    public const string ClipRootTravel = "rootTravel";
    public const string ClipRootTurn = "rootTurn";
    public const string ClipRootHeight = "rootHeight";
    public const string ClipEvents = "events";
    public const string ClipPropertyEvents = "propertyEvents";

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
                RootTravel = value.TryGet(ClipRootTravel, out EchoObject rt) ? rt.BoolValue : null,
                RootTurn = value.TryGet(ClipRootTurn, out EchoObject rr) ? rr.BoolValue : null,
                RootHeight = value.TryGet(ClipRootHeight, out EchoObject rh) ? rh.BoolValue : null,
                Events = ReadEvents(value) is { Count: > 0 } events ? events : null,
                PropertyEvents = ReadPropertyEvents(value) is { Count: > 0 } propEvents ? propEvents : null,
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
        if (clip.RootTravel is bool travel) block[ClipRootTravel] = new EchoObject(travel);
        if (clip.RootTurn is bool turn) block[ClipRootTurn] = new EchoObject(turn);
        if (clip.RootHeight is bool height) block[ClipRootHeight] = new EchoObject(height);
        if (clip.Events is { Count: > 0 } events) block[ClipEvents] = WriteEvents(events);
        if (clip.PropertyEvents is { Count: > 0 } propEvents) block[ClipPropertyEvents] = WritePropertyEvents(propEvents);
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

    /// <summary>Reads component method events (<see cref="AnimationClipEvent"/>) timed in seconds of the take.</summary>
    public static List<AnimationClipEvent> ReadPropertyEvents(EchoObject? clipBlock)
    {
        var events = new List<AnimationClipEvent>();
        if (clipBlock == null || !clipBlock.TryGet(ClipPropertyEvents, out EchoObject list) || list.TagType != EchoType.List)
            return events;

        foreach (EchoObject entry in list.List)
        {
            float time = entry.TryGet("time", out EchoObject t) ? t.FloatValue : 0f;
            float endTime = entry.TryGet("endTime", out EchoObject et) ? et.FloatValue : time;
            ProwlActionArgType argType = entry.TryGet("argType", out EchoObject at) && Enum.TryParse(at.StringValue, out ProwlActionArgType parsedArg)
                ? parsedArg
                : ProwlActionArgType.None;

            EngineObject? objParam = null;
            if (entry.TryGet("objectGuid", out EchoObject og) && Guid.TryParse(og.StringValue, out Guid guid) && guid != Guid.Empty)
                objParam = AssetDatabase.Get(guid);

            events.Add(new AnimationClipEvent
            {
                Time = time,
                EndTime = MathF.Max(time, endTime),
                RelativePath = entry.TryGet("path", out EchoObject p) ? p.StringValue ?? string.Empty : string.Empty,
                FunctionName = entry.TryGet("func", out EchoObject fn) ? fn.StringValue ?? string.Empty : string.Empty,
                StayFunctionName = entry.TryGet("stayFunc", out EchoObject sf) ? sf.StringValue ?? string.Empty : string.Empty,
                ExitFunctionName = entry.TryGet("exitFunc", out EchoObject ef) ? ef.StringValue ?? string.Empty : string.Empty,
                ArgType = argType,
                FloatParam = entry.TryGet("float", out EchoObject fp) ? fp.FloatValue : 0f,
                IntParam = entry.TryGet("int", out EchoObject ip) ? ip.IntValue : 0,
                BoolParam = entry.TryGet("bool", out EchoObject bp) && bp.BoolValue,
                StringParam = entry.TryGet("string", out EchoObject sp) ? sp.StringValue ?? string.Empty : string.Empty,
                ObjectParam = objParam,
            });
        }
        return events;
    }

    /// <summary>The list <see cref="ReadPropertyEvents"/> reads back.</summary>
    public static EchoObject WritePropertyEvents(IReadOnlyList<AnimationClipEvent> events)
    {
        EchoObject list = EchoObject.NewList();
        foreach (AnimationClipEvent e in events)
        {
            EchoObject entry = EchoObject.NewCompound();
            entry["time"] = new EchoObject(e.Time);
            if (e.IsRange)
                entry["endTime"] = new EchoObject(e.EndTime);
            if (!string.IsNullOrEmpty(e.RelativePath))
                entry["path"] = new EchoObject(e.RelativePath);
            entry["func"] = new EchoObject(e.FunctionName);
            if (!string.IsNullOrEmpty(e.StayFunctionName))
                entry["stayFunc"] = new EchoObject(e.StayFunctionName);
            if (!string.IsNullOrEmpty(e.ExitFunctionName))
                entry["exitFunc"] = new EchoObject(e.ExitFunctionName);
            entry["argType"] = new EchoObject(e.ArgType.ToString());

            switch (e.ArgType)
            {
                case ProwlActionArgType.Float:
                    entry["float"] = new EchoObject(e.FloatParam);
                    break;
                case ProwlActionArgType.Int:
                    entry["int"] = new EchoObject(e.IntParam);
                    break;
                case ProwlActionArgType.Bool:
                    entry["bool"] = new EchoObject(e.BoolParam);
                    break;
                case ProwlActionArgType.String:
                    entry["string"] = new EchoObject(e.StringParam);
                    break;
                case ProwlActionArgType.Object:
                    if (e.ObjectParam is Asset assetParam && assetParam.IsValid() && assetParam.AssetID != Guid.Empty)
                        entry["objectGuid"] = new EchoObject(assetParam.AssetID.ToString());
                    break;
            }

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
    /// Component method invocation events authored on this clip, timed in seconds of the take (before trimming)
    /// so changing trim bounds leaves events anchored to the moment they mark. Re-applied on every reimport.
    /// </summary>
    public List<AnimationClipEvent>? PropertyEvents;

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
    /// <summary>No skeleton rig; node and blend-shape animations import directly as editable property curve tracks on AnimationClips.</summary>
    Property,
}
