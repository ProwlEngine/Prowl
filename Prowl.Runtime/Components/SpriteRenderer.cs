// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Graphite;
using Prowl.Graphite.Rendering;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GMaterial = Prowl.Graphite.Rendering.Material;
using GTexture = Prowl.Graphite.Texture;
using Material = Prowl.Runtime.Resources.Material;
using Shader = Prowl.Runtime.Resources.Shader;

namespace Prowl.Runtime;

/// <summary>
/// Draws a <see cref="Sprite"/> in world space on the XY plane at its native size (pixels-per-unit). It uses
/// the sprite's own geometry, so a tight-mesh sprite renders tight.
/// </summary>
[AddComponentMenu("Rendering/Sprite Renderer")]
[ComponentIcon("")] // Image
public class SpriteRenderer : Component, IMaterialRenderer, IRenderSync, IRaycastRenderer
{
    int IMaterialRenderer.MaterialSlotCount => 1;
    Material? IMaterialRenderer.GetMaterial(int slot) { MaterialSlots.CheckSingle(slot); return Material; }
    void IMaterialRenderer.SetMaterial(int slot, Material? material) { MaterialSlots.CheckSingle(slot); Material = material; }

    public Sprite? Sprite { get => _sprite; set { _sprite = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("sprite")] private Sprite? _sprite;

    /// <summary>Tint multiplied into the sprite, given to the shader as the object colour.</summary>
    public Color Color { get => _color; set { _color = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("color")] private Color _color = Color.White;

    public bool FlipX { get => _flipX; set { _flipX = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("flipX")] private bool _flipX;
    public bool FlipY { get => _flipY; set { _flipY = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("flipY")] private bool _flipY;

    /// <summary>Optional material override. Defaults to the built-in unlit alpha-blended sprite material.</summary>
    public Material? Material { get => _material; set { _material = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("material")] private Material? _material;

    /// <summary>The layer it draws in. Later layers draw in front, whatever the render queue or depth.</summary>
    public SortingLayer SortingLayer { get => _sortingLayer; set { _sortingLayer = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("sortingLayer")] private SortingLayer _sortingLayer;

    /// <summary>Higher values draw in front of lower ones in the same sorting layer. Clamped to -32768 to 32767.</summary>
    public int SortingOrder { get => _sortingOrder; set { _sortingOrder = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("sortingOrder")] private int _sortingOrder;

    public ShadowCasting ShadowCasting { get => _shadowCasting; set { _shadowCasting = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("shadowCasting")] private ShadowCasting _shadowCasting = ShadowCasting.Off;

    [System.NonSerialized, NotHeld] private readonly RenderableState _renderable = new();
    [System.NonSerialized, NotHeld] private readonly OwnedMaterial _ownedMaterial = new();
    [System.NonSerialized, NotHeld] private readonly GMaterial[] _gpuMaterials = new GMaterial[1];
    [System.NonSerialized, NotHeld] private readonly HashSet<string> _secondaryBound = [];
    [System.NonSerialized, NotHeld] private readonly List<string> _secondaryStale = [];
    [System.NonSerialized] private uint _worldVersion, _transformVersion;
    [System.NonSerialized] private bool _drawnFlipX, _drawnFlipY;
    [System.NonSerialized] private Mesh? _drawnMesh;

    private static Material? s_defaultMaterial;

    /// <summary>The shared built-in unlit, alpha-blended, tinted sprite material.</summary>
    public static Material DefaultSpriteMaterial =>
        s_defaultMaterial.IsValid() ? s_defaultMaterial : (s_defaultMaterial = new Material(Shader.LoadDefault(DefaultShader.Sprite)));

    /// <summary>The renderable in the scene's world, invalid while nothing draws.</summary>
    public RenderableHandle Renderable => _renderable.Handle;

    // Syncs it again next frame, for a setting that changed
    internal void Wake() => SceneRendering.Wake(this, GameObject);

    /// <summary>Casts a world ray at the sprite's shape, its quad or tight mesh as flipped, the distance in world units.</summary>
    public bool Raycast(Ray worldRay, out float distance)
    {
        distance = float.MaxValue;
        Sprite? sprite = Sprite;
        if (sprite.IsNotValid()) return false;
        Float2[] vertices = sprite.Vertices;
        ushort[] indices = sprite.Indices;
        if (vertices.Length < 3 || indices.Length < 3) return false;

        Float4x4 worldToLocal = Transform.WorldToLocalMatrix;
        Float3 origin = Float4x4.TransformPoint(worldRay.Origin, worldToLocal);
        Float3 direction = Float4x4.TransformPoint(worldRay.Origin + worldRay.Direction, worldToLocal) - origin;
        if (MathF.Abs(direction.Z) < 1e-8f) return false;
        float t = -origin.Z / direction.Z;
        if (t < 0) return false;

        Float3 local = origin + direction * t;
        Float2 point = new(FlipX ? -local.X : local.X, FlipY ? -local.Y : local.Y);
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            if (!InTriangle(point, vertices[indices[i]], vertices[indices[i + 1]], vertices[indices[i + 2]])) continue;
            distance = Float3.Distance(worldRay.Origin, Float4x4.TransformPoint(local, Transform.LocalToWorldMatrix));
            return true;
        }
        return false;
    }

    private static bool InTriangle(Float2 p, Float2 a, Float2 b, Float2 c)
    {
        float d1 = (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
        float d2 = (c.X - b.X) * (p.Y - b.Y) - (c.Y - b.Y) * (p.X - b.X);
        float d3 = (a.X - c.X) * (p.Y - c.Y) - (a.Y - c.Y) * (p.X - c.X);
        return !((d1 < 0 || d2 < 0 || d3 < 0) && (d1 > 0 || d2 > 0 || d3 > 0));
    }

    /// <summary>The mesh it draws, its sprite's, shared with every renderer drawing that sprite.</summary>
    internal Mesh? DrawnMesh() => Sprite is { } sprite && sprite.IsValid() ? sprite.Mesh : null;

    Mesh? IRenderSync.SyncedMesh => _drawnMesh;

    /// <summary>The object matrix it draws with, mirrored about the pivot along each flipped axis.</summary>
    internal Float4x4 DrawMatrix()
    {
        Float4x4 world = Transform.LocalToWorldMatrix;
        return FlipX || FlipY ? world * Float4x4.CreateScale(new Float3(FlipX ? -1 : 1, FlipY ? -1 : 1, 1)) : world;
    }

    internal TransparentOrder SortOrder() => SortingGroup.OrderOf(GameObject, SortingLayer, SortingOrder);

    bool IRenderSync.Sync(RenderWorld world)
    {
        Sprite? sprite = Sprite;
        Texture2D? tex = sprite.IsValid() ? sprite.Texture : null;
        if (sprite.IsNotValid() || tex.IsNotValid() || tex.Width == 0 || tex.Height == 0 || sprite.Rect.Width <= 0 || sprite.Rect.Height <= 0)
        {
            Detach(world);
            return false;
        }

        Mesh? mesh = DrawnMesh();
        _drawnMesh = mesh;
        if (mesh.IsNotValid())
        {
            Detach(world);
            return false;
        }

        Material assigned = Material;
        Material material = assigned.IsValid() ? assigned : DefaultSpriteMaterial;
        GMaterial? gpu = _ownedMaterial.Of(material.IsLoaded ? material.GpuMaterial : null);
        if (gpu == null)
        {
            material.RequestLoad();
            _renderable.Detach(world);
            return false;
        }
        _ownedMaterial.SetTexture("_MainTex", tex);
        BindSecondaryTextures(sprite);
        _gpuMaterials[0] = gpu;

        if (_worldVersion != Transform.WorldVersion || _drawnFlipX != FlipX || _drawnFlipY != FlipY)
        {
            _worldVersion = Transform.WorldVersion;
            (_drawnFlipX, _drawnFlipY) = (FlipX, FlipY);
            _transformVersion++;
        }

        Color color = Color;
        _renderable.Sync(world, new RenderableState.Desc
        {
            Mesh = mesh.GpuIfLoaded,
            Materials = _gpuMaterials,
            Transform = (Double4x4)DrawMatrix(),
            TransformVersion = _transformVersion,
            Flags = RenderableState.FlagsFor(GameObject, false, false) | ShadowCasting.ToFlags(),
            LayerMask = RenderableState.LayerBit(GameObject.LayerIndex),
            ObjectId = (uint)InstanceID,
            Sort = SortOrder(),
            Color = new Float4(color.R, color.G, color.B, color.A),
        });
        return material.ShaderReady && tex.IsLoaded && SecondaryTexturesLoaded(sprite);
    }

    void IRenderSync.Detach(RenderWorld world) => Detach(world);

    private void Detach(RenderWorld world)
    {
        _drawnMesh = null;
        _renderable.Detach(world);
        _ownedMaterial.Release();
        _secondaryBound.Clear();
    }

    private static bool SecondaryTexturesLoaded(Sprite sprite)
    {
        foreach (KeyValuePair<string, Texture2D> secondary in sprite.SecondaryTextures)
            if (secondary.Value.IsValid() && !secondary.Value.IsLoaded) return false;
        return true;
    }

    // Binds the sprite's secondary textures and unbinds the ones it no longer has
    private void BindSecondaryTextures(Sprite sprite)
    {
        _secondaryStale.Clear();
        foreach (string name in _secondaryBound)
            if (!sprite.SecondaryTextures.TryGetValue(name, out Texture2D? texture) || texture.IsNotValid())
                _secondaryStale.Add(name);
        foreach (string name in _secondaryStale)
        {
            _ownedMaterial.ClearTexture(name);
            _secondaryBound.Remove(name);
        }
        foreach (KeyValuePair<string, Texture2D> secondary in sprite.SecondaryTextures)
        {
            if (secondary.Value.IsNotValid()) continue;
            _ownedMaterial.SetTexture(secondary.Key, secondary.Value);
            _secondaryBound.Add(secondary.Key);
        }
    }

    public override void DrawGizmosSelected()
    {
        Sprite? sprite = Sprite;
        if (sprite.IsNotValid()) return;

        float ppu = sprite.PixelsPerUnit > 0 ? sprite.PixelsPerUnit : 100f;
        float w = sprite.Rect.Width / ppu, h = sprite.Rect.Height / ppu;
        Float2 pivot = sprite.Pivot;
        float x0 = -pivot.X * w, y0 = -pivot.Y * h, x1 = (1f - pivot.X) * w, y1 = (1f - pivot.Y) * h;

        // Match the mesh, which mirrors about the pivot. Only visible with an off-centre pivot.
        if (FlipX) (x0, x1) = (-x1, -x0);
        if (FlipY) (y0, y1) = (-y1, -y0);

        // Rect outline, following the GameObject's transform (so rotation/scale are respected).
        Float4x4 world = Transform.LocalToWorldMatrix;
        Debug.DrawWireQuad(
            Float4x4.TransformPoint(new Float3(x0, y0, 0f), world),
            Float4x4.TransformPoint(new Float3(x1, y0, 0f), world),
            Float4x4.TransformPoint(new Float3(x1, y1, 0f), world),
            Float4x4.TransformPoint(new Float3(x0, y1, 0f), world),
            new Color(0.4f, 1f, 0.55f, 1f));

        // Pivot cross at the sprite's origin (the GameObject position).
        Float3 p = Transform.Position;
        Float3 right = Transform.Right * 0.08f;
        Float3 up = Transform.Up * 0.08f;
        var pivotColor = new Color(1f, 0.85f, 0.2f, 1f);
        Debug.DrawLine(p - right, p + right, pivotColor);
        Debug.DrawLine(p - up, p + up, pivotColor);
    }
}

/// <summary>
/// Draws every renderer below it together: they sort as one item at this GameObject's position by the group's sorting
/// layer and order, then among themselves by their own. A group inside another sorts as one item among the outer's members.
/// </summary>
[AddComponentMenu("Rendering/Sorting Group")]
public class SortingGroup : Component
{
    /// <summary>The layer the group draws in, as one item.</summary>
    public SortingLayer SortingLayer { get => _sortingLayer; set { _sortingLayer = value; WakeMembers(); } }
    [SerializeField] [FormerlySerializedAs("sortingLayer")] private SortingLayer _sortingLayer;

    /// <summary>The group's order in its layer. Clamped to -32768 to 32767.</summary>
    public int SortingOrder { get => _sortingOrder; set { _sortingOrder = value; WakeMembers(); } }
    [SerializeField] [FormerlySerializedAs("sortingOrder")] private int _sortingOrder;

    [System.NonSerialized] private SortGroupLevel[]? _chain, _outerChain;
    [System.NonSerialized] private SortGroupLevel _level;

    protected internal override void JoinWorld(Scene world) => world._sortingGroupCount++;

    protected internal override void LeaveWorld(Scene world) => world._sortingGroupCount--;

    public override void OnEnable() => WakeMembers();

    public override void OnDisable() => WakeMembers();

    /// <summary>Where a renderer on a GameObject draws among transparent ones: its own layer and order, inside every enabled group above it.</summary>
    public static TransparentOrder OrderOf(GameObject gameObject, SortingLayer layer, int order)
        => new(TagLayerManager.SortingOrderOf(layer.Id, order), ChainAt(gameObject));

    /// <summary>The nearest enabled group on the GameObject or above it, or null.</summary>
    public static SortingGroup? Nearest(GameObject? gameObject)
    {
        if (gameObject.IsNotValid()) return null;
        if (gameObject.Scene is { ComponentsEnabled: true } scene && scene._sortingGroupCount == 0) return null;
        for (; gameObject.IsValid(); gameObject = gameObject.Parent)
            if (gameObject.GetComponent<SortingGroup>() is { } group && group.IsValid() && group.EnabledInHierarchy)
                return group;
        return null;
    }

    /// <summary>The chain of the nearest enabled group on the GameObject or above it, or null.</summary>
    public static SortGroupLevel[]? ChainAt(GameObject? gameObject)
    {
        SortingGroup? group = Nearest(gameObject);
        return group.IsValid() ? group.Chain() : null;
    }

    /// <summary>This group and every enabled group above it, outermost first. The same array while none of them changes.</summary>
    public SortGroupLevel[] Chain()
    {
        SortGroupLevel[]? outer = ChainAt(GameObject.Parent);
        Float3 anchor = Transform.Position;
        SortGroupLevel level = new(TagLayerManager.SortingOrderOf(_sortingLayer.Id, _sortingOrder), (uint)InstanceID, new Double3(anchor.X, anchor.Y, anchor.Z));
        if (_chain != null && level == _level && ReferenceEquals(outer, _outerChain))
            return _chain;
        _level = level;
        _outerChain = outer;
        _chain = outer == null ? [level] : [.. outer, level];
        return _chain;
    }

    private void WakeMembers()
    {
        if (GameObject.IsNotValid()) return;
        foreach (Component component in GameObject.GetComponentsInChildren<Component>())
            if (component is IRenderSync member)
                SceneRendering.Wake(member, component.GameObject);
    }
}

/// <summary>
/// A renderer's own child of a material: it draws with everything the material sets plus the few values only this
/// renderer gives, such as a sprite's texture.
/// </summary>
internal sealed class OwnedMaterial
{
    private GMaterial? _parent;
    private GMaterial? _child;
    private readonly Dictionary<string, (GTexture? Texture, Prowl.Graphite.SamplerDescription Sampler)> _textures = [];
    private readonly Dictionary<string, Float4> _values = [];

    /// <summary>The child of <paramref name="parent"/>, made again when the parent changes. Null without a parent.</summary>
    public GMaterial? Of(GMaterial? parent)
    {
        if (parent == null)
        {
            Release();
            return null;
        }
        if (_child == null || _child.IsDisposed || _parent != parent)
        {
            Release();
            _child = parent.CreateChild();
            _parent = parent;
        }
        if (_child.Shader != parent.Shader)
        {
            _child.Shader = parent.Shader;
            _textures.Clear();
            _values.Clear();
        }
        if (_child.CastShadows != parent.CastShadows) _child.CastShadows = parent.CastShadows;
        return _child;
    }

    /// <summary>Gives the child a texture when its shader has the property and the texture or its sampler changed.</summary>
    public void SetTexture(string name, Texture2D? texture)
    {
        if (_child == null) return;
        GTexture? gpu = texture.IsValid() ? texture.GpuIfLoaded : null;
        if (texture.IsValid() && gpu == null) texture.RequestLoad();
        Prowl.Graphite.SamplerDescription sampler = texture.IsValid() ? texture.SamplerUnchecked : Prowl.Graphite.SamplerDescription.Linear;
        if (_textures.TryGetValue(name, out (GTexture? Texture, SamplerDescription Sampler) bound) && bound.Texture == gpu && bound.Sampler.Equals(sampler)) return;
        _textures[name] = (gpu, sampler);
        if (_child.Shader.FindProperty(name) >= 0) _child.SetTexture(name, gpu, sampler);
    }

    /// <summary>Drops the child's texture, so the parent's or the shader default draws.</summary>
    public void ClearTexture(string name)
    {
        if (_child == null || !_textures.Remove(name)) return;
        _child.ClearOverride(name);
    }

    /// <summary>Gives the child a colour when its shader has the property and the colour changed.</summary>
    public void SetColor(string name, Color color)
    {
        Float4 value = new(color.R, color.G, color.B, color.A);
        if (Unchanged(name, value)) return;
        _child!.SetColor(name, value);
    }

    /// <summary>Gives the child a two component value when its shader has the property and the value changed.</summary>
    public void SetVector(string name, Float2 value)
    {
        if (Unchanged(name, new Float4(value.X, value.Y, 0, 0))) return;
        _child!.SetFloat2(name, value);
    }

    private bool Unchanged(string name, Float4 value)
    {
        if (_child == null) return true;
        if (_values.TryGetValue(name, out Float4 bound) && bound == value) return true;
        _values[name] = value;
        return _child.Shader.FindProperty(name) < 0;
    }

    /// <summary>Frees the child once the frames using it finish.</summary>
    public void Release()
    {
        Graphics.DeferDispose(_child);
        _child = null;
        _parent = null;
        _textures.Clear();
        _values.Clear();
    }
}
