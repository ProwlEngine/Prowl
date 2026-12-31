// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Jitter2.LinearMath;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Runtime.Terrain;
using Prowl.Vector;

using GTerrain = Prowl.Graphite.Rendering.TerrainData;
using TerrainData = Prowl.Runtime.TerrainData;

namespace Prowl.Runtime;

/// <summary>
/// Collides with the ground of the <see cref="TerrainComponent"/> beside it, at the finest samples it draws: its data's
/// own heights and holes with every stamp over them.
/// </summary>
[RequireComponent(typeof(TerrainComponent))]
[AddComponentMenu("Physics/Colliders/Terrain Collider")]
[ComponentIcon("\uf6fc")] // Mountain
[MovedFrom("Prowl.Runtime")]
public class TerrainCollider : Component, ITerrainHeightProvider
{
    private TerrainComponent _terrain;
    private TerrainHeightmapProxy _heightmapProxy;
    private TerrainCollisionFilter _collisionFilter;
    private bool _isRegistered;
    private uint _lastTransformVersion;

    // What the registration was built from. The triangle ID range is sized from the resolution, so a new
    // resolution or asset needs a fresh registration, while size and height only move the bounds
    private TerrainData? _registeredData;
    private int _registeredResolution;
    private float _registeredSize;
    private float _registeredHeight;

    // The ground contacts were found on, whose edits take away those under them
    private GTerrain? _ground;

    #region ITerrainHeightProvider, sampling the ground as TerrainComponent.EffectiveTerrain has it

    public int Width => Resolution;
    public int Height => Resolution;

    private TerrainData? Data => _terrain.IsValid() ? _terrain.Data : null;

    private int Resolution
    {
        get
        {
            TerrainData? data = Data;
            return data.IsValid() ? data.HeightmapResolution : 0;
        }
    }

    /// <summary>
    /// The grid placement, refreshed from the transform once per frame rather than read per query. The
    /// broad phase samples this from Jitter's worker threads, and Transform's cached world matrix is not
    /// safe to touch concurrently; caching also keeps the per-sample height lookup off it entirely.
    /// <para/>
    /// The grid is defined in terrain-local space and placed at the terrain's position, which like the
    /// terrain it draws is never turned or scaled.
    /// </summary>
    public Float4x4 LocalToWorld => _localToWorld;

    public Float4x4 WorldToLocal => _worldToLocal;

    public float CellSize => _cellSize;

    public JBoundingBox WorldBounds => _worldBounds;

    private Float4x4 _localToWorld = Float4x4.Identity;
    private Float4x4 _worldToLocal = Float4x4.Identity;
    private float _cellSize;
    private JBoundingBox _worldBounds;

    private void RefreshPlacement()
    {
        Float3 position = Transform.Position;
        _localToWorld = Float4x4.CreateTranslation(position);
        _worldToLocal = Float4x4.CreateTranslation(-position);

        TerrainData? data = Data;
        if (data.IsNotValid() || data.HeightmapResolution < 2)
        {
            _cellSize = 0.0f;
            _worldBounds = new JBoundingBox(JVector.Zero, JVector.Zero);
            return;
        }

        _cellSize = data.Size / (data.HeightmapResolution - 1);

        // Local bounds spanning the full possible height range (sculpting can never leave them), moved to
        // where the terrain sits.
        _worldBounds = new JBoundingBox(
            new JVector(position.X, position.Y - data.Height * 0.1f, position.Z),
            new JVector(position.X + data.Size, position.Y + data.Height, position.Z + data.Size));
    }

    /// <summary>Height in terrain-local units. Placement and scale come from <see cref="LocalToWorld"/>.</summary>
    public bool TryGetHeight(int x, int z, out float height)
    {
        height = 0;
        if (_terrain.IsNotValid()) return false;
        TerrainData? data = Data;
        if (data.IsNotValid()) return false;

        int res = data.HeightmapResolution;
        if (x < 0 || x >= res || z < 0 || z >= res) return false;

        height = _terrain.GetHeight(x, z);
        return true;
    }

    public bool IsValidCell(int x, int z)
    {
        int res = Resolution;
        return x >= 0 && x < res - 1 && z >= 0 && z < res - 1;
    }

    public bool IsCellHole(int x, int z)
    {
        return _terrain.IsValid() && _terrain.IsCellHole(x, z);
    }

    #endregion

    public override void OnEnable()
    {
        base.OnEnable();

        _terrain = GetComponent<TerrainComponent>();
        if (_terrain.IsNotValid())
        {
            Debug.LogError("TerrainCollider requires a TerrainComponent on the same GameObject.");
            Enabled = false;
            return;
        }

        RegisterWithPhysics();
    }

    public override void OnDisable()
    {
        base.OnDisable();
        UnregisterFromPhysics();
    }

    public override void OnValidate()
    {
        base.OnValidate();
        if (_isRegistered)
        {
            UnregisterFromPhysics();
            RegisterWithPhysics();
        }
    }

    protected override void OnDispose()
    {
        UnregisterFromPhysics();
        base.OnDispose();
    }

    private void RegisterWithPhysics()
    {
        PhysicsWorld physics = ScenePhysics;
        if (_isRegistered || physics == null || _terrain.IsNotValid())
            return;

        // Collider registration happens once: block-load the terrain data (prioritized) so a
        // transient null from async streaming doesn't leave the terrain without collision.
        if (_terrain.Data is { } stored) stored.Load();
        TerrainData? terrainData = _terrain.Data;
        if (terrainData.IsNotValid()) return;

        RefreshPlacement();

        _heightmapProxy = new TerrainHeightmapProxy(this);
        _collisionFilter = new TerrainCollisionFilter(physics.World, _heightmapProxy, this);

        physics.RegisterTerrain(_heightmapProxy, _collisionFilter, this);
        _lastTransformVersion = Collider.ComputeTransformVersion(Transform, null);
        _registeredData = terrainData;
        _registeredResolution = terrainData.HeightmapResolution;
        _registeredSize = terrainData.Size;
        _registeredHeight = terrainData.Height;
        _isRegistered = true;
        FollowGround(_terrain.EffectiveTerrain);
    }

    private void FollowGround(GTerrain? ground)
    {
        if (_ground != null)
            _ground.Edited -= OnGroundEdited;
        _ground = ground;
        if (_ground != null)
            _ground.Edited += OnGroundEdited;
    }

    private void OnGroundEdited(TerrainEdited edited)
    {
        if (!MainThreadContext.OnMainThread || _ground == null || !edited.Heights && (edited.Layers & TerrainPageLayers.Holes) == 0)
            return;
        // The ground only stands where its GameObject does once something draws or stamps it
        Float3 position = Transform.Position;
        Double2 shift = new(position.X - _ground.Position.X, position.Z - _ground.Position.Z);
        ScenePhysics?.RemoveTerrainContacts(_collisionFilter, (Float2)(edited.Min + shift), (Float2)(edited.Max + shift), wakeOver: true);
    }

    internal void SyncEffectiveGround()
    {
        if (!_isRegistered || !MainThreadContext.OnMainThread || _terrain.IsNotValid())
            return;
        GTerrain? ground = _terrain.EffectiveTerrain;
        if (ReferenceEquals(ground, _ground))
            return;
        FollowGround(ground);
        ScenePhysics?.RemoveTerrainContacts(_collisionFilter, new Float2((float)_worldBounds.Min.X, (float)_worldBounds.Min.Z), new Float2((float)_worldBounds.Max.X, (float)_worldBounds.Max.Z), wakeOver: true);
    }

    public override void Update()
    {
        if (!_isRegistered)
        {
            // Picks the collider up once its terrain has data to collide with
            RegisterWithPhysics();
            return;
        }

        TerrainData? data = Data;
        if (data != _registeredData || data.IsNotValid() || data.HeightmapResolution != _registeredResolution)
        {
            UnregisterFromPhysics();
            RegisterWithPhysics();
            return;
        }

        // The first stamp and the last one gone put other ground in place of the one there was, with no edit to tell where
        SyncEffectiveGround();

        // Re-read the placement and re-fit the broad-phase bounds when the terrain (or an ancestor)
        // moves or the data is resized. Doing it here, on the main thread, is what lets the filter
        // sample it from workers.
        uint version = Collider.ComputeTransformVersion(Transform, null);
        if (version == _lastTransformVersion && data.Size == _registeredSize && data.Height == _registeredHeight) return;

        _lastTransformVersion = version;
        _registeredSize = data.Size;
        _registeredHeight = data.Height;
        RefreshPlacement();

        ScenePhysics?.RefreshTerrain(_heightmapProxy);
    }

    private void UnregisterFromPhysics()
    {
        FollowGround(null);
        PhysicsWorld physics = ScenePhysics;
        if (!_isRegistered || physics == null)
            return;

        physics.UnregisterTerrain(_heightmapProxy, _collisionFilter);

        _heightmapProxy = null;
        _collisionFilter = null;
        _registeredData = null;
        _isRegistered = false;
    }

    /// <summary>
    /// Gets the world-space height at the specified world position.
    /// </summary>
    public float GetWorldHeight(float worldX, float worldZ)
    {
        if (_terrain.IsNotValid()) return 0;
        TerrainData? data = Data;
        if (data.IsNotValid()) return 0;

        Float3 position = Transform.Position;
        return position.Y + _terrain.GetInterpolatedHeight((worldX - position.X) / data.Size, (worldZ - position.Z) / data.Size);
    }
}
