// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using GMaterial = Prowl.Graphite.Rendering.Material;
using Material = Prowl.Runtime.Resources.Material;

namespace Prowl.Runtime;

/// <summary>Whether a renderer casts shadows, and whether it draws at all outside them.</summary>
public enum ShadowCasting
{
    Off = 0,
    On = 1,

    /// <summary>Casts shadows but is not drawn in views.</summary>
    ShadowsOnly = 2,
}

public static class ShadowCastingExtensions
{
    /// <summary>The Graphite renderable flags the setting gives.</summary>
    public static RenderableFlags ToFlags(this ShadowCasting casting) => casting switch
    {
        ShadowCasting.On => RenderableFlags.CastShadows,
        ShadowCasting.ShadowsOnly => RenderableFlags.CastShadows | RenderableFlags.ShadowsOnly,
        _ => RenderableFlags.None,
    };
}

/// <summary>
/// Renders a mesh with one material per submesh. Single material meshes use Materials[0] or <see cref="Material"/>.
/// </summary>
[AddComponentMenu("Rendering/Mesh Renderer")]
[ComponentIcon("")] // Cube
public class MeshRenderer : Component, IMaterialRenderer, IRenderSync, IRaycastRenderer
{
    int IMaterialRenderer.MaterialSlotCount => _materials.Count;
    Material? IMaterialRenderer.GetMaterial(int slot) => MaterialSlots.Get(_materials, slot);
    void IMaterialRenderer.SetMaterial(int slot, Material? material) { MaterialSlots.Set(_materials, slot, material); Wake(); }

    [SerializeField] [FormerlySerializedAs("mesh")] private Mesh? _mesh;
    [SerializeField] [FormerlySerializedAs("materials")] private List<Material> _materials = [];
    [SerializeField] [FormerlySerializedAs("shadowCasting")] private ShadowCasting _shadowCasting = ShadowCasting.On;
    [SerializeField] [FormerlySerializedAs("receiveShadows")] private bool _receiveShadows = true;

    public Mesh? Mesh { get => _mesh; set { _mesh = value; Wake(); } }

    /// <summary>Materials, one per submesh. Submeshes past the list draw with its last material. Set a new list to change them.</summary>
    public IReadOnlyList<Material> Materials { get => _materials; set { _materials = [.. value]; Wake(); } }

    /// <summary>Gets or sets Materials[0].</summary>
    public Material? Material
    {
        get => _materials.Count > 0 ? _materials[0] : default;
        set
        {
            if (_materials.Count == 0) _materials.Add(value!); else _materials[0] = value!;
            Wake();
        }
    }

    public ShadowCasting ShadowCasting { get => _shadowCasting; set { _shadowCasting = value; Wake(); } }

    public bool ReceiveShadows { get => _receiveShadows; set { _receiveShadows = value; Wake(); } }

    /// <summary>The layer its transparent materials draw in. Later layers draw in front, whatever the render queue or depth.</summary>
    public SortingLayer SortingLayer { get => _sortingLayer; set { _sortingLayer = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("sortingLayer")] private SortingLayer _sortingLayer;

    /// <summary>Higher values draw in front of lower ones in the same sorting layer. Clamped to -32768 to 32767.</summary>
    public int SortingOrder { get => _sortingOrder; set { _sortingOrder = value; Wake(); } }
    [SerializeField] [FormerlySerializedAs("sortingOrder")] private int _sortingOrder;

    Mesh? IRenderSync.SyncedMesh => DrawnMesh;

    [System.NonSerialized, NotHeld] private Mesh? _drawOverride;
    [System.NonSerialized, NotHeld] private IReadOnlyList<Material>? _drawOverrideMaterials;
    [System.NonSerialized, NotHeld] private bool _drawNothing;

    /// <summary>
    /// Editor only: draws another mesh in place of <see cref="Mesh"/> without changing what is saved, copied or baked.
    /// Null draws the real one, unless <paramref name="drawNothing"/> leaves the renderer drawing nothing at all.
    /// </summary>
    public void SetDrawOverride(Mesh? drawn, IReadOnlyList<Material>? materials, bool drawNothing = false)
    {
        if (ReferenceEquals(_drawOverride, drawn) && ReferenceEquals(_drawOverrideMaterials, materials) && _drawNothing == drawNothing) return;
        _drawOverride = drawn;
        _drawOverrideMaterials = materials;
        _drawNothing = drawNothing;
        Wake();
    }

    internal Mesh? DrawOverride => _drawOverride;

    internal bool DrawsNothing => _drawNothing;

    private Mesh? DrawnMesh => _drawNothing ? null : _drawOverride.IsValid() ? _drawOverride : _mesh;

    // Syncs it again next frame, for a setting that changed
    private void Wake() => SceneRendering.Wake(this, GameObject);

    [System.NonSerialized, NotHeld] private readonly RenderableState _renderable = new();
    [System.NonSerialized, NotHeld] private GMaterial[] _gpuMaterials = [];

    /// <summary>The renderable in the scene's world, invalid while nothing draws.</summary>
    public RenderableHandle Renderable => _renderable.Handle;

    /// <summary>Syncs the renderer again next frame, for a change its setters cannot see, like a material list edited in place.</summary>
    public void MarkVisuallyDirty() => Wake();

    private BakedLightingBinding.Cache _lightmapCache;

    bool IRenderSync.Sync(RenderWorld world)
    {
        Mesh? mesh = DrawnMesh;
        IReadOnlyList<Material> materials = _drawOverride.IsValid() && _drawOverrideMaterials != null ? _drawOverrideMaterials : Materials;
        if (mesh.IsNotValid() || !mesh.IsLoaded)
        {
            if (mesh.IsValid()) mesh.RequestLoad();
            _renderable.Detach(world);
            return false;
        }
        mesh.Upload();

        Float4x4 matrix = Transform.LocalToWorldMatrix;
        LightmapBinding lightmap = BakedLightingBinding.For(GameObject, ref _lightmapCache);
        _renderable.Sync(world, new RenderableState.Desc
        {
            Mesh = mesh.GpuIfLoaded,
            Lods = mesh.GpuLods,
            Materials = RenderableState.MaterialsFor(materials, mesh.SubMeshCount, ref _gpuMaterials),
            Transform = (Double4x4)matrix,
            TransformVersion = Transform.WorldVersion,
            Flags = RenderableState.FlagsFor(GameObject, false, ReceiveShadows) | ShadowCasting.ToFlags(),
            LayerMask = RenderableState.LayerBit(GameObject.LayerIndex),
            ObjectId = (uint)InstanceID,
            Lightmap = lightmap,
            Sort = SortingGroup.OrderOf(GameObject, SortingLayer, SortingOrder),
        });
        return RenderableState.MaterialsReady(materials) && !(lightmap.Lightmapped && lightmap.Texture == null);
    }

    void IRenderSync.Detach(RenderWorld world) => _renderable.Detach(world);

    /// <summary>
    /// Raycast against this renderer's mesh in world space.
    /// </summary>
    public bool Raycast(Ray worldRay, out float distance) => RaycastMesh(Transform, DrawnMesh, worldRay, out distance);

    /// <summary>Casts a world ray at a mesh drawn at a transform, the distance in world units.</summary>
    internal static bool RaycastMesh(Transform transform, Mesh? mesh, Ray worldRay, out float distance)
    {
        distance = float.MaxValue;
        if (mesh is not { IsLoaded: true }) return false;

        Float4x4 worldToLocal = transform.WorldToLocalMatrix;
        Float3 localOrigin = Float4x4.TransformPoint(worldRay.Origin, worldToLocal);
        Float3 localDirRaw = Float4x4.TransformPoint(worldRay.Origin + worldRay.Direction, worldToLocal) - localOrigin;
        Float3 localDir = Float3.Normalize(localDirRaw);
        var localRay = new Ray(localOrigin, localDir);

        if (!localRay.Intersects(mesh.Bounds, out _, out _))
            return false;

        if (!mesh.Raycast(localRay, out float localDist))
            return false;

        Float3 worldHit = Float4x4.TransformPoint(localOrigin + localDir * localDist, transform.LocalToWorldMatrix);
        distance = Float3.Distance(worldRay.Origin, worldHit);
        return true;
    }
}
