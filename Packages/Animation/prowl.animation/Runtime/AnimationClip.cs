// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;

using Prowl.Echo;
using Prowl.Motion;

using MotionAvatar = Prowl.Motion.Avatar;
using MotionClip = Prowl.Motion.AnimationClipBase;

namespace Prowl.Runtime;

/// <summary>What a clip stores, which decides which rigs can play it.</summary>
public enum AnimationClipKind
{
    /// <summary>Bone transforms for one skeleton. Plays on that rig, or on one matching it by bone name.</summary>
    Skeletal,
    /// <summary>Muscle space, baked through a humanoid avatar. Plays on any humanoid rig.</summary>
    Humanoid,
}

/// <summary>An animation clip: the encoded Motion clip, the rig it was authored on, and its settings.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class AnimationClip : Asset, ISerializable
{
    // Serialized for the inspector's read-only field list; the asset writes its own data in Serialize.
    [SerializeField] private Avatar? _avatar;
    [SerializeField] private bool _loop = true;
    [SerializeField] private string _sourceName = string.Empty;
    [SerializeField] private EventList _events = new();
    [SerializeField] private float _takeStart;

    private AnimationClipKind _kind;
    private float _duration;
    private int _frameCount;
    private byte[]? _payload;

    [NonSerialized] private MotionClip? _skeletal;
    [NonSerialized] private HumanoidClip? _humanoid;
    [NonSerialized] private Dictionary<MotionAvatar, MotionClip>? _bound;
    [NonSerialized] private bool _decodeFailed;
    // The event list's version the decoded clip was built from; the clip is decoded again once the list moves past it.
    [NonSerialized] private int _decodedEventsVersion;

    public AnimationClip() : base("Animation") { }

    public AnimationClipKind Kind { get { EnsureLoaded(); return _kind; } }

    /// <summary>Clip length in seconds, readable without decoding the payload.</summary>
    public float Duration { get { EnsureLoaded(); return _duration; } }

    public int FrameCount { get { EnsureLoaded(); return _frameCount; } }

    /// <summary>The rig the clip was authored on. A humanoid clip uses it only to preview.</summary>
    public Avatar? Avatar
    {
        get { EnsureLoaded(); return _avatar; }
        set { EnsureLoaded(); _avatar = value; }
    }

    /// <summary>Whether playback wraps or holds the final pose.</summary>
    public bool Loop
    {
        get { EnsureLoaded(); return _loop; }
        set { EnsureLoaded(); _loop = value; }
    }

    /// <summary>The clip's name in the file it was imported from, which its import settings are keyed on.</summary>
    public string SourceName
    {
        get { EnsureLoaded(); return _sourceName; }
        set { EnsureLoaded(); _sourceName = value ?? string.Empty; }
    }

    /// <summary>
    /// The clip's markers, handed to Motion when the clip is decoded. Adding, removing or replacing an
    /// event makes the next <see cref="GetClip"/> decode the clip again with the new list. Changing a
    /// field of an event already in the list does not: assign the edited event back to its slot so the
    /// list sees the change. A clip that was already handed to an animator keeps the events it had.
    /// </summary>
    public IList<ClipEvent> Events
    {
        get { EnsureLoaded(); return _events; }
    }

    /// <summary>Where in the take the clip starts, in seconds, as the import cut it.</summary>
    public float TakeStart
    {
        get { EnsureLoaded(); return _takeStart; }
        set { EnsureLoaded(); _takeStart = value; }
    }

    /// <summary>
    /// The skeleton the clip was authored on, from its <see cref="Avatar"/>. Null when the avatar is
    /// missing.
    /// </summary>
    public Skeleton? Skeleton
    {
        get
        {
            EnsureLoaded();
            Avatar? avatar = _avatar;
            return avatar.IsNotValid() ? null : avatar.Skeleton;
        }
    }

    /// <summary>
    /// The clip Motion plays, decoded on first use and bound to <paramref name="target"/> when humanoid.
    /// Null while a skeletal clip's rig is still loading, or when the payload is missing.
    /// </summary>
    public MotionClip? GetClip(MotionAvatar? target)
    {
        EnsureLoaded();
        if (_payload == null || _decodeFailed)
            return null;

        // Motion bakes the events into the decoded clip, so a changed list needs a fresh decode.
        if (_events.Version != _decodedEventsVersion)
        {
            _skeletal = null;
            _humanoid = null;
            _bound = null;
            _decodedEventsVersion = _events.Version;
        }

        return _kind == AnimationClipKind.Humanoid ? BindHumanoid(target) : DecodeSkeletal();
    }

    private MotionClip? DecodeSkeletal()
    {
        if (_skeletal != null)
            return _skeletal;

        Avatar? avatar = _avatar;
        if (avatar.IsNotValid() || avatar.Skeleton == null)
            return null;

        Skeleton skeleton = avatar.Skeleton;
        _skeletal = Decode(reader => MotionBinary.ReadClip(reader, skeleton, MotionEvents()));
        return _skeletal;
    }

    private MotionClip? BindHumanoid(MotionAvatar? target)
    {
        _humanoid ??= Decode(reader => MotionBinary.ReadHumanoidClip(reader, MotionEvents()));
        if (_humanoid == null || target is not { IsHuman: true })
            return null;

        _bound ??= [];
        if (_bound.TryGetValue(target, out MotionClip? bound))
            return bound;

        bound = _humanoid.Bind(target);
        _bound[target] = bound;
        return bound;
    }

    private AnimationEvent[] MotionEvents()
    {
        var events = new AnimationEvent[_events.Count];
        for (int i = 0; i < events.Length; i++) events[i] = _events[i].ToMotion(_duration);
        return events;
    }

    private T? Decode<T>(Func<BinaryReader, T> read) where T : class
    {
        try
        {
            using var stream = new MemoryStream(_payload!);
            using var reader = new BinaryReader(stream);
            return read(reader);
        }
        catch (Exception ex)
        {
            _decodeFailed = true;
            Debug.LogError($"[AnimationClip] '{Name}' could not be decoded: {ex.Message}");
            return null;
        }
    }

    /// <summary>Builds an asset around a clip authored for one skeleton.</summary>
    public static AnimationClip FromSkeletal(MotionClip clip, Avatar? avatar, string? name = null, IEnumerable<ClipEvent>? events = null)
    {
        ArgumentNullException.ThrowIfNull(clip);
        AnimationClip asset = Create(AnimationClipKind.Skeletal, clip.Duration, clip.FrameCount, avatar, name, events, writer => MotionBinary.Write(writer, clip));
        if (events == null) asset._skeletal = clip;
        return asset;
    }

    /// <summary>Builds an asset around a clip baked into muscle space.</summary>
    public static AnimationClip FromHumanoid(HumanoidClip clip, Avatar? avatar, string? name = null, IEnumerable<ClipEvent>? events = null)
    {
        ArgumentNullException.ThrowIfNull(clip);
        AnimationClip asset = Create(AnimationClipKind.Humanoid, clip.Duration, clip.FrameCount, avatar, name, events, writer => MotionBinary.Write(writer, clip));
        if (events == null) asset._humanoid = clip;
        return asset;
    }

    private static AnimationClip Create(AnimationClipKind kind, float duration, int frames, Avatar? avatar, string? name,
        IEnumerable<ClipEvent>? events, Action<BinaryWriter> write)
    {
        var asset = new AnimationClip
        {
            Name = name ?? "Animation",
            _avatar = avatar,
            _kind = kind,
            _duration = duration,
            _frameCount = frames,
        };
        if (events != null) asset._events = new EventList([.. events]);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
            write(writer);
        asset._payload = stream.ToArray();
        return asset;
    }

    protected override void OnUnload()
    {
        _skeletal = null;
        _humanoid = null;
        _bound = null;
    }

    protected override long EstimateBytes() => (_payload?.Length ?? 0) * 3L;

    public void Serialize(ref EchoObject value, SerializationContext ctx)
    {
        SerializeHeader(value);
        value.Add("Kind", new EchoObject((int)_kind));
        value.Add("Loop", new EchoObject(_loop));
        value.Add("SourceName", new EchoObject(_sourceName));
        value.Add("Duration", new EchoObject(_duration));
        value.Add("FrameCount", new EchoObject(_frameCount));
        value.Add("Avatar", Serializer.Serialize(typeof(Avatar), _avatar, ctx));
        value.Add("Events", Serializer.Serialize(new List<ClipEvent>(_events), ctx));
        value.Add("TakeStart", new EchoObject(_takeStart));
        value.Add("Clip", new EchoObject(_payload ?? Array.Empty<byte>()));
    }

    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        DeserializeHeader(value);
        _kind = (AnimationClipKind)(value.Get("Kind")?.IntValue ?? 0);
        _loop = value.Get("Loop")?.BoolValue ?? true;
        _sourceName = value.Get("SourceName")?.StringValue ?? string.Empty;
        _duration = value.Get("Duration")?.FloatValue ?? 0f;
        _frameCount = value.Get("FrameCount")?.IntValue ?? 0;
        _avatar = Serializer.Deserialize<Avatar>(value.Get("Avatar"), ctx);
        _events = new EventList(value.Get("Events") is { } events ? Serializer.Deserialize<List<ClipEvent>>(events, ctx) ?? [] : []);
        _takeStart = value.Get("TakeStart")?.FloatValue ?? 0f;

        byte[]? payload = value.Get("Clip")?.ByteArrayValue;
        _payload = payload is { Length: > 0 } ? payload : null;
        _decodeFailed = false;
    }

    /// <summary>The clip's events, counting every change so the clip knows when its decoded copy is out of date.</summary>
    private sealed class EventList : Collection<ClipEvent>
    {
        public int Version { get; private set; }

        public EventList() { }

        public EventList(List<ClipEvent> items) : base(items) { }

        protected override void InsertItem(int index, ClipEvent item)
        {
            ArgumentNullException.ThrowIfNull(item);
            base.InsertItem(index, item);
            Version++;
        }

        protected override void SetItem(int index, ClipEvent item)
        {
            ArgumentNullException.ThrowIfNull(item);
            base.SetItem(index, item);
            Version++;
        }

        protected override void RemoveItem(int index)
        {
            base.RemoveItem(index);
            Version++;
        }

        protected override void ClearItems()
        {
            base.ClearItems();
            Version++;
        }
    }
}
