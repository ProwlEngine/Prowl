// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Vector;

using GMaterial = Prowl.Graphite.Rendering.Material;
using GTerrain = Prowl.Graphite.Rendering.TerrainData;
using Material = Prowl.Runtime.Resources.Material;
using Mesh = Prowl.Runtime.Resources.Mesh;

namespace Prowl.Runtime.Terrain;

/// <summary>
/// Draws a <see cref="TerrainData"/> through Graphite's terrain: the ground streamed and level of detail picked per view,
/// its layers from the data's textures, grass cards grown on the GPU, and mesh details and trees placed around the
/// camera. The terrain stands at its GameObject's position, unturned and unscaled.
/// </summary>
[ExecuteAlways]
[AddComponentMenu("Terrain/Terrain")]
[ComponentIcon("")] // Mountain
[MovedFrom("Prowl.Runtime")]
public class TerrainComponent : Component, IRenderSync, IRaycastRenderer
{
    public TerrainData? Data;

    /// <summary>A material whose shader has Surface "Terrain", or null for the ground's own.</summary>
    public Material? Material;

    /// <summary>How far out finer levels reach, at least 1.5. Higher keeps more detail in the distance.</summary>
    public float LODQuality = 2f;

    /// <summary>The metres around the camera mesh details are placed.</summary>
    public float DetailDistance = 150f;

    /// <summary>The metres around the camera trees are placed.</summary>
    public float TreeDistance = 500f;

    /// <summary>Shadow casting of the details and trees.</summary>
    public ShadowCasting ShadowCasting = ShadowCasting.On;
    public bool ReceiveShadows = true;

    /// <summary>The renderable flags the details and trees draw with.</summary>
    internal RenderableFlags RenderFlags => RenderableState.FlagsFor(GameObject, false, ReceiveShadows) | ShadowCasting.ToFlags() | RenderableFlags.Static;

    #region Brush Preview (set by editor each frame)

    /// <summary>The brush's middle and radius across the terrain from 0 to 1, and the share of the radius it softens over.</summary>
    [NonSerialized] public Float2 BrushPosition;
    [NonSerialized] public float BrushRadius;
    [NonSerialized] public float BrushFalloff;
    [NonSerialized] public bool BrushVisible;

    #endregion

    [NonSerialized, NotHeld] private RenderWorld? _world;
    [NonSerialized, NotHeld] private TerrainSurface? _surface;
    [NonSerialized, NotHeld] private GTerrain? _built;
    [NonSerialized, NotHeld] private TerrainLayers? _layers;
    [NonSerialized, NotHeld] private TerrainCards? _cards;
    [NonSerialized, NotHeld] private TerrainDetailInstances? _detailInstances;
    [NonSerialized, NotHeld] private TerrainProps? _details;
    [NonSerialized, NotHeld] private TerrainTreeInstances? _treeInstances;
    [NonSerialized, NotHeld] private TerrainProps? _trees;
    [NonSerialized] private int _layerSignature, _detailSignature, _treeSignature;
    [NonSerialized] private Double3 _placedAt;
    [NonSerialized] private Double3? _viewer;
    [NonSerialized] private bool _warnedShared;
    [NonSerialized, NotHeld] private TerrainData? _owned;
    [NonSerialized, NotHeld] private TerrainStampStack? _stamps;
    [NonSerialized, NotHeld] private TerrainData? _watched;
    [NonSerialized, NotHeld] private readonly List<TerrainStampBase> _cachedStamps = [];
    [NonSerialized] private uint _cachedSubtreeVersion;
    [NonSerialized, NotHeld] private GameObject? _cachedOwner;
    [NonSerialized, NotHeld] private readonly List<TerrainStampBase> _activeStamps = [];
    // What asking about the ground beneath a stamp fills anew each time, kept as the editor asks every frame
    [NonSerialized, NotHeld] private readonly List<TerrainStampBase> _queried = [];
    [NonSerialized, NotHeld] private readonly StampSet _beneath = new();
    [NonSerialized, NotHeld] private readonly StampSet _own = new();
    [NonSerialized, NotHeld] private readonly Dictionary<object, (int Key, TerrainPropKind? Kind)> _kinds = [with(ReferenceEqualityComparer.Instance)];

    public float TerrainSize { get { TerrainData? d = Data; return d.IsValid() ? d.Size : 1024f; } }
    public float TerrainHeight { get { TerrainData? d = Data; return d.IsValid() ? d.Height : 100f; } }

    public Float3 TerrainToWorld(Float3 localPoint) => localPoint + Transform.Position;
    public Float3 WorldToTerrain(Float3 worldPoint) => worldPoint - Transform.Position;

    /// <summary>The ground the terrain draws, null before it first syncs.</summary>
    public TerrainSurface? Surface => _surface;

    #region Stamps

    /// <summary>
    /// The ground as it is drawn and collided with: the data's own with the <see cref="TerrainStampBase"/>s over it as of
    /// the last <see cref="SyncStamps"/>. Null without data. Any thread.
    /// </summary>
    internal GTerrain? EffectiveTerrain
    {
        get
        {
            TerrainData? data = Data;
            if (data.IsNotValid())
                return null;
            GTerrain terrain = data.Terrain;
            return _stamps is { } stamps && ReferenceEquals(stamps.Base, terrain) ? stamps.Composed : terrain;
        }
    }

    /// <summary>The stamps turned on beneath the terrain at the last <see cref="SyncStamps"/>.</summary>
    internal int ActiveStampCount => _activeStamps.Count;

    /// <summary>
    /// Collects every stamp of a kind on the terrain's GameObject and beneath it, those turned off included, in the order
    /// they apply: down the hierarchy, each over the ones above it. A terrain further down keeps the stamps beneath itself.
    /// </summary>
    public void GetStamps<T>(List<T> results) where T : TerrainStampBase
    {
        results.Clear();
        Collect(GameObject);

        void Collect(GameObject node)
        {
            // This runs every frame, and asking for the components of one type or walking them all as an enumerable allocates
            if (node.GetComponents() is IReadOnlyList<Component> components)
                for (int i = 0; i < components.Count; i++)
                    if (components[i] is T stamp && stamp.IsValid())
                        results.Add(stamp);
            foreach (GameObject child in node.Children)
                if (child.IsValid() && child.GetComponent<TerrainComponent>().IsNotValid())
                    Collect(child);
        }
    }

    /// <summary>Brings the ground up to date with the stamps and the data beneath them, true when that changed any of it.</summary>
    /// <param name="loadImages">Waits for the images and meshes of the stamps to load, rather than leaving out those still loading.</param>
    /// <param name="bakeOcclusion">Bakes the ambient occlusion now, rather than estimating it until the stamps rest.</param>
    public bool SyncStamps(bool loadImages, bool bakeOcclusion)
    {
        // A disposed terrain has no data or stamps to follow, and nothing lets go of what it takes hold of
        if (this.IsNotValid())
            return false;
        TerrainData? data = Data;
        // Read before anything else, as a package loading now raises Rebuilt and syncs by itself
        GTerrain? terrain = data.IsValid() ? data.Terrain : null;
        Watch(data);
        uint version = GameObject.SubtreeVersion;
        GameObject owner = GameObject;
        if (!ReferenceEquals(_cachedOwner, owner) || _cachedSubtreeVersion != version)
        {
            GetStamps(_cachedStamps);
            _cachedOwner = owner;
            _cachedSubtreeVersion = version;
        }
        _activeStamps.Clear();
        for (int i = 0; i < _cachedStamps.Count; i++)
        {
            TerrainStampBase stamp = _cachedStamps[i];
            if (stamp.IsValid() && stamp.EnabledInHierarchy)
                _activeStamps.Add(stamp);
        }
        bool groundReplaced = false;
        if (_stamps != null && !ReferenceEquals(_stamps.Base, terrain))
        {
            ReleaseStamps();
            groundReplaced = true;
        }
        if (data.IsNotValid() || terrain == null || _stamps == null && _activeStamps.Count == 0)
        {
            if (groundReplaced)
                SyncCollider();
            return false;
        }

        if (loadImages)
            foreach (TerrainStampBase stamp in _activeStamps)
                stamp.EnsureAssetsLoaded();
        if (_stamps == null)
        {
            _stamps = new TerrainStampStack(data);
            groundReplaced = true;
        }
        Place(terrain, _stamps.Composed);
        bool changed = _stamps.Sync(_activeStamps, Transform.Position);
        if (bakeOcclusion || _stamps.HasRested)
        {
            // Without stamps the ground is the data's own again, which needs nothing kept over it
            if (_activeStamps.Count == 0)
            {
                ReleaseStamps();
                groundReplaced = true;
            }
            else
                _stamps.FlushPendingBake();
        }
        if (groundReplaced)
            SyncCollider();
        return changed;
    }

    private void SyncCollider()
    {
        if (GetComponent<TerrainCollider>() is { } collider && collider.IsValid())
            collider.SyncEffectiveGround();
    }

    private void ReleaseStamps()
    {
        _stamps?.Dispose();
        _stamps = null;
    }

    // Hears of the data's package being built anew, so the stamps are over the new one before anything reads it
    private void Watch(TerrainData? data)
    {
        if (ReferenceEquals(_watched, data))
            return;
        if (_watched.IsValid())
            _watched.Rebuilt -= OnDataRebuilt;
        _watched = data;
        if (data.IsValid())
            data.Rebuilt += OnDataRebuilt;
    }

    // A package read on another thread is taken by the next update instead
    private void OnDataRebuilt()
    {
        if (MainThreadContext.OnMainThread && this.IsValid() && EnabledInHierarchy)
        {
            SyncStamps(loadImages: false, bakeOcclusion: false);
            SyncCollider();
        }
    }

    /// <summary>
    /// Writes those of some stamps that are turned on into the data and turns them off, false when there was nothing to
    /// write. Ones that change nothing, such as those off the terrain, stay on. A mask sees the ground as it stands, every
    /// stamp included. Baking every stamp leaves the ground looking the same. Baking only some puts them beneath those
    /// still on, so the ground changes where they were applying over others.
    /// </summary>
    /// <summary>Collects the stamps from <paramref name="candidates"/> that would change the terrain if baked right now.</summary>
    internal void CollectBakeable(List<TerrainStampBase> candidates, List<TerrainStampBase> result)
    {
        result.Clear();
        SyncStamps(loadImages: true, bakeOcclusion: true);
        TerrainData? data = Data;
        if (_stamps == null || data.IsNotValid())
            return;
        StampGrid grid = TerrainStampStack.GridOf(data, Transform.Position);
        StampSet scratch = new();
        foreach (TerrainStampBase stamp in _activeStamps)
            if (candidates.Contains(stamp) && stamp.Snapshot(grid, scratch))
                result.Add(stamp);
    }

    internal bool BakeStamps(List<TerrainStampBase> stamps)
    {
        SyncStamps(loadImages: true, bakeOcclusion: true);
        TerrainData? data = Data;
        if (_stamps == null || data.IsNotValid())
            return false;
        StampSet baked = new();
        StampGrid grid = TerrainStampStack.GridOf(data, Transform.Position);
        bool any = false;
        foreach (TerrainStampBase stamp in _activeStamps)
        {
            if (!stamps.Contains(stamp) || !stamp.Snapshot(grid, baked))
                continue;
            stamp.Enabled = false;
            any = true;
        }
        _stamps.BakeToBase(baked);
        SyncStamps(loadImages: true, bakeOcclusion: true);
        return any;
    }

    /// <summary>
    /// The height in the world of the ground a stamp applies over: the data's own with the stamps before it, leaving out
    /// the stamp itself and those after it. False off the terrain and without data.
    /// </summary>
    internal bool TryGetHeightBeneath(TerrainStampBase stamp, Float3 worldPoint, out float height)
    {
        Span<bool> hit = [false];
        Span<float> found = [0f];
        TryGetHeightsBeneath(stamp, [worldPoint], hit, found);
        height = found[0];
        return hit[0];
    }

    /// <summary>
    /// As <see cref="TryGetHeightBeneath"/> for many places, which takes little longer than for one. Says for each whether it
    /// is over the terrain, its height 0 where it is not. False without data, which leaves every place off the terrain.
    /// </summary>
    internal bool TryGetHeightsBeneath(TerrainStampBase stamp, ReadOnlySpan<Float3> worldPoints, Span<bool> hit, Span<float> heights)
    {
        bool any = TryGetGroundBeneath(stamp, out StampedHeights ground);
        for (int i = 0; i < worldPoints.Length; i++)
        {
            Float3 local = WorldToTerrain(worldPoints[i]);
            hit[i] = any && ground.Covers(local.X, local.Z);
            heights[i] = hit[i] ? ground.At(local.X, local.Z) + Transform.Position.Y : 0f;
        }
        return any;
    }

    /// <summary>Where a ray first meets the ground a stamp applies over, as in <see cref="TryGetHeightBeneath"/>.</summary>
    internal bool RaycastBeneath(TerrainStampBase stamp, Ray ray, out Float3 hitPoint)
    {
        hitPoint = Float3.Zero;
        if (!TryGetGroundBeneath(stamp, out StampedHeights heights) || !heights.Raycast(new Ray(WorldToTerrain(ray.Origin), ray.Direction), out Float3 hit))
            return false;
        hitPoint = TerrainToWorld(hit);
        return true;
    }

    /// <summary>
    /// How many metres of a stamp's shape are lost under the lowest ground the terrain can have, where it is cut off flat:
    /// the most at any of some places in the world. 0 for a stamp that stays above that, and off the terrain.
    /// </summary>
    internal float GetDepthCutOff(TerrainStampBase stamp, ReadOnlySpan<Float3> worldPoints)
    {
        TerrainData? data = Data;
        if (data.IsNotValid() || !TryGetGroundBeneath(stamp, out StampedHeights heights))
            return 0f;
        _own.Clear();
        stamp.Snapshot(TerrainStampStack.GridOf(data, Transform.Position), _own);
        float lost = 0f;
        foreach (Float3 point in worldPoints)
        {
            Float3 local = WorldToTerrain(point);
            if (heights.Covers(local.X, local.Z))
                foreach (HeightEval shape in _own.Heights)
                    lost = MathF.Max(lost, -shape.Apply(heights.At(local.X, local.Z), local.X, local.Z));
        }
        return lost;
    }

    // The heights are good until the next call
    private bool TryGetGroundBeneath(TerrainStampBase stamp, out StampedHeights heights)
    {
        heights = default;
        TerrainData? data = Data;
        if (data.IsNotValid())
            return false;
        GetStamps(_queried);
        _beneath.Clear();
        StampGrid grid = TerrainStampStack.GridOf(data, Transform.Position);
        foreach (TerrainStampBase other in _queried)
        {
            if (ReferenceEquals(other, stamp))
                break;
            if (other.EnabledInHierarchy)
                other.Snapshot(grid, _beneath);
        }
        heights = new StampedHeights(data.Terrain, grid, _beneath.Heights);
        return true;
    }

    // Stands the data's ground, and the stamped one over it, at the GameObject's position
    private void Place(GTerrain terrain, GTerrain effective)
    {
        Float3 position = Transform.Position;
        terrain.Position = effective.Position = new Double3(position.X, position.Y, position.Z);
    }

    #endregion

    #region Samples

    /// <summary>The height in metres above the terrain's base at a heightmap sample, stamps included, 0 without data.</summary>
    public float GetHeight(int x, int z) => EffectiveTerrain is { } terrain ? TerrainData.GetHeight(terrain, x, z) : 0f;

    /// <summary>Whether the quad whose lowest corner is the sample is cut out, stamps included.</summary>
    public bool IsCellHole(int x, int z) => EffectiveTerrain is { } terrain && TerrainData.IsCellHole(terrain, x, z);

    /// <summary>A layer's weight at a heightmap sample, 0 to 1, stamps included, 0 without data.</summary>
    public float GetSplat(int x, int z, int layer) => EffectiveTerrain is { } terrain ? TerrainData.GetSplat(terrain, x, z, layer) : 0f;

    /// <summary>A detail prototype's density at a heightmap sample, 0 to 1, stamps included, 0 without data.</summary>
    public float GetDetailDensity(int prototype, int x, int z) => EffectiveTerrain is { } terrain ? TerrainData.GetDetailDensity(terrain, prototype, x, z) : 0f;

    /// <summary>The ground height in metres above the base at u and v across the terrain, stamps included, 0 without data.</summary>
    public float GetInterpolatedHeight(float u, float v) => EffectiveTerrain is { } terrain ? TerrainData.GetInterpolatedHeight(terrain, u, v) : 0f;

    #endregion

    /// <summary>Puts the stamps over the ground, so everything that starts after finds it as it is drawn.</summary>
    public override void OnEnable()
    {
        base.OnEnable();
        SyncStamps(loadImages: false, bakeOcclusion: false);
    }

    /// <summary>Puts the stamps over data or stamp changes before physics steps.</summary>
    public override void FixedUpdate()
    {
        base.FixedUpdate();
        SyncStamps(loadImages: false, bakeOcclusion: false);
    }

    /// <summary>Follows the stamps as they change.</summary>
    public override void Update()
    {
        base.Update();
        SyncStamps(loadImages: false, bakeOcclusion: false);
    }

    // The stamped ground outlives leaving a render world, which also happens each time the surface is built again
    protected override void OnDispose()
    {
        _cachedStamps.Clear();
        _cachedOwner = null;
        Watch(null);
        ReleaseStamps();
        base.OnDispose();
    }

    #region Rendering

    bool IRenderSync.Sync(RenderWorld world)
    {
        TerrainData? data = Data;
        Renderer? renderer = Graphics.Renderer;
        if (data.IsNotValid() || renderer == null)
        {
            Release(world);
            return false;
        }

        if (data._owner is TerrainComponent other && !ReferenceEquals(other, this) && other.IsValid() && other.EnabledInHierarchy)
        {
            if (!_warnedShared)
                Debug.LogWarning($"'{GameObject.Name}' shares its TerrainData with '{other.GameObject.Name}', which already draws it. A TerrainData is drawn by one terrain at a time.");
            _warnedShared = true;
            Release(world);
            return false;
        }
        data._owner = this;
        _owned = data;
        _warnedShared = false;

        SyncStamps(loadImages: false, bakeOcclusion: false);
        GTerrain terrain = EffectiveTerrain ?? data.Terrain;
        Place(data.Terrain, terrain);
        if (_surface == null || _world != world || !ReferenceEquals(_built, terrain))
        {
            Release(world);
            _world = world;
            _built = terrain;
            _surface = new TerrainSurface(renderer, terrain);
            world.Providers.Add(_surface);
        }

        if (Material.IsValid() && Material.GpuMaterialOf(Material) is { } material && !ReferenceEquals(_surface.Material, material))
            _surface.Material = material;
        _surface.ViewFlags = RenderableState.ViewFlagsFor(GameObject);
        _surface.LodQuality = Math.Max(LODQuality, 1.5);
        _surface.Brush = BrushVisible && BrushRadius > 0
            ? new TerrainBrushOverlay(new Double2(terrain.Position.X + BrushPosition.X * data.Size, terrain.Position.Z + BrushPosition.Y * data.Size), BrushRadius * data.Size, BrushFalloff, new Float3(0.2f, 0.8f, 0.6f))
            : null;

        SyncLayers(renderer, data);
        SyncDetails(renderer, world, data, terrain);
        SyncTrees(world, data, terrain);

        if (terrain.Position != _placedAt)
        {
            _placedAt = terrain.Position;
            _details?.Reset();
            _trees?.Reset();
        }
        Double3 viewer = Viewer(_surface.Viewers) ?? terrain.Position;
        _details?.Update(viewer);
        _trees?.Update(viewer);
        return false;
    }

    // The view the props stay placed around: the one nearest the last chosen, so several views do not take turns
    private Double3? Viewer(IReadOnlyList<Double3> viewers)
    {
        if (viewers.Count == 0)
            return _viewer;
        Double3 best = viewers[0];
        if (_viewer is { } last)
            for (int i = 1; i < viewers.Count; i++)
                if (Double3.LengthSquared(viewers[i] - last) < Double3.LengthSquared(best - last))
                    best = viewers[i];
        _viewer = best;
        return best;
    }

    void IRenderSync.Detach(RenderWorld world) => Release(world);

    private void Release(RenderWorld world)
    {
        if (_surface != null)
        {
            (_world ?? world).Providers.Remove(_surface);
            Graphics.DeferDispose(_surface);
        }
        _details?.Dispose();
        _detailInstances?.Dispose();
        _trees?.Dispose();
        _treeInstances?.Dispose();
        Graphics.DeferDispose(_layers);
        Graphics.DeferDispose(_cards);
        if (_owned.IsValid() && ReferenceEquals(_owned._owner, this))
            _owned._owner = null;
        (_surface, _built, _world, _layers, _cards, _owned) = (null, null, null, null, null, null);
        (_details, _detailInstances, _trees, _treeInstances) = (null, null, null, null);
        (_layerSignature, _detailSignature, _treeSignature) = (0, 0, 0);
        _viewer = null;
        _kinds.Clear();
    }

    private void SyncLayers(Renderer renderer, TerrainData data)
    {
        HashCode hash = new();
        bool ready = true;
        foreach (TerrainLayer layer in data.Layers)
        {
            ready &= Ready(layer.Albedo, ref hash) & Ready(layer.NormalMap, ref hash) & Ready(layer.MaskMap, ref hash);
            hash.Add((layer.Tiling, layer.Roughness, layer.HeightBlend, layer.HexTiling, layer.MacroVariation));
        }
        int signature = hash.ToHashCode() | 1;
        if (!ready || signature == _layerSignature)
            return;

        int size = 4;
        foreach (TerrainLayer layer in data.Layers)
            size = Math.Max(size, TerrainTextures.SizeFor(1024, layer.Albedo, layer.NormalMap, layer.MaskMap));
        List<TerrainLayerDesc> descs = [with(data.Layers.Count)];
        foreach (TerrainLayer layer in data.Layers)
        {
            byte rough = (byte)Math.Clamp(MathF.Round(layer.Roughness * 255f), 0, 255);
            byte[] albedo = (layer.Albedo.IsValid() ? TerrainTextures.Read(layer.Albedo, size, colour: true) : null) ?? TerrainTextures.Solid(size, 128, 128, 128, 128);
            byte[] surface = TerrainTextures.Solid(size, 128, 128, rough, 255);
            if (layer.NormalMap.IsValid() && TerrainTextures.Read(layer.NormalMap, size) is { } normal)
                for (int i = 0; i < size * size; i++)
                    (surface[i * 4], surface[i * 4 + 1]) = (normal[i * 4], normal[i * 4 + 1]);
            if (layer.MaskMap.IsValid() && TerrainTextures.Read(layer.MaskMap, size) is { } mask)
                for (int i = 0; i < size * size; i++)
                {
                    surface[i * 4 + 2] = (byte)Math.Clamp(MathF.Round(mask[i * 4 + 1] * layer.Roughness), 0, 255);
                    surface[i * 4 + 3] = mask[i * 4];
                }
            descs.Add(new TerrainLayerDesc
            {
                Size = size,
                Albedo = albedo,
                Surface = surface,
                TileSize = layer.Tiling,
                HeightBlend = layer.HeightBlend,
                HexTiling = layer.HexTiling,
                MacroVariation = layer.MacroVariation,
            });
        }
        TerrainLayers? old = _layers;
        _layers = descs.Count > 0 ? new TerrainLayers(renderer, descs) : null;
        _surface!.Layers = _layers;
        Graphics.DeferDispose(old);
        _layerSignature = signature;
    }

    private void SyncDetails(Renderer renderer, RenderWorld world, TerrainData data, GTerrain terrain)
    {
        HashCode hash = new();
        hash.Add(DetailDistance);
        hash.Add(RenderFlags);
        bool ready = true;
        foreach (DetailPrototype p in data.DetailPrototypes)
        {
            hash.Add((p.RenderMode, p.Density, p.Range, p.MinWidth, p.MaxWidth, p.MinHeight, p.MaxHeight, p.NoiseSize));
            hash.Add((p.HealthyColor, p.DryColor, p.RootColor, p.TipColor, p.GroundTint, p.Stiffness, p.AlignToNormal));
            if (p.RenderMode == DetailRenderMode.Grass)
                ready &= Ready(p.Texture, ref hash);
            else
                hash.Add(KindKey(p.Mesh, p.Materials));
        }
        int signature = hash.ToHashCode() | 1;
        if (!ready || signature == _detailSignature)
            return;

        List<byte[]> cards = [];
        int cardSize = 4;
        foreach (DetailPrototype p in data.DetailPrototypes)
            if (p.RenderMode == DetailRenderMode.Grass)
                cardSize = Math.Max(cardSize, TerrainTextures.SizeFor(512, p.Texture));

        TerrainDetailPrototype[] prototypes = new TerrainDetailPrototype[data.DetailPrototypes.Count];
        TerrainPropKind?[] kinds = new TerrainPropKind?[prototypes.Length];
        for (int i = 0; i < prototypes.Length; i++)
        {
            DetailPrototype p = data.DetailPrototypes[i];
            bool grass = p.RenderMode == DetailRenderMode.Grass;
            kinds[i] = grass ? null : KindOf(p, p.Mesh, p.Materials);
            if (grass)
                cards.Add((p.Texture.IsValid() ? TerrainTextures.Read(p.Texture, cardSize, colour: true) : null) ?? TerrainTextures.Solid(cardSize, 255, 255, 255, 255));
            prototypes[i] = new TerrainDetailPrototype
            {
                Mesh = kinds[i],
                Density = grass || kinds[i] != null ? p.Density : 0f,
                Range = p.Range,
                MinWidth = p.MinWidth,
                MaxWidth = p.MaxWidth,
                MinHeight = p.MinHeight,
                MaxHeight = p.MaxHeight,
                NoiseSize = p.NoiseSize,
                HealthyColor = new Float4(p.HealthyColor.R, p.HealthyColor.G, p.HealthyColor.B, p.HealthyColor.A),
                DryColor = new Float4(p.DryColor.R, p.DryColor.G, p.DryColor.B, p.DryColor.A),
                RootColor = new Float3(p.RootColor.R, p.RootColor.G, p.RootColor.B),
                TipColor = new Float3(p.TipColor.R, p.TipColor.G, p.TipColor.B),
                GroundTint = p.GroundTint,
                Stiffness = p.Stiffness,
                AlignToGround = p.AlignToNormal ? 1f : 0f,
                Card = grass ? cards.Count - 1 : 0,
            };
        }

        TerrainCards? oldCards = _cards;
        _cards = cards.Count > 0 ? new TerrainCards(renderer, cardSize, cards) : null;
        _surface!.GrassCards = _cards?.Texture;
        _surface.Details = prototypes;
        Graphics.DeferDispose(oldCards);

        _details?.Dispose();
        _detailInstances?.Dispose();
        _detailInstances = new TerrainDetailInstances(terrain, prototypes);
        _details = new TerrainProps(world, _detailInstances, kinds) { Range = DetailDistance, CellsPerUpdate = 16 };
        _detailSignature = signature;
    }

    private void SyncTrees(RenderWorld world, TerrainData data, GTerrain terrain)
    {
        HashCode hash = new();
        hash.Add(TreeDistance);
        hash.Add(RenderFlags);
        foreach (TreePrototype p in data.TreePrototypes)
            hash.Add(KindKey(p.Mesh, p.Materials));
        int signature = hash.ToHashCode() | 1;
        if (signature == _treeSignature)
            return;
        TerrainPropKind?[] kinds = new TerrainPropKind?[data.TreePrototypes.Count];
        for (int i = 0; i < kinds.Length; i++)
            kinds[i] = KindOf(data.TreePrototypes[i], data.TreePrototypes[i].Mesh, data.TreePrototypes[i].Materials);
        _trees?.Dispose();
        _treeInstances?.Dispose();
        _treeInstances = new TerrainTreeInstances(terrain);
        _trees = new TerrainProps(world, _treeInstances, kinds) { Range = TreeDistance, CellsPerUpdate = 64 };
        _treeSignature = signature;
    }

    // Whether a texture is ready to read, loading it when it is not, adding what it holds to the hash
    private static bool Ready(Texture2D? texture, ref HashCode hash)
    {
        if (texture.IsNotValid() || texture.State is AssetState.Missing or AssetState.Failed)
        {
            hash.Add(0);
            return true;
        }
        if (!texture.IsLoaded)
        {
            texture.RequestLoad();
            return false;
        }
        hash.Add(RuntimeHelpers.GetHashCode(texture));
        hash.Add(texture.ContentVersion);
        return true;
    }

    // What a prop draws as: the mesh with a material for each submesh, null while any of it loads, kept per prototype
    // until what it is made of changes
    private TerrainPropKind? KindOf(object prototype, Mesh? mesh, List<Material?> materials)
    {
        int key = KindKey(mesh, materials);
        if (_kinds.TryGetValue(prototype, out (int Key, TerrainPropKind? Kind) kept) && kept.Key == key)
            return kept.Kind;
        TerrainPropKind? kind = null;
        if (GpuMeshOf(mesh) is { } gpu)
        {
            GMaterial[] resolved = new GMaterial[mesh!.SubMeshCount];
            for (int s = 0; s < resolved.Length && kind == null; s++)
            {
                if (SubMeshMaterial(materials, s) is not { } ready)
                    break;
                resolved[s] = ready;
                if (s == resolved.Length - 1)
                    kind = new TerrainPropKind { Mesh = gpu, Materials = resolved, Flags = RenderFlags };
            }
        }
        _kinds[prototype] = (key, kind);
        return kind;
    }

    // What a prop is made of as the GPU has it, changing when its mesh or a material is swapped or finishes loading
    private int KindKey(Mesh? mesh, List<Material?> materials)
    {
        HashCode hash = new();
        hash.Add(RenderFlags);
        GpuMesh? gpu = GpuMeshOf(mesh);
        hash.Add(gpu);
        if (gpu != null)
            for (int s = 0; s < mesh!.SubMeshCount; s++)
                hash.Add(SubMeshMaterial(materials, s));
        return hash.ToHashCode();
    }

    // A submesh's material, the first one set standing in where it has none, the default where none is set
    private static GMaterial? SubMeshMaterial(List<Material?> materials, int submesh)
    {
        Material? material = submesh < materials.Count ? materials[submesh] : null;
        for (int i = 0; material.IsNotValid() && i < materials.Count; i++)
            material = materials[i];
        return material.IsValid() ? Material.GpuMaterialOf(material) : RenderableState.DefaultGpuMaterial;
    }

    /// <summary>The Graphite mesh of a Prowl mesh, uploaded and ready to draw, loading it when it is not.</summary>
    internal static GpuMesh? GpuMeshOf(Mesh? mesh)
    {
        if (mesh.IsNotValid()) return null;
        if (!mesh.IsLoaded)
        {
            mesh.RequestLoad();
            return null;
        }
        mesh.Upload();
        return mesh.GpuMesh;
    }

    #endregion

    /// <summary>Casts a ray at the ground, giving where it hits in the world and across the terrain from 0 to 1.</summary>
    public bool Raycast(Ray ray, out Float3 hitPoint, out Float2 terrainUV)
    {
        hitPoint = Float3.Zero;
        terrainUV = Float2.Zero;
        TerrainData? data = Data;
        if (data.IsNotValid())
            return false;
        GTerrain terrain = EffectiveTerrain ?? data.Terrain;
        Place(data.Terrain, terrain);
        Float3 position = Transform.Position;
        Float3 direction = Float3.Normalize(ray.Direction);
        if (!terrain.Raycast(new Double3(ray.Origin.X, ray.Origin.Y, ray.Origin.Z), direction, data.Size * 4.0 + data.Height, out TerrainHit hit))
            return false;
        hitPoint = new Float3((float)hit.Position.X, (float)hit.Position.Y, (float)hit.Position.Z);
        terrainUV = new Float2((hitPoint.X - position.X) / data.Size, (hitPoint.Z - position.Z) / data.Size);
        return true;
    }

    /// <summary>Lets the scene view select the terrain where its ground is clicked.</summary>
    bool IRaycastRenderer.Raycast(Ray worldRay, out float distance)
    {
        bool hit = Raycast(worldRay, out Float3 point, out _);
        distance = hit ? Float3.Distance(worldRay.Origin, point) : 0f;
        return hit;
    }
}
