// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;

using Prowl.Echo;
using Prowl.Ember;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using PropertyID = Prowl.Graphite.PropertyID;
using PropertySet = Prowl.Graphite.PropertySet;

namespace Prowl.Runtime.Rendering;

/// <summary>
/// One setting of a <see cref="VolumeComponent"/>. A volume only changes the settings it overrides, every other one
/// keeps what the volumes under it decided.
/// </summary>
public abstract class VolumeParameter
{
    /// <summary>Whether a volume holding this parameter changes the setting.</summary>
    public bool Override;

    public abstract Type ValueType { get; }

    // An enum value's bits as an int, without boxing
    internal abstract int EnumBits { get; }

    public abstract object? BoxedValue { get; set; }

    /// <summary>Moves this value toward <paramref name="to"/>'s by <paramref name="t"/>, 0 to 1.</summary>
    public abstract void Interpolate(VolumeParameter to, float t);

    /// <summary>Takes <paramref name="from"/>'s value, leaving the override flag alone.</summary>
    public abstract void CopyValue(VolumeParameter from);
}

/// <summary>
/// A setting of type <typeparamref name="T"/>. Floats, ints, uints, colours, vectors and matrices blend linearly, everything else
/// (bools, enums, textures) switches over at half way.
/// </summary>
public class VolumeParameter<T> : VolumeParameter
{
    [ReloadIgnore] private static readonly Func<T, T, float, T>? s_lerp = VolumeLerp.For<T>();

    public T Value = default!;

    public VolumeParameter() { }

    public VolumeParameter(T value, bool overridden = false)
    {
        Value = value;
        Override = overridden;
    }

    public override Type ValueType => typeof(T);

    internal override int EnumBits => Unsafe.SizeOf<T>() switch
    {
        1 => Unsafe.As<T, byte>(ref Value),
        2 => Unsafe.As<T, short>(ref Value),
        8 => (int)Unsafe.As<T, long>(ref Value),
        _ => Unsafe.As<T, int>(ref Value),
    };

    public override object? BoxedValue
    {
        get => Value;
        set => Value = (T)value!;
    }

    /// <summary>Sets the value and overrides it.</summary>
    public void Set(T value)
    {
        Value = value;
        Override = true;
    }

    public virtual T Interpolate(T from, T to, float t) => s_lerp != null ? s_lerp(from, to, t) : t >= 0.5f ? to : from;

    public override void Interpolate(VolumeParameter to, float t)
    {
        if (to is VolumeParameter<T> other) Value = t >= 1f ? other.Value : Interpolate(Value, other.Value, t);
    }

    public override void CopyValue(VolumeParameter from)
    {
        if (from is VolumeParameter<T> other) Value = other.Value;
    }

    public static implicit operator T(VolumeParameter<T> parameter) => parameter.Value;

    public override string ToString() => $"{Value}{(Override ? " (overridden)" : "")}";
}

internal static class VolumeLerp
{
    public static Func<T, T, float, T>? For<T>()
    {
        object? lerp = typeof(T) switch
        {
            Type t when t == typeof(float) => (Func<float, float, float, float>)((a, b, x) => a + (b - a) * x),
            Type t when t == typeof(double) => (Func<double, double, float, double>)((a, b, x) => a + (b - a) * x),
            Type t when t == typeof(int) => (Func<int, int, float, int>)Int,
            Type t when t == typeof(uint) => (Func<uint, uint, float, uint>)((a, b, x) => (uint)Math.Round(a + ((double)b - a) * x)),
            Type t when t == typeof(Color) => (Func<Color, Color, float, Color>)((a, b, x) => Color.Lerp(a, b, x)),
            Type t when t == typeof(Float2) => (Func<Float2, Float2, float, Float2>)((a, b, x) => Maths.Lerp(a, b, x)),
            Type t when t == typeof(Float3) => (Func<Float3, Float3, float, Float3>)((a, b, x) => Maths.Lerp(a, b, x)),
            Type t when t == typeof(Float4) => (Func<Float4, Float4, float, Float4>)((a, b, x) => Maths.Lerp(a, b, x)),
            Type t when t == typeof(Int2) => (Func<Int2, Int2, float, Int2>)((a, b, x) => new Int2(Int(a.X, b.X, x), Int(a.Y, b.Y, x))),
            Type t when t == typeof(Int3) => (Func<Int3, Int3, float, Int3>)((a, b, x) => new Int3(Int(a.X, b.X, x), Int(a.Y, b.Y, x), Int(a.Z, b.Z, x))),
            Type t when t == typeof(Int4) => (Func<Int4, Int4, float, Int4>)((a, b, x) => new Int4(Int(a.X, b.X, x), Int(a.Y, b.Y, x), Int(a.Z, b.Z, x), Int(a.W, b.W, x))),
            Type t when t == typeof(Float4x4) => (Func<Float4x4, Float4x4, float, Float4x4>)((a, b, x)
                => new Float4x4(Maths.Lerp(a.C0, b.C0, x), Maths.Lerp(a.C1, b.C1, x), Maths.Lerp(a.C2, b.C2, x), Maths.Lerp(a.C3, b.C3, x))),
            _ => null,
        };
        return lerp as Func<T, T, float, T>;
    }

    private static int Int(int a, int b, float x) => (int)MathF.Round(a + (b - a) * x);
}

/// <summary>Where a <see cref="VolumeComponent"/> sits in the editor's Add Override menu, such as "Image/Bloom".</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class VolumeComponentMenuAttribute(string path) : Attribute
{
    public string Path { get; } = path;
}

/// <summary>
/// The settings of one effect a camera draws with, as <see cref="VolumeParameter{T}"/> fields that volumes blend.
/// A component makes its Graphite <see cref="RenderFeature"/> through <see cref="VolumeComponent{TFeature}"/>; each
/// camera keeps its own feature per component type. The values a component is made with are its defaults, which
/// apply where no volume overrides them and should leave the effect off (<see cref="IsActive"/> false).
/// </summary>
public abstract class VolumeComponent
{
    private static readonly ReloadCache<Type, FieldInfo[]> s_parameterFields = new(CollectParameters);

    /// <summary>When false the component is left out of its profile's blending, as if it were removed.</summary>
    public bool Active = true;

    /// <summary>Whether the blended values call for the effect at all, such as a bloom intensity above 0.</summary>
    public virtual bool IsActive => true;

    /// <summary>Whether the effect traces the scene SDF, so the scene keeps one only while an active component does.</summary>
    public virtual bool ReadsSceneSdf => false;

    /// <summary>The parameter fields of a component type, in declaration order.</summary>
    public static FieldInfo[] ParameterFields(Type type) => s_parameterFields[type];

    /// <summary>The component's parameters, in declaration order.</summary>
    public IEnumerable<VolumeParameter> Parameters
    {
        get
        {
            foreach (FieldInfo info in ParameterFields(GetType()))
                if (info.GetValue(this) is VolumeParameter parameter) yield return parameter;
        }
    }

    /// <summary>Sets every parameter's override flag.</summary>
    public void SetAllOverrides(bool overridden)
    {
        foreach (VolumeParameter parameter in Parameters) parameter.Override = overridden;
    }

    /// <summary>The menu path the editor lists the component under.</summary>
    public static string MenuPath(Type type)
        => type.GetCustomAttribute<VolumeComponentMenuAttribute>()?.Path ?? "Custom/" + type.Name;

    /// <summary>Makes the component's feature for a camera. Each camera makes its own.</summary>
    protected internal abstract RenderFeature CreateRenderFeature(Renderer renderer);

    /// <summary>Copies the blended values into the camera's feature, before each frame it draws. Main thread.</summary>
    protected internal abstract void ApplyToFeature(RenderFeature feature, Camera camera);

    [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
        Justification = "Volume component types keep their fields, which the application's trim configuration must preserve.")]
    private static FieldInfo[] CollectParameters(Type type)
    {
        var chain = new List<Type>();
        for (Type? current = type; current != null && current != typeof(VolumeComponent); current = current.BaseType)
            chain.Add(current);
        chain.Reverse();

        var fields = new List<FieldInfo>();
        foreach (Type declaring in chain)
            foreach (FieldInfo field in declaring.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(f => f.HasMetadataToken() ? f.MetadataToken : 0))
                if (typeof(VolumeParameter).IsAssignableFrom(field.FieldType) && !field.IsDefined(typeof(SerializeIgnoreAttribute)))
                    fields.Add(field);
        return [.. fields];
    }
}

/// <summary>A volume component drawn by one Graphite feature of type <typeparamref name="TFeature"/>.</summary>
public abstract class VolumeComponent<TFeature> : VolumeComponent where TFeature : RenderFeature
{
    protected abstract TFeature CreateFeature(Renderer renderer);

    protected abstract void Apply(TFeature feature, Camera camera);

    protected internal sealed override RenderFeature CreateRenderFeature(Renderer renderer) => CreateFeature(renderer);

    protected internal sealed override void ApplyToFeature(RenderFeature feature, Camera camera) => Apply((TFeature)feature, camera);
}

/// <summary>
/// A set of <see cref="VolumeComponent"/>s, at most one of each type, which a <see cref="Volume"/> or a camera's base
/// profile applies. Their order does not matter: features run in the order of their Graphite slot.
/// </summary>
[CreateAssetMenu("Volume Profile", Extension = ".volume", Order = 1210)]
public sealed class VolumeProfile : Asset
{
    public List<VolumeComponent> Components = [];

    public VolumeProfile() : base("Volume Profile") { }

    /// <summary>The components, loading the profile first if it is not loaded.</summary>
    public IReadOnlyList<VolumeComponent> Loaded
    {
        get
        {
            EnsureLoaded();
            return Components;
        }
    }

    public bool Has<T>() where T : VolumeComponent => Has(typeof(T));

    public bool Has(Type type) => Get(type) != null;

    public T? Get<T>() where T : VolumeComponent => (T?)Get(typeof(T));

    public VolumeComponent? Get(Type type)
    {
        foreach (VolumeComponent component in Loaded)
            if (component != null && component.GetType() == type) return component;
        return null;
    }

    public bool TryGet<T>(out T component) where T : VolumeComponent
    {
        component = Get<T>()!;
        return component != null;
    }

    /// <summary>Adds a component of type <typeparamref name="T"/>, or returns the one already there.</summary>
    public T Add<T>(bool overrideAll = false) where T : VolumeComponent => (T)Add(typeof(T), overrideAll);

    /// <inheritdoc cref="Add{T}(bool)"/>
    [UnconditionalSuppressMessage("Trimming", "IL2067:DynamicallyAccessedMembers", Justification = "Volume components keep their parameterless constructor by contract.")]
    public VolumeComponent Add(Type type, bool overrideAll = false)
    {
        if (!typeof(VolumeComponent).IsAssignableFrom(type) || type.IsAbstract)
            throw new ArgumentException($"{type.Name} is not a volume component.", nameof(type));
        VolumeComponent? existing = Get(type);
        if (existing != null) return existing;

        var component = (VolumeComponent)Activator.CreateInstance(type)!;
        if (overrideAll) component.SetAllOverrides(true);
        Components.Add(component);
        return component;
    }

    public bool Remove<T>() where T : VolumeComponent => Remove(typeof(T));

    public bool Remove(Type type)
    {
        VolumeComponent? existing = Get(type);
        return existing != null && Components.Remove(existing);
    }

    /// <summary>The base profile new cameras get: ACES tonemapping and auto exposure.</summary>
    public static VolumeProfile CreateCameraDefault(string name)
    {
        var profile = new VolumeProfile { Name = name };
        profile.Add<Tonemapping>().Mode.Set(TonemappingMode.ACES);
        profile.Add<AutoExposure>().Enabled.Set(true);
        return profile;
    }

    /// <summary>A runtime copy of this profile, owned by the caller.</summary>
    public VolumeProfile Clone()
    {
        EnsureLoaded();
        VolumeProfile copy = ObjectCopy.Clone(this);
        copy.Name = Name;
        return copy;
    }
}

/// <summary>
/// Applies a <see cref="VolumeProfile"/> to the cameras that listen to its layer: everywhere when global, otherwise
/// inside its box, fading in over <see cref="BlendDistance"/> outside it. Volumes apply from lowest to highest
/// <see cref="Priority"/>, over the camera's base profile.
/// </summary>
[AddComponentMenu("Rendering/Volume")]
[ExecuteAlways]
public sealed class Volume : Component
{
    /// <summary>Applies everywhere rather than in its box.</summary>
    public bool IsGlobal = true;

    /// <summary>The box the volume applies in, in the GameObject's local space.</summary>
    [ShowIf(nameof(IsLocal))] public Float3 Size = new(10f, 10f, 10f);

    /// <summary>How far outside the box the volume fades in from nothing, in world units.</summary>
    [ShowIf(nameof(IsLocal))] public float BlendDistance;

    [Range(0f, 1f)] public float Weight = 1f;

    /// <summary>Volumes apply in ascending priority, so the highest has the last word.</summary>
    public float Priority;

    /// <summary>The profile as saved: an asset, or a profile embedded in the scene.</summary>
    public VolumeProfile? SharedProfile;

    [SerializeIgnore, NonSerialized, NotHeld] private VolumeProfile? _instance;

    private bool IsLocal => !IsGlobal;

    /// <summary>
    /// This volume's own copy of its profile, made from <see cref="SharedProfile"/> on first use so runtime changes
    /// never reach the asset or other volumes.
    /// </summary>
    public VolumeProfile Profile
    {
        get
        {
            if (_instance.IsNotValid())
                _instance = SharedProfile.IsValid() ? SharedProfile.Clone() : new VolumeProfile();
            return _instance;
        }
        set => _instance = value;
    }

    public bool HasInstantiatedProfile => _instance.IsValid();

    /// <summary>The profile blending reads: the instance when one was made, else the shared profile.</summary>
    public VolumeProfile? EffectiveProfile => _instance.IsValid() ? _instance : SharedProfile;

    protected internal override void JoinWorld(Scene world)
    {
        if (!world._volumeList.Contains(this)) world._volumeList.Add(this);
    }

    protected internal override void LeaveWorld(Scene world) => world._volumeList.Remove(this);

    protected override void OnDispose()
    {
        if (_instance.IsValid() && !_instance.IsFromDatabase) _instance.Dispose();
        _instance = null;
        base.OnDispose();
    }

    /// <summary>How much of the volume reaches a point: 1 inside or when global, falling to 0 at the blend distance.</summary>
    public float Falloff(Float3 point)
    {
        if (IsGlobal) return 1f;
        Float3 local = Transform.InverseTransformPoint(point);
        Float3 half = Maths.Abs(Size) * 0.5f;
        Float3 closest = Maths.Clamp(local, -half, half);
        if (closest == local) return 1f;

        float distance = Float3.Distance(Transform.TransformPoint(closest), point);
        float blend = MathF.Max(BlendDistance, 0f);
        return blend <= 0f || distance >= blend ? 0f : 1f - distance / blend;
    }

    public override void DrawGizmos()
    {
        if (IsGlobal) return;
        using GizmoBuilder.HitboxLineScope hitbox = Debug.GizmoHitboxLines();
        DrawBox(Maths.Abs(Size) * 0.5f, 0f, new Color(0.35f, 0.85f, 0.45f, 1f));
    }

    public override void DrawGizmosSelected()
    {
        if (IsGlobal || BlendDistance <= 0f) return;
        DrawBox(Maths.Abs(Size) * 0.5f, BlendDistance, new Color(0.35f, 0.85f, 0.45f, 0.4f));
    }

    // The box in local space, grown by a world distance along each local axis
    private void DrawBox(Float3 half, float grow, Color color)
    {
        Float3 scale = Maths.Max(Maths.Abs(Transform.LossyScale), new Float3(1e-4f));
        Float3 extent = half + new Float3(grow / scale.X, grow / scale.Y, grow / scale.Z);
        Span<Float3> c = stackalloc Float3[8];
        for (int i = 0; i < 8; i++)
            c[i] = Transform.TransformPoint(new Float3((i & 1) != 0 ? extent.X : -extent.X, (i & 2) != 0 ? extent.Y : -extent.Y, (i & 4) != 0 ? extent.Z : -extent.Z));
        for (int i = 0; i < 8; i++)
            for (int axis = 1; axis < 8; axis <<= 1)
                if ((i & axis) == 0)
                    Debug.DrawLine(c[i], c[i | axis], color);
    }
}

/// <summary>
/// A camera's blended volume settings: one component per type, from the type's defaults, then the camera's base
/// profile, then each volume it listens to, and the Graphite features those values drive. Features belong to the
/// camera and are never shared. A component whose values turn it off keeps its feature for a short while
/// (<see cref="DeactivationFrames"/>), so a fade through zero does not rebuild the view each frame.
/// </summary>
public sealed class VolumeStack : IDisposable
{
    /// <summary>Resolves an effect stays on for after its values turned it off.</summary>
    public const int DeactivationFrames = 30;

    private static readonly ReloadCache<Type, VolumeComponent> s_defaults = new(CreateDefault);

    [UnconditionalSuppressMessage("Trimming", "IL2067:DynamicallyAccessedMembers",
        Justification = "Volume component types keep their parameterless constructors, which the application's trim configuration must preserve.")]
    private static VolumeComponent CreateDefault(Type type) => (VolumeComponent)Activator.CreateInstance(type)!;

    private sealed class Entry(VolumeComponent blended, FieldInfo[] fields)
    {
        public readonly VolumeComponent Blended = blended;
        public readonly FieldInfo[] Fields = fields;
        public readonly VolumeParameter[] Targets = [.. fields.Select(f => (VolumeParameter)f.GetValue(blended)!)];
        public readonly VolumeParameter?[] Defaults = [.. fields.Select(f => f.GetValue(s_defaults[blended.GetType()]) as VolumeParameter)];
        public bool Present;
        public bool Active;
        public int InactiveFrames;
        public RenderFeature? Feature;
        public Renderer? FeatureRenderer;
    }

    private readonly Dictionary<Type, Entry> _entries = [];
    private readonly List<Entry> _order = [];
    private readonly List<(Volume Volume, VolumeProfile Profile, float Weight)> _contributing = [];
    private static readonly List<Volume> s_noVolumes = [];

    /// <summary>The blended component of type <typeparamref name="T"/> from the last resolve, null when no profile has one.</summary>
    public T? Get<T>() where T : VolumeComponent
        => _entries.TryGetValue(typeof(T), out Entry? entry) && (entry.Present || entry.Active) ? (T)entry.Blended : null;

    /// <summary>Whether the effect of type <typeparamref name="T"/> runs after the last resolve.</summary>
    public bool IsActive<T>() where T : VolumeComponent => IsActive(typeof(T));

    public bool IsActive(Type type) => _entries.TryGetValue(type, out Entry? entry) && entry.Active;

    /// <summary>The component types whose effects run after the last resolve.</summary>
    public IEnumerable<Type> ActiveTypes
    {
        get
        {
            foreach (Entry entry in _order)
                if (entry.Active) yield return entry.Blended.GetType();
        }
    }

    /// <summary>Whether any effect that runs after the last resolve traces the scene SDF.</summary>
    public bool ReadsSceneSdf
    {
        get
        {
            foreach (Entry entry in _order)
                if (entry.Active && entry.Blended.ReadsSceneSdf) return true;
            return false;
        }
    }

    /// <summary>
    /// Blends the volumes of <paramref name="scene"/> on the layers of <paramref name="mask"/> at
    /// <paramref name="position"/>, over <paramref name="baseProfile"/>.
    /// </summary>
    public void Resolve(Scene? scene, Float3 position, LayerMask mask, VolumeProfile? baseProfile)
    {
        foreach (Entry entry in _order) entry.Present = false;

        if (baseProfile.IsValid())
            MarkPresent(baseProfile);

        _contributing.Clear();
        List<Volume> volumes = scene.IsValid() ? scene._volumeList : s_noVolumes;
        for (int i = 0; i < volumes.Count; i++)
        {
            Volume volume = volumes[i];
            if (volume.IsNotValid() || !volume.EnabledInHierarchy) continue;
            if (!mask.HasLayer(volume.GameObject.LayerIndex)) continue;
            VolumeProfile? profile = volume.EffectiveProfile;
            if (profile.IsNotValid()) continue;
            float weight = Maths.Clamp(volume.Weight, 0f, 1f);
            if (weight <= 0f) continue;
            weight *= volume.Falloff(position);
            if (weight <= 0f) continue;
            _contributing.Add((volume, profile, weight));
            MarkPresent(profile);
        }
        SortByPriority(_contributing);

        foreach (Entry entry in _order)
        {
            if (!entry.Present && !entry.Active) continue;
            for (int i = 0; i < entry.Targets.Length; i++)
            {
                VolumeParameter target = entry.Targets[i];
                if (entry.Defaults[i] is { } source) target.CopyValue(source);
                target.Override = false;
            }
        }

        if (baseProfile.IsValid())
            Apply(baseProfile, 1f);
        foreach ((_, VolumeProfile profile, float weight) in _contributing)
            Apply(profile, weight);

        foreach (Entry entry in _order)
        {
            if (entry.Present && IsActiveSafe(entry.Blended))
            {
                entry.Active = true;
                entry.InactiveFrames = 0;
            }
            else if (entry.Active && ++entry.InactiveFrames > DeactivationFrames)
            {
                entry.Active = false;
                entry.InactiveFrames = 0;
            }
        }
    }

    // Stable insertion sort, so equal priorities keep the order the volumes were enabled in
    private static void SortByPriority(List<(Volume Volume, VolumeProfile Profile, float Weight)> volumes)
    {
        for (int i = 1; i < volumes.Count; i++)
        {
            var item = volumes[i];
            int j = i - 1;
            for (; j >= 0 && volumes[j].Volume.Priority > item.Volume.Priority; j--)
                volumes[j + 1] = volumes[j];
            volumes[j + 1] = item;
        }
    }

    private static bool IsActiveSafe(VolumeComponent component)
    {
        try { return component.IsActive; }
        catch (Exception e)
        {
            Debug.LogErrorOnce($"VolumeComponent.IsActive.{component.GetType().Name}", $"{component.GetType().Name}.IsActive threw: {e}");
            return false;
        }
    }

    private void MarkPresent(VolumeProfile profile)
    {
        foreach (VolumeComponent component in profile.Loaded)
            if (component != null && component.Active) GetEntry(component.GetType()).Present = true;
    }

    private void Apply(VolumeProfile profile, float weight)
    {
        foreach (VolumeComponent component in profile.Loaded)
        {
            if (component == null || !component.Active) continue;
            Entry entry = GetEntry(component.GetType());
            for (int i = 0; i < entry.Fields.Length; i++)
            {
                if (entry.Fields[i].GetValue(component) is not VolumeParameter from || !from.Override) continue;
                VolumeParameter target = entry.Targets[i];
                target.Interpolate(from, weight);
                target.Override = true;
            }
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2067:DynamicallyAccessedMembers", Justification = "Volume components keep their parameterless constructor by contract.")]
    private Entry GetEntry(Type type)
    {
        if (!_entries.TryGetValue(type, out Entry? entry))
        {
            var blended = (VolumeComponent)Activator.CreateInstance(type)!;
            entry = new Entry(blended, VolumeComponent.ParameterFields(type));
            _entries[type] = entry;
            _order.Add(entry);
        }
        return entry;
    }

    /// <summary>Adds the features of the active components, configured for <paramref name="camera"/>. Main thread.</summary>
    internal void CollectFeatures(Renderer renderer, Camera camera, List<RenderFeature> features)
    {
        foreach (Entry entry in _order)
        {
            if (!entry.Active) continue;
            VolumeComponent component = entry.Blended;
            try
            {
                if (entry.Feature == null || entry.FeatureRenderer != renderer)
                {
                    ReleaseFeature(entry);
                    entry.Feature = component.CreateRenderFeature(renderer);
                    entry.FeatureRenderer = renderer;
                }
                component.ApplyToFeature(entry.Feature, camera);
                features.Add(entry.Feature);
            }
            catch (Exception e)
            {
                Debug.LogErrorOnce($"VolumeComponent.{component.GetType().Name}", $"{component.GetType().Name} could not set up its feature: {e}");
            }
        }
    }

    private static void ReleaseFeature(Entry entry)
    {
        if (entry.Feature is IDisposable disposable) Graphics.DeferDispose(disposable);
        entry.Feature = null;
        entry.FeatureRenderer = null;
    }

    /// <summary>Frees every feature and forgets every component, for a camera going away or a script reload.</summary>
    public void Dispose()
    {
        foreach (Entry entry in _order) ReleaseFeature(entry);
        _entries.Clear();
        _order.Clear();
    }
}

/// <summary>When a <see cref="PostEffect"/> runs in the camera's frame.</summary>
public enum PostEffectStage
{
    /// <summary>After the opaques and sky, before the transparents, in linear light.</summary>
    AfterOpaques,

    /// <summary>After the transparents and before tonemapping, in linear light, as bloom and depth of field are.</summary>
    BeforeTonemap,

    /// <summary>
    /// In place of the <see cref="Tonemapping"/> component, as a custom tonemapper: the shader maps linear HDR light to
    /// linear 0 to 1, and the result is clamped and encoded for the display after it.
    /// </summary>
    Tonemap,

    /// <summary>On the colour as it is displayed, after tonemapping.</summary>
    AfterTonemap,
}

/// <summary>The scene textures a <see cref="PostEffect"/> reads, each bound under its own name.</summary>
[Flags]
public enum PostEffectInputs
{
    None = 0,

    /// <summary>_CameraDepthTexture, reversed: 1 at the near plane falling toward 0.</summary>
    Depth = 1,

    /// <summary>_CameraNormalsTexture, octahedral world normals in rg, decoded with Graphite_OctDecode.</summary>
    Normals = 2,

    /// <summary>_CameraMotionVectorsTexture, how far each opaque surface moved across the screen since last frame, in uv.</summary>
    Motion = 4,

    /// <summary>_CameraMaterialTexture, specular reflectance in rgb and perceptual roughness in a.</summary>
    Material = 8,

    /// <summary>
    /// _CameraReactiveTexture, how much of each pixel shows what transmissive surfaces refract, 0 to 1 in r. Reads 0 on
    /// frames the view draws no transmissive surface.
    /// </summary>
    Reactive = 16,

    /// <summary>_Noise, the renderer's 256 square tiling noise: blue noise in r, white noise in g, voronoi in b.</summary>
    Noise = 32,
}

/// <summary>
/// A post effect written as one fragment shader, the simplest kind there is. Each <see cref="VolumeParameter{T}"/>
/// field reaches the shader as a uniform named after it with an underscore, Amount as _Amount: floats, ints, uints
/// and enums as themselves, doubles as floats, bools as a float 0 or 1, colours, Float2 to Float4 and Int2 to Int4 as
/// vectors, Float4x4 as a mat4, and any texture as its sampler, a Texture3D as a sampler3D, a Cubemap as a samplerCube.
/// A texture not loaded yet reads as empty.
/// The shader reads the colour with Graphite_SampleSource(vUV) and writes outColor. Scene textures asked for through
/// <see cref="Reads"/> are declared as GRAPHITE_SCREEN_TEXTURE and read with Graphite_Sample or Graphite_Fetch, so the
/// effect also runs on layered views. Graphite_PostView() gives the view, and Graphite_ViewLinearDepth turns a depth
/// into a distance along it.
/// <code>
/// [VolumeComponentMenu("Custom/Invert")]
/// public sealed class Invert : PostEffect
/// {
///     public VolumeParameter&lt;float&gt; Amount = new(0f);
///     public override bool IsActive => Amount.Value > 0f;
///     protected override string Shader => """
///         uniform float _Amount;
///         void main()
///         {
///             vec4 c = Graphite_SampleSource(vUV);
///             outColor = vec4(mix(c.rgb, 1.0 - c.rgb, _Amount), c.a);
///         }
///         """;
/// }
/// </code>
/// Effects needing several passes or textures of their own derive from <see cref="VolumeComponent{TFeature}"/> instead.
/// </summary>
public abstract class PostEffect : VolumeComponent<PostEffectFeature>
{
    /// <summary>The fragment shader, after Graphite/Fullscreen.glsl and Graphite/PostView.glsl.</summary>
    protected abstract string Shader { get; }

    /// <summary>When the effect runs.</summary>
    protected virtual PostEffectStage Stage => PostEffectStage.AfterTonemap;

    /// <summary>Effects in the same stage run lowest first.</summary>
    protected virtual int Order => 0;

    /// <summary>The scene textures the shader reads.</summary>
    protected virtual PostEffectInputs Reads => PostEffectInputs.None;

    protected sealed override PostEffectFeature CreateFeature(Renderer renderer)
    {
        RenderSlot slot = Stage switch
        {
            PostEffectStage.AfterOpaques => RenderSlot.AfterOpaques,
            PostEffectStage.BeforeTonemap => RenderSlot.HdrPost,
            PostEffectStage.Tonemap => RenderSlot.Tonemap,
            _ => RenderSlot.DisplayPost,
        };
        bool tonemap = Stage == PostEffectStage.Tonemap;
        string body = "#include \"Graphite/PostView.glsl\"\n" + Shader;
        string shader = tonemap ? TonemapShader(body) : body;
        return new PostEffectFeature(renderer.CreateFullscreenProgram(shader, GetType().Name), slot, Order, Reads, ParameterFields(GetType()), tonemap);
    }

    // The tonemapper's own main, then its colour clamped and sRGB encoded as the built in tonemapper's is
    internal static string TonemapShader(string shader) => $$"""
        #define main prowl_TonemapMain
        {{shader}}
        #undef main
        void main()
        {
            prowl_TonemapMain();
            vec3 c = clamp(outColor.rgb, 0.0, 1.0);
            outColor.rgb = mix(c * 12.92, 1.055 * pow(c, vec3(1.0 / 2.4)) - 0.055, step(vec3(0.0031308), c));
        }
        """;

    protected sealed override void Apply(PostEffectFeature feature, Camera camera) => feature.Capture(this);
}

/// <summary>The feature drawing a <see cref="PostEffect"/>'s shader with its parameters.</summary>
public sealed class PostEffectFeature : RenderFeature, IDisposable
{
    private readonly FullscreenProgram _program;
    private static readonly PropertyID s_depth = "_CameraDepthTexture", s_normals = "_CameraNormalsTexture",
        s_motion = "_CameraMotionVectorsTexture", s_material = "_CameraMaterialTexture", s_reactive = "_CameraReactiveTexture",
        s_noise = "_Noise";
    private const PostEffectInputs SceneInputs = PostEffectInputs.Depth | PostEffectInputs.Normals | PostEffectInputs.Motion
        | PostEffectInputs.Material | PostEffectInputs.Reactive;
    private readonly PostEffectInputs _reads;
    private readonly bool _tonemap;
    private readonly PostEffectParameters _parameters;
    private readonly PropertySet _properties = new();

    internal PostEffectFeature(FullscreenProgram program, RenderSlot slot, int order, PostEffectInputs reads, FieldInfo[] fields, bool tonemap)
        : base(slot, order, tonemap ? FeatureGroup.Tonemap : null, sceneReads: SceneReadsFor(reads))
    {
        (_program, _reads, _tonemap) = (program, reads, tonemap);
        _parameters = new PostEffectParameters(fields);
    }

    internal void Capture(PostEffect effect) => _parameters.Capture(effect);

    public override void Extract() => _parameters.Extract();

    public override void Setup(FeatureBuilder builder, in FeatureView view)
    {
        if ((_reads & SceneInputs) != 0) builder.ReadScene();
        builder.WriteColor();
        if (_tonemap) builder.EncodesForDisplay();
    }

    public override void Render(FeatureContext context)
    {
        _parameters.Apply(_properties);
        if (_reads != PostEffectInputs.None)
        {
            Graphite.Sampler point = context.PointClamp;
            if ((_reads & PostEffectInputs.Depth) != 0 && context.Depth is { } depth) _properties.SetTexture(s_depth, depth, point);
            if ((_reads & PostEffectInputs.Normals) != 0 && context.Normals is { } normals) _properties.SetTexture(s_normals, normals, point);
            if ((_reads & PostEffectInputs.Motion) != 0 && context.Motion is { } motion) _properties.SetTexture(s_motion, motion, point);
            if ((_reads & PostEffectInputs.Material) != 0 && context.Material is { } material) _properties.SetTexture(s_material, material, point);
            if ((_reads & PostEffectInputs.Reactive) != 0 && context.Reactive is { } reactive) _properties.SetTexture(s_reactive, reactive, point);
            if ((_reads & PostEffectInputs.Noise) != 0) _properties.SetTexture(s_noise, context.Noise, context.LinearRepeat);
        }
        context.Fullscreen(_program, _properties);
    }

    private static SceneTargets SceneReadsFor(PostEffectInputs reads)
        => ((reads & PostEffectInputs.Normals) != 0 ? SceneTargets.Normals : SceneTargets.None)
            | ((reads & PostEffectInputs.Motion) != 0 ? SceneTargets.Motion : SceneTargets.None)
            | ((reads & PostEffectInputs.Material) != 0 ? SceneTargets.Material : SceneTargets.None)
            | ((reads & PostEffectInputs.Reactive) != 0 ? SceneTargets.Reactive : SceneTargets.None);

    public void Dispose() => _program.Dispose();
}

/// <summary>A post effect's parameter values, captured on the main thread and written as uniforms without boxing.</summary>
internal sealed class PostEffectParameters
{
    private enum Kind : byte { None, Float, Double, Int, UInt, Bool, Enum, Color, Float2, Float3, Float4, Int2, Int3, Int4, Matrix, Texture }

    private struct Slot
    {
        public bool Set;
        public Float4 Vector;
        public Int4 Ints;
        public Float4x4 Matrix;
        public Graphite.Texture? Texture;
        public Graphite.Sampler? Sampler;
    }

    private readonly FieldInfo[] _fields;
    private readonly Kind[] _kinds;
    private readonly PropertyID[] _names;
    private readonly Slot[] _pending, _values;

    public PostEffectParameters(FieldInfo[] fields)
    {
        _fields = fields;
        _kinds = new Kind[fields.Length];
        _names = new PropertyID[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            _names[i] = "_" + fields[i].Name;
            Type? valueType = ValueTypeOf(fields[i].FieldType);
            _kinds[i] = valueType is null ? Kind.None : KindOf(valueType);
            if (_kinds[i] == Kind.None)
                Debug.LogWarningOnce($"PostEffectParameter:{fields[i].DeclaringType?.FullName}.{fields[i].Name}",
                    $"{fields[i].DeclaringType?.Name}.{fields[i].Name} holds a {valueType?.Name ?? fields[i].FieldType.Name}, which a PostEffect cannot pass to its shader.");
        }
        _pending = new Slot[fields.Length];
        _values = new Slot[fields.Length];
    }

    public void Capture(VolumeComponent component)
    {
        for (int i = 0; i < _fields.Length; i++)
        {
            ref Slot slot = ref _pending[i];
            slot = default;
            if (_kinds[i] == Kind.None || _fields[i].GetValue(component) is not VolumeParameter parameter)
                continue;
            slot.Set = true;
            switch (_kinds[i])
            {
                case Kind.Float: slot.Vector.X = ((VolumeParameter<float>)parameter).Value; break;
                case Kind.Double: slot.Vector.X = (float)((VolumeParameter<double>)parameter).Value; break;
                case Kind.Int: slot.Ints.X = ((VolumeParameter<int>)parameter).Value; break;
                case Kind.UInt: slot.Ints.X = unchecked((int)((VolumeParameter<uint>)parameter).Value); break;
                case Kind.Bool: slot.Vector.X = ((VolumeParameter<bool>)parameter).Value ? 1f : 0f; break;
                case Kind.Enum: slot.Ints.X = parameter.EnumBits; break;
                case Kind.Color: slot.Vector = ((VolumeParameter<Color>)parameter).Value.ToFloat4(); break;
                case Kind.Float2: slot.Vector = new Float4(((VolumeParameter<Float2>)parameter).Value, 0f, 0f); break;
                case Kind.Float3: slot.Vector = new Float4(((VolumeParameter<Float3>)parameter).Value, 0f); break;
                case Kind.Float4: slot.Vector = ((VolumeParameter<Float4>)parameter).Value; break;
                case Kind.Int2: slot.Ints = new Int4(((VolumeParameter<Int2>)parameter).Value, 0, 0); break;
                case Kind.Int3: slot.Ints = new Int4(((VolumeParameter<Int3>)parameter).Value, 0); break;
                case Kind.Int4: slot.Ints = ((VolumeParameter<Int4>)parameter).Value; break;
                case Kind.Matrix: slot.Matrix = ((VolumeParameter<Float4x4>)parameter).Value; break;
                case Kind.Texture:
                    slot.Set = false;
                    if (parameter.BoxedValue is Texture texture && texture.IsValid() && !BuiltInAssets.IsPlaceholderTexture(texture.AssetID) && texture.GpuIfLoaded is { } gpu)
                        (slot.Set, slot.Texture, slot.Sampler) = (true, gpu, Graphics.GetSampler(texture.SamplerUnchecked));
                    break;
            }
        }
    }

    public void Extract() => Array.Copy(_pending, _values, _values.Length);

    /// <summary>Clears the set and writes every captured value into it.</summary>
    public void Apply(PropertySet properties)
    {
        properties.Clear();
        for (int i = 0; i < _values.Length; i++)
        {
            ref Slot slot = ref _values[i];
            if (!slot.Set)
                continue;
            PropertyID name = _names[i];
            switch (_kinds[i])
            {
                case Kind.Float or Kind.Double or Kind.Bool: properties.SetFloat(name, slot.Vector.X); break;
                case Kind.Int or Kind.Enum: properties.SetInt(name, slot.Ints.X); break;
                case Kind.UInt: properties.SetUInt(name, unchecked((uint)slot.Ints.X)); break;
                case Kind.Color or Kind.Float4: properties.SetFloat4(name, slot.Vector); break;
                case Kind.Float2: properties.SetFloat2(name, slot.Vector.XY); break;
                case Kind.Float3: properties.SetFloat3(name, slot.Vector.XYZ); break;
                case Kind.Int2: properties.SetInt2(name, slot.Ints.XY); break;
                case Kind.Int3: properties.SetInt3(name, slot.Ints.XYZ); break;
                case Kind.Int4: properties.SetInt4(name, slot.Ints); break;
                case Kind.Matrix: properties.SetMatrix(name, slot.Matrix); break;
                case Kind.Texture: properties.SetTexture(name, slot.Texture!, slot.Sampler); break;
            }
        }
    }

    private static Type? ValueTypeOf(Type fieldType)
    {
        for (Type? t = fieldType; t != null; t = t.BaseType)
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(VolumeParameter<>))
                return t.GetGenericArguments()[0];
        return null;
    }

    private static Kind KindOf(Type t)
    {
        if (t.IsEnum) return Kind.Enum;
        if (typeof(Texture).IsAssignableFrom(t)) return Kind.Texture;
        if (t == typeof(float)) return Kind.Float;
        if (t == typeof(double)) return Kind.Double;
        if (t == typeof(int)) return Kind.Int;
        if (t == typeof(uint)) return Kind.UInt;
        if (t == typeof(bool)) return Kind.Bool;
        if (t == typeof(Color)) return Kind.Color;
        if (t == typeof(Float2)) return Kind.Float2;
        if (t == typeof(Float3)) return Kind.Float3;
        if (t == typeof(Float4)) return Kind.Float4;
        if (t == typeof(Int2)) return Kind.Int2;
        if (t == typeof(Int3)) return Kind.Int3;
        if (t == typeof(Int4)) return Kind.Int4;
        if (t == typeof(Float4x4)) return Kind.Matrix;
        return Kind.None;
    }
}
