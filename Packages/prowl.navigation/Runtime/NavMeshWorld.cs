// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

using Prowl.Recast.Core;
using Prowl.Recast.Core.Numerics;
using Prowl.Recast.Detour;
using Prowl.Recast.Detour.Crowd;
using Prowl.Recast.Detour.TileCache;

using Prowl.Runtime.Diagnostics;
using Prowl.Vector;

namespace Prowl.Runtime;

/// <summary>
/// Per-scene navigation state: the registered navmeshes, the query API over them, and (once
/// agents register) the crowd simulation. Each scene has its own.
/// <para/>
/// Queries are thread-safe: each takes a pooled Detour query under a read lock, so gameplay
/// code may path-find from worker threads. Tile mutations take the write lock and invalidate
/// pooled queries.
/// </summary>
public sealed class NavMeshWorld : SceneModule
{
    private static volatile NavMeshWorldSettings s_defaultSettings = new();

    /// <summary>The settings every new world starts from. Assigning also affects nothing already
    /// constructed; use <see cref="ApplySettings"/> for a live world.</summary>
    public static NavMeshWorldSettings DefaultSettings
    {
        get => s_defaultSettings;
        set => s_defaultSettings = (value ?? throw new ArgumentNullException(nameof(value))).Clone();
    }

    public NavMeshWorld() => ApplySettings(s_defaultSettings);

    /// <summary>Make <paramref name="settings"/> the defaults for new worlds and apply them to every world made already.</summary>
    public static void ApplyProjectSettings(NavMeshWorldSettings settings)
    {
        DefaultSettings = settings;
        foreach (Resources.Scene world in Resources.Scene.All)
            world.Navigation.ApplySettings(settings);
    }

    /// <summary>Copy every tunable from <paramref name="settings"/>. Crowd radius and obstacle capacity
    /// only reach crowds and navmeshes created afterwards.</summary>
    public void ApplySettings(NavMeshWorldSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MaxPolyPath = settings.MaxPolyPath;
        MaxStraightPath = settings.MaxStraightPath;
        DefaultQueryExtents = settings.DefaultQueryExtents;
        CrowdMaxAgentRadius = settings.CrowdMaxAgentRadius;
        TileCacheMaxObstacles = settings.TileCacheMaxObstacles;
        MaxTileUpdatesPerFrame = settings.MaxTileUpdatesPerFrame;
        for (ObstacleAvoidanceType quality = ObstacleAvoidanceType.LowQualityObstacleAvoidance; quality <= ObstacleAvoidanceType.HighQualityObstacleAvoidance; quality++)
            SetObstacleAvoidance(quality, settings.GetAvoidance(quality));
    }

    private int _maxPolyPath;
    private int _maxStraightPath;

    /// <summary>How many navmesh polygons one path may cross. See <see cref="NavMeshWorldSettings.MaxPolyPath"/>.</summary>
    public int MaxPolyPath
    {
        get => _maxPolyPath;
        set => _maxPolyPath = Math.Max(2, value);
    }

    /// <summary>How many corners one path may have. See <see cref="NavMeshWorldSettings.MaxStraightPath"/>.</summary>
    public int MaxStraightPath
    {
        get => _maxStraightPath;
        set => _maxStraightPath = Math.Max(2, value);
    }

    private readonly List<NavMeshInstance> _instances = [];
    private readonly Lock _instancesLock = new();

    [ThreadStatic] private static NavMeshDetourFilter? s_scratchFilter;
    private static readonly RcRand s_random = new(Random.Shared);

    // Boxed because queries read the extents from worker threads and a Float3 is three separate
    // floats: a plain field could be read mid-assignment and snap against a mix of the old and
    // new value. Storing it behind a reference makes publication a single atomic write, so a
    // reader sees one whole value or the other. Only the setter allocates.
    private volatile object _defaultQueryExtents = Float3.Zero;

    /// <summary>Default half-extents used to snap query positions onto the navmesh, in world
    /// units. Larger values tolerate more vertical mismatch but can snap to the wrong floor.</summary>
    public Float3 DefaultQueryExtents
    {
        get => (Float3)_defaultQueryExtents;
        set => _defaultQueryExtents = value;
    }

    /// <summary>Maximum agent radius the crowds' proximity grids are sized for. Agents with a
    /// larger <c>Radius</c> degrade neighbour queries silently, so registration warns when one
    /// exceeds this. Each crowd reads it at creation.</summary>
    public float CrowdMaxAgentRadius;

    // One crowd per agent type, created when the first agent of that type registers and
    // dropped when the navmesh instance it steers against is removed (its agents rejoin the
    // replacement crowd when one registers). Main-thread only, like registration.
    private readonly Dictionary<int, NavMeshCrowdEntry> _crowds = [];

    /// <summary>How many agent types currently have a crowd. Lets components notice cheaply
    /// that a crowd appeared (the first agent of a type registering) without walking the
    /// agent-type table every frame.</summary>
    internal int CrowdCount => _crowds.Count;

    /// <summary>The crowd steering agents of the given type, or null while none have
    /// registered. Advanced use — Prowl agents manage their crowd membership themselves.</summary>
    public DtCrowd? GetNativeCrowd(NavMeshAgentTypeId agentTypeId = default)
        => _crowds.TryGetValue(agentTypeId, out NavMeshCrowdEntry? entry) ? entry.Crowd : null;

    /// <summary>Every live crowd, including those of agent types since removed from the project table.</summary>
    internal IEnumerable<NavMeshCrowdEntry> Crowds => _crowds.Values;

    /// <summary>
    /// Get or create the crowd for the instance's agent type. Called by agents on
    /// registration; the crowd binds to the instance's Detour navmesh and is dropped with it.
    /// </summary>
    internal NavMeshCrowdEntry EnsureCrowd(NavMeshInstance instance)
    {
        int agentTypeId = instance.AgentTypeId;
        if (_crowds.TryGetValue(agentTypeId, out NavMeshCrowdEntry? existing)) return existing;

        // The factory runs for all 16 slots inside the DtCrowd constructor; every slot gets a
        // mutable filter we keep, so slot configs can change without touching the crowd.
        var filters = new NavMeshDetourFilter[DtCrowdConst.DT_CROWD_MAX_QUERY_FILTER_TYPE];
        var crowd = new DtCrowd(new DtCrowdConfig(CrowdMaxAgentRadius), instance.NativeNavMesh,
            i => filters[i] = new NavMeshDetourFilter());

        ApplyAvoidance(crowd);

        var entry = new NavMeshCrowdEntry(crowd, instance, filters);
        _crowds[agentTypeId] = entry;
        return entry;
    }

    // Indexed by ObstacleAvoidanceType - 1. Kept on the world so a replacement crowd re-applies them.
    private readonly ObstacleAvoidanceSettings[] _avoidance = new ObstacleAvoidanceSettings[4];

    /// <summary>The obstacle avoidance tuning agents of the given quality steer with.</summary>
    public ObstacleAvoidanceSettings GetObstacleAvoidance(ObstacleAvoidanceType quality)
        => _avoidance[AvoidanceSlot(quality)];

    /// <summary>Replace the obstacle avoidance tuning for a quality level. Applies to live crowds
    /// immediately and to any crowd created later.</summary>
    public void SetObstacleAvoidance(ObstacleAvoidanceType quality, ObstacleAvoidanceSettings settings)
    {
        int slot = AvoidanceSlot(quality);
        _avoidance[slot] = settings;
        foreach (NavMeshCrowdEntry entry in _crowds.Values)
            entry.Crowd.SetObstacleAvoidanceParams(slot, settings.ToDetour());
    }

    private void ApplyAvoidance(DtCrowd crowd)
    {
        for (int slot = 0; slot < _avoidance.Length; slot++)
            crowd.SetObstacleAvoidanceParams(slot, _avoidance[slot].ToDetour());
    }

    private static int AvoidanceSlot(ObstacleAvoidanceType quality)
    {
        if (quality is < ObstacleAvoidanceType.LowQualityObstacleAvoidance or > ObstacleAvoidanceType.HighQualityObstacleAvoidance)
            throw new ArgumentOutOfRangeException(nameof(quality), "NoObstacleAvoidance has no avoidance settings.");
        return (int)quality - 1;
    }

    /// <summary>Raised when a navmesh registers, before <see cref="NavMeshChanged"/>. Main thread.</summary>
    public event Action<NavMeshInstance>? InstanceRegistered;

    /// <summary>Raised when a navmesh unregisters, including a rebake replacing it and scene
    /// teardown, before <see cref="NavMeshChanged"/>. Main thread.</summary>
    public event Action<NavMeshInstance>? InstanceUnregistered;

    /// <summary>Raised at the start of each navigation update, before the crowd steps.</summary>
    public event Action<float>? PreUpdate;

    /// <summary>Raised whenever a navmesh is added, removed, or mutated — including on every
    /// frame a carve is still converging, so a listener that only wants the finished result
    /// should use <see cref="NavMeshSettled"/>.</summary>
    public event Action? NavMeshChanged;

    /// <summary>
    /// Raised when queued work finishes and the navmesh is stable again. A carve spans several
    /// frames, and anything expensive — re-pathing a crowd, rebuilding a cached triangulation —
    /// wants to run once at the end rather than on each of them.
    /// <para/>
    /// MAY NEVER FIRE: an obstacle moving every frame re-queues work as fast as the pump drains it, so
    /// anything that must happen eventually needs its own bound, as the deferred tile swap has.
    /// </summary>
    public event Action? NavMeshSettled;

    #region Registration

    /// <summary>How many obstacles one navmesh may carve at once, read when a surface registers. A
    /// <see cref="NavMeshObstacle"/> that enables once the pool is full cuts no hole and warns.</summary>
    public int TileCacheMaxObstacles;

    /// <summary>Tiles each instance may rebuild per frame while draining queued carves. Values
    /// below 1 are treated as 1.</summary>
    public int MaxTileUpdatesPerFrame;

    /// <summary>
    /// Instantiate and register a baked navmesh. Returns the instance handle, or null when the
    /// data has no tiles, fails to instantiate, or its agent type already has one.
    /// <para/>
    /// Threading: fires <see cref="NavMeshChanged"/> synchronously on the calling thread, and
    /// subscribers (agents, editor overlays) touch the crowd and Transforms — call from the
    /// main thread, or guarantee nothing is subscribed. (Queries are the thread-safe surface;
    /// registration is not.)
    /// </summary>
    public NavMeshInstance? AddNavMeshData(NavMeshData data)
    {
        if (data.IsNotValid() || !data.HasTiles) return null;

        // Refused before instantiating: a query attaches to exactly one Detour navmesh, so a
        // second registration would contour every tile and then never be consulted.
        int agentTypeId = data.Settings.AgentTypeId;
        NavMeshInstance? existing = GetInstance(agentTypeId);
        if (existing != null)
        {
            // Keyed on the data too: the same type collides again in the next scene the editor
            // opens, and reported-once ids outlive a scene change.
            Debug.LogWarningOnce($"Navigation.DuplicateAgentType.{agentTypeId}.{data.Name}",
                $"[Navigation] Agent type {NavMeshAgentTypes.GetName(agentTypeId)} already has a navmesh{OwnerOf(existing)}; '{data.Name}' is ignored. One surface per agent type per scene; bake as a single surface or give them separate agent types.");
            return null;
        }

        NavMeshInstance instance;
        try
        {
            DtTileCache cache = data.CreateTileCache(TileCacheMaxObstacles, out NavMeshTileBuilder.ProwlTileCacheMeshProcess links);
            instance = new NavMeshInstance(data, cache, links);
        }
        catch (Exception e)
        {
            // Type and stack included deliberately: the throw comes from inside Detour, several
            // frames below anything the message alone would name, and without them an
            // instantiation failure is undiagnosable from the console.
            Debug.LogError($"[Navigation] Failed to instantiate NavMeshData '{data.Name}' ({data.CacheLayers.Count} layers, MaxTiles={data.MaxTiles}, tile={data.Settings.EffectiveTileSize} voxels, voxel={data.Settings.EffectiveVoxelSize:0.####}): {e}");
            return null;
        }

        lock (_instancesLock)
            _instances.Add(instance);
        InstanceRegistered?.Invoke(instance);
        NavMeshChanged?.Invoke();
        return instance;
    }

    // A runtime bake leaves every NavMeshData with the same placeholder name, so the asset name
    // alone identifies nothing.
    private string OwnerOf(NavMeshInstance instance)
    {
        for (int i = 0; i < _surfaces.Count; i++)
            if (ReferenceEquals(_surfaces[i].Instance, instance))
                return $" (on '{_surfaces[i].GameObject.Name}')";
        return $" ('{instance.NavMeshData.Name}')";
    }

    /// <summary>Unregister a navmesh. Blocks until in-flight queries on it finish.</summary>
    public void RemoveNavMeshData(NavMeshInstance? instance) => RemoveNavMeshData(instance, handOver: true);

    /// <inheritdoc cref="RemoveNavMeshData(NavMeshInstance?)"/>
    /// <param name="instance">The navmesh to unregister.</param>
    /// <param name="handOver">Register a spare surface of the type once this one is gone.</param>
    internal void RemoveNavMeshData(NavMeshInstance? instance, bool handOver)
    {
        if (instance == null) return;

        bool removed;
        lock (_instancesLock)
            removed = _instances.Remove(instance);
        if (!removed) return;

        instance.Retire();

        // A crowd steers against its instance's DtNavMesh; it must not survive the mesh.
        // Its agents notice their crowd is gone via NavMeshChanged and rejoin the next one
        // (keeping their destinations) when a replacement instance registers. Other agent
        // types' crowds are untouched.
        if (_crowds.TryGetValue(instance.AgentTypeId, out NavMeshCrowdEntry? entry)
            && ReferenceEquals(entry.Instance, instance))
        {
            _crowds.Remove(instance.AgentTypeId);
        }

        InstanceUnregistered?.Invoke(instance);
        NavMeshChanged?.Invoke();

        if (handOver) RegisterSpareSurface(instance.AgentTypeId);
    }

    /// <summary>Registers an enabled, unregistered surface of the agent type while the type has no
    /// navmesh. Registration only ever runs from OnEnable, so without this a scene with a spare
    /// surface of the type loses navigation entirely the moment the registered one goes away.</summary>
    internal void RegisterSpareSurface(int agentTypeId)
    {
        for (int i = 0; i < _surfaces.Count && GetInstance(agentTypeId) == null; i++)
            if (_surfaces[i].AgentTypeId == agentTypeId && _surfaces[i].Instance == null)
                _surfaces[i].RefreshRegistration();
    }

    /// <summary>Remove every registered navmesh (scene teardown).</summary>
    public void Clear()
    {
        List<NavMeshInstance> toRemove;
        lock (_instancesLock)
        {
            toRemove = [.. _instances];
            _instances.Clear();
        }
        foreach (NavMeshInstance instance in toRemove)
            instance.Retire();
        _pendingLinkTiles.Clear();
        _pendingLinkReconcile.Clear();
        _deferredTileSwaps.Clear();
        _crowds.Clear();
        // The component registries go too. Teardown disposes GameObjects after this, and their
        // OnDisable unregisters them one by one, but a component already destroyed never will:
        // leaving its entry keeps the scene's whole object graph alive behind this world.
        _links.Clear();
        _surfaces.Clear();
        foreach (NavMeshInstance instance in toRemove)
            InstanceUnregistered?.Invoke(instance);
        if (toRemove.Count > 0)
            NavMeshChanged?.Invoke();
    }

    /// <summary>Copy every registered navmesh into <paramref name="results"/>, cleared first.</summary>
    internal void CopyInstances(List<NavMeshInstance> results)
    {
        results.Clear();
        lock (_instancesLock)
            results.AddRange(_instances);
    }

    /// <summary>The registered navmesh for an agent type, or null. At most one exists:
    /// <see cref="AddNavMeshData"/> refuses a second.</summary>
    public NavMeshInstance? GetInstance(NavMeshAgentTypeId agentTypeId = default)
    {
        lock (_instancesLock)
        {
            for (int i = 0; i < _instances.Count; i++)
                if (_instances[i].AgentTypeId == agentTypeId)
                    return _instances[i];
        }
        return null;
    }

    /// <summary>
    /// Run a mutation against an instance's TileCache under the write lock (layer
    /// regeneration, bulk obstacle edits). In-flight queries finish first, and pooled queries survive
    /// the mutation: a DtNavMeshQuery holds only the mesh reference and node pools it clears on entry.
    /// <para/>
    /// Threading: fires <see cref="NavMeshChanged"/> synchronously on the calling thread (see
    /// <see cref="AddNavMeshData"/> — same main-thread contract).
    /// </summary>
    /// <returns>False when the instance is no longer registered, so the mutation did not run.</returns>
    public bool MutateTileCache(NavMeshInstance instance, Action<DtTileCache> mutation)
    {
        ArgumentNullException.ThrowIfNull(instance);
        ArgumentNullException.ThrowIfNull(mutation);
        // Unregistered: its cache is no longer anyone's navmesh, and its lock may already be
        // gone. An async rebuild finishing after its surface was torn down lands here.
        if (!instance.TryEnterWrite()) return false;
        try
        {
            mutation(instance.TileCache);
        }
        finally
        {
            instance.ExitWrite();
        }
        // A mutation can leave tiles queued (added tiles rebuild lazily, obstacle edits queue
        // requests), so hand the instance to the pump regardless of what the caller did.
        instance._cachePending = true;
        instance.InvalidateLinkIds();
        NavMeshChanged?.Invoke();
        return true;
    }

    // Link id -> the enabled component that owns it, for resolving a crowd agent's off-mesh
    // connection back to the link it came from. Per world rather than per process: ids come from
    // the component's scene identifier, so a global table would let one additively loaded scene
    // answer for another's links. Main thread only, like the callbacks that fill it.
    private readonly Dictionary<int, NavMeshLink> _links = [];

    internal void RegisterLink(NavMeshLink link) => _links[link.LinkId] = link;

    /// <summary>Only if this link is the registered owner: on an id collision the loser must not
    /// evict the winner when it is disabled.</summary>
    internal void UnregisterLink(NavMeshLink link)
    {
        if (_links.TryGetValue(link.LinkId, out NavMeshLink? owner) && ReferenceEquals(owner, link))
            _links.Remove(link.LinkId);
    }

    /// <summary>The enabled link with the given id in this scene, or null (see
    /// <see cref="NavMeshLink.LinkId"/>).</summary>
    public NavMeshLink? FindLink(int linkId)
        => _links.TryGetValue(linkId, out NavMeshLink? link) && link.IsValid() ? link : null;

    /// <summary>Every enabled link in this scene. What a bake gathers its off-mesh connections
    /// from, so it never has to walk the scene to find them.</summary>
    public IReadOnlyCollection<NavMeshLink> Links => _links.Values;

    // The scene's enabled surfaces. A link needs the ones it applies to on every edit, so
    // finding them by walking every GameObject would cost a scene scan per link moved — with
    // the link collection each rebuild does nested inside it.
    private readonly List<NavMeshSurface> _surfaces = [];

    internal void RegisterSurface(NavMeshSurface surface)
    {
        if (!_surfaces.Contains(surface)) _surfaces.Add(surface);
    }

    internal void UnregisterSurface(NavMeshSurface surface)
    {
        _surfaces.Remove(surface);
        _pendingLinkTiles.Remove(surface);
        _pendingLinkReconcile.Remove(surface);
    }

    // Surfaces that registered since the last Update, whose baked links still have to be checked
    // against the scene. Held a frame so every link enabled alongside the surface (a scene loading)
    // is in the registry before the comparison runs.
    private readonly HashSet<NavMeshSurface> _pendingLinkReconcile = [];

    internal void QueueLinkReconcile(NavMeshSurface surface) => _pendingLinkReconcile.Add(surface);

    private void ReconcileBakedLinks()
    {
        foreach (NavMeshSurface surface in _pendingLinkReconcile)
            if (surface.IsValid()) surface.MarkStaleBakedLinks();
        _pendingLinkReconcile.Clear();
    }

    // Link tiles waiting to re-contour, per surface. A link edit dirties the tiles around both
    // its endpoints, and one event can edit many at once (a building coming down takes its
    // ladders with it). Applying each edit as it arrives would re-collect and re-contour
    // redundantly, so edits are held until the frame's are all in, then applied as one pass.
    private Dictionary<NavMeshSurface, List<AABB>> _pendingLinkTiles = [];

    // The batch being drained, swapped with the one above rather than enumerated in place. The
    // region lists are pooled between frames: a link following a Transform marks every frame, and
    // this is otherwise a list per surface per frame for the life of the movement.
    private Dictionary<NavMeshSurface, List<AABB>> _drainingLinkTiles = [];
    private readonly Stack<List<AABB>> _regionPool = [];

    internal void MarkLinkTilesDirty(NavMeshSurface surface, AABB region)
    {
        if (!_pendingLinkTiles.TryGetValue(surface, out List<AABB>? regions))
            _pendingLinkTiles[surface] = regions = _regionPool.Count > 0 ? _regionPool.Pop() : [];
        regions.Add(region);
    }

    /// <summary>Dirty the tiles around a link's two endpoints: one region when the padded ends
    /// overlap (the common short ladder or ledge), two when they don't, since a single box across a
    /// long link would dirty every tile between its ends.</summary>
    internal void MarkLinkEndpointsDirty(NavMeshSurface surface, Float3 start, Float3 end, float width)
    {
        float pad = width * 0.5f + 1f;
        AABB startRegion = new AABB(start, start).Expanded(pad);
        AABB endRegion = new AABB(end, end).Expanded(pad);

        if (startRegion.Intersects(endRegion))
        {
            MarkLinkTilesDirty(surface, startRegion.Encapsulating(endRegion));
            return;
        }

        MarkLinkTilesDirty(surface, startRegion);
        MarkLinkTilesDirty(surface, endRegion);
    }

    private void DrainLinkTiles()
    {
        if (_pendingLinkTiles.Count == 0) return;

        // Swapped out before draining: a rebuild raises NavMeshChanged synchronously, and a
        // handler is free to disable a link or surface from it. Mutating the collection being
        // enumerated would lose anything marked mid-drain; against the swapped-in batch it
        // simply joins next frame's instead, which is where it belongs anyway.
        (_pendingLinkTiles, _drainingLinkTiles) = (_drainingLinkTiles, _pendingLinkTiles);

        foreach ((NavMeshSurface surface, List<AABB> regions) in _drainingLinkTiles)
        {
            // One surface failing must not strand the rest, or leave its region list both pooled and queued.
            try
            {
                if (surface.IsValid())
                    surface.RebuildLinkTiles(CollectionsMarshal.AsSpan(regions));
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Navigation] Rebuilding the link tiles of '{surface.GameObject.Name}' threw and was skipped: {ex}");
            }
            regions.Clear();
            _regionPool.Push(regions);
        }
        _drainingLinkTiles.Clear();
    }

    /// <summary>Every enabled surface in this scene, whether or not it has a navmesh loaded.</summary>
    public IReadOnlyList<NavMeshSurface> Surfaces => _surfaces;

    #endregion

    #region Query lease

    /// <summary>
    /// Rent a thread-safe query over the agent type's navmesh. Dispose the lease promptly —
    /// it holds a read lock that blocks navmesh mutations. Returns false when no navmesh is
    /// registered for the agent type.
    /// </summary>
    public bool TryRentQuery(out NavMeshQueryLease lease, NavMeshAgentTypeId agentTypeId = default)
    {
        NavMeshInstance? instance = GetInstance(agentTypeId);
        // Acquiring is what keeps the instance's lock alive for the life of the lease: it may be
        // unregistered a moment from now, and the last user out is what disposes. A retired one
        // refuses, so a query never begins against a navmesh the world has already dropped.
        if (instance == null || !instance.TryEnterRead())
        {
            lease = default;
            return false;
        }

        if (!instance._queryPool.TryTake(out DtNavMeshQuery? query))
            query = new DtNavMeshQuery(instance.NativeNavMesh);
        lease = new NavMeshQueryLease(instance, query);
        return true;
    }

    #endregion

    #region Queries

    // The query's Detour filter, one per thread: a query runs synchronously on the caller's thread.
    internal static NavMeshDetourFilter DetourFilter(in NavMeshQueryFilter filter)
    {
        NavMeshDetourFilter detour = s_scratchFilter ??= new NavMeshDetourFilter();
        detour.Set(filter);
        return detour;
    }

    /// <summary>Calculate a path between two points. Returns true when the resulting path is
    /// complete or partial; <paramref name="path"/> carries the corners and exact status.</summary>
    public bool CalculatePath(Float3 sourcePosition, Float3 targetPosition, NavMeshPath path, NavMeshQueryFilter filter = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        path.ClearCorners();

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            DtNavMeshQuery query = lease.Query;
            NavMeshDetourFilter detour = DetourFilter(filter);
            RcVec3f ext = DefaultQueryExtents.ToRc();

            query.FindNearestPoly(sourcePosition.ToRc(), ext, detour, out long startRef, out RcVec3f startPt, out _);
            query.FindNearestPoly(targetPosition.ToRc(), ext, detour, out long endRef, out RcVec3f endPt, out _);
            if (startRef == 0 || endRef == 0)
                return false;

            // Read once: the ceilings are settable, and a change between the rent and the span
            // would size a buffer to one value and index it by another.
            int maxPolys = MaxPolyPath, maxCorners = MaxStraightPath;

            long[] polys = ArrayPool<long>.Shared.Rent(maxPolys);
            DtStraightPath[] straight = ArrayPool<DtStraightPath>.Shared.Rent(maxCorners);
            try
            {
                DtStatus status = query.FindPath(startRef, endRef, startPt, endPt, detour, polys.AsSpan(0, maxPolys), out int polyCount, maxPolys);
                if (status.Failed() || polyCount == 0)
                    return false;

                // A partial path's last poly isn't the target poly; steer to the closest point
                // on it instead of the unreachable target.
                bool partial = polys[polyCount - 1] != endRef;
                RcVec3f steerTarget = endPt;
                if (partial)
                    query.ClosestPointOnPoly(polys[polyCount - 1], endPt, out steerTarget, out _);

                DtStatus straightStatus = query.FindStraightPath(startPt, steerTarget, polys.AsSpan(0, polyCount), polyCount,
                    straight.AsSpan(0, maxCorners), out int cornerCount, maxCorners, 0);
                if (straightStatus.Failed() || cornerCount == 0)
                    return false;

                // A corner buffer filled to capacity means FindStraightPath truncated the
                // path; reporting that as complete would lie to the caller.
                if (cornerCount >= maxCorners)
                    partial = true;

                path.Set(straight.AsSpan(0, cornerCount), polys.AsSpan(0, polyCount),
                    partial ? NavMeshPathStatus.PathPartial : NavMeshPathStatus.PathComplete);
                return true;
            }
            finally
            {
                ArrayPool<long>.Shared.Return(polys);
                ArrayPool<DtStraightPath>.Shared.Return(straight);
            }
        }
    }

    /// <summary>Find the closest point on the navmesh within <paramref name="maxDistance"/> of
    /// <paramref name="sourcePosition"/>.</summary>
    public bool SamplePosition(Float3 sourcePosition, out NavMeshHit hit, float maxDistance, NavMeshQueryFilter filter = default)
    {
        hit = default;

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            var ext = new RcVec3f(maxDistance, maxDistance, maxDistance);
            lease.Query.FindNearestPoly(sourcePosition.ToRc(), ext, DetourFilter(filter), out long nearestRef, out RcVec3f nearestPt, out _);
            if (nearestRef == 0)
                return false;

            Float3 position = nearestPt.ToFloat3();
            float distance = (float)Float3.Distance(sourcePosition, position);
            if (distance > maxDistance)
                return false;

            hit.Position = position;
            hit.Normal = Float3.UnitY;
            hit.Distance = distance;
            hit.Mask = GetPolyAreaMask(lease.Query.GetAttachedNavMesh(), nearestRef);
            hit.Hit = true;
            return true;
        }
    }

    /// <summary>Pick a random point anywhere on the navmesh. Tiles are picked evenly, then polygons by
    /// area within the tile. The point can be on an island the caller cannot walk to, use
    /// <see cref="FindRandomPointAround"/> for one that is reachable.</summary>
    public bool FindRandomPoint(out NavMeshHit hit, NavMeshQueryFilter filter = default)
    {
        hit = default;

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            DtStatus status = lease.Query.FindRandomPoint(DetourFilter(filter), s_random, out long randomRef, out RcVec3f randomPt);
            if (status.Failed() || randomRef == 0)
                return false;

            hit.Position = randomPt.ToFloat3();
            hit.Normal = Float3.UnitY;
            hit.Mask = GetPolyAreaMask(lease.Query.GetAttachedNavMesh(), randomRef);
            hit.Hit = true;
            return true;
        }
    }

    /// <summary>Pick a random point within <paramref name="radius"/> of <paramref name="center"/>,
    /// weighted by area. The search walks the navmesh outward from the center, so the point is
    /// connected to it and an agent standing at the center can walk there.</summary>
    public bool FindRandomPointAround(Float3 center, float radius, out NavMeshHit hit, NavMeshQueryFilter filter = default)
    {
        hit = default;

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            DtNavMeshQuery query = lease.Query;
            NavMeshDetourFilter detour = DetourFilter(filter);
            query.FindNearestPoly(center.ToRc(), DefaultQueryExtents.ToRc(), detour, out long startRef, out RcVec3f startPt, out _);
            if (startRef == 0)
                return false;

            DtStatus status = query.FindRandomPointWithinCircle(startRef, startPt, radius, detour, s_random, out long randomRef, out RcVec3f randomPt);
            if (status.Failed() || randomRef == 0)
                return false;

            Float3 position = randomPt.ToFloat3();
            hit.Position = position;
            hit.Normal = Float3.UnitY;
            hit.Distance = (float)Float3.Distance(center, position);
            hit.Mask = GetPolyAreaMask(query.GetAttachedNavMesh(), randomRef);
            hit.Hit = true;
            return true;
        }
    }

    /// <summary>Trace a walkability ray along the navmesh surface. Returns true when the ray is
    /// blocked before the target; <paramref name="hit"/> holds the blocking edge either way.</summary>
    public bool Raycast(Float3 sourcePosition, Float3 targetPosition, out NavMeshHit hit, NavMeshQueryFilter filter = default)
    {
        hit = default;

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            DtNavMeshQuery query = lease.Query;
            NavMeshDetourFilter detour = DetourFilter(filter);
            RcVec3f end = targetPosition.ToRc();

            query.FindNearestPoly(sourcePosition.ToRc(), DefaultQueryExtents.ToRc(), detour, out long startRef, out RcVec3f startPt, out _);
            if (startRef == 0)
                return false;

            int maxPolys = MaxPolyPath;
            long[] polys = ArrayPool<long>.Shared.Rent(maxPolys);
            try
            {
                DtStatus status = query.Raycast(startRef, startPt, end, detour, out float t, out RcVec3f normal,
                    polys.AsSpan(0, maxPolys), out int _, maxPolys);
                if (status.Failed())
                    return false;

                bool blocked = t < float.MaxValue;
                Float3 position = blocked
                    ? RcVec3f.Lerp(startPt, end, Math.Clamp(t, 0f, 1f)).ToFloat3()
                    : end.ToFloat3();

                hit.Position = position;
                hit.Normal = blocked ? normal.ToFloat3() : Float3.UnitY;
                hit.Distance = (float)Float3.Distance(sourcePosition, position);
                // The area walked out of, which is the one the wall belongs to.
                hit.Mask = GetPolyAreaMask(query.GetAttachedNavMesh(), startRef);
                hit.Hit = blocked;
                return blocked;
            }
            finally
            {
                ArrayPool<long>.Shared.Return(polys);
            }
        }
    }

    /// <summary>Pass as <c>maxDistance</c> (or any non-positive value) to search out to the
    /// navmesh's own bounds diagonal, which is by definition the widest gap it can contain.</summary>
    public const float EdgeSearchDistanceFromBounds = 0f;

    /// <summary>Locate the closest navmesh border edge from a point, searching the whole mesh.</summary>
    public bool FindClosestEdge(Float3 sourcePosition, out NavMeshHit hit, NavMeshQueryFilter filter = default)
        => FindClosestEdge(sourcePosition, out hit, EdgeSearchDistanceFromBounds, filter);

    /// <summary>Locate the closest navmesh border edge from a point.</summary>
    /// <param name="sourcePosition">The point to search from.</param>
    /// <param name="hit">The closest border edge found.</param>
    /// <param name="maxDistance">How far to search. Cost grows with it and an edge beyond it is
    /// not found, so pass the widest gap that matters, or <see cref="EdgeSearchDistanceFromBounds"/>.</param>
    /// <param name="filter">Which areas and agent type the search uses.</param>
    public bool FindClosestEdge(Float3 sourcePosition, out NavMeshHit hit, float maxDistance, NavMeshQueryFilter filter = default)
    {
        hit = default;

        if (!TryRentQuery(out NavMeshQueryLease lease, filter.AgentTypeId))
            return false;

        using (lease)
        {
            // Negated compares so NaN takes the same path as a non-positive distance.
            if (!(maxDistance > 0f))
            {
                NavMeshData data = lease.Instance.NavMeshData;
                maxDistance = (float)Float3.Distance(data.BoundsMin, data.BoundsMax);
                // Degenerate bounds would ask Detour for a zero-radius search, which reports a wall
                // at zero distance rather than no wall.
                if (!(maxDistance > 0f)) return false;
            }

            DtNavMeshQuery query = lease.Query;
            NavMeshDetourFilter detour = DetourFilter(filter);
            query.FindNearestPoly(sourcePosition.ToRc(), DefaultQueryExtents.ToRc(), detour, out long startRef, out RcVec3f startPt, out _);
            if (startRef == 0)
                return false;

            DtStatus status = query.FindDistanceToWall(startRef, startPt, maxDistance, detour,
                out float distance, out RcVec3f hitPos, out RcVec3f hitNormal);
            // No wall in range still succeeds, with the normal left at zero.
            if (status.Failed() || (hitNormal.X == 0f && hitNormal.Z == 0f))
                return false;

            hit.Position = hitPos.ToFloat3();
            hit.Normal = hitNormal.ToFloat3();
            hit.Distance = distance;
            hit.Mask = GetPolyAreaMask(query.GetAttachedNavMesh(), startRef);
            hit.Hit = true;
            return true;
        }
    }

    /// <summary>Triangulate the current navmesh for debug drawing or user tooling. Returns an
    /// empty triangulation when no navmesh is registered for the agent type — to visualize a
    /// baked asset that isn't registered, use <see cref="NavMeshData.CalculateTriangulation"/>.</summary>
    public NavMeshTriangulation CalculateTriangulation(NavMeshAgentTypeId agentTypeId = default)
    {
        NavMeshInstance? instance = GetInstance(agentTypeId);
        return instance != null ? CalculateTriangulation(instance) : NavMeshTriangulation.Empty;
    }

    /// <summary>Triangulate one registered navmesh. Empty once it has been unregistered.</summary>
    public NavMeshTriangulation CalculateTriangulation(NavMeshInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (!instance.TryEnterRead())
            return NavMeshTriangulation.Empty;

        try
        {
            return NavMeshTriangulation.FromNavMesh(instance.NativeNavMesh);
        }
        finally
        {
            instance.ExitRead();
        }
    }

    /// <summary>The area of a polygon as a single-area mask, or <see cref="NavMeshAreaMask.Nothing"/>
    /// for a reference that no longer resolves.</summary>
    internal static NavMeshAreaMask GetPolyAreaMask(DtNavMesh mesh, long polyRef)
    {
        if (mesh.GetTileAndPolyByRef(polyRef, out _, out DtPoly poly).Failed())
            return NavMeshAreaMask.Nothing;
        return NavMeshAreaMask.Only(NavMeshAreas.FromDetourArea(poly.GetArea()));
    }

    #endregion

    #region Update

    // Reused each frame for the tile-cache pump (instances can't be iterated under their own
    // write locks while holding the registration lock).
    private readonly List<NavMeshInstance> _cachePumpScratch = [];

    /// <summary>
    /// Advance the navigation world one frame: fires <see cref="PreUpdate"/>, steps every
    /// agent type's crowd, and pumps each TileCache's incremental update (obstacle carving
    /// processes a bounded slice of tile rebuilds per frame, amortizing carve cost off the
    /// critical path). Called by the scene's variable update.
    /// </summary>
    public void Update(float deltaTime) => Update(deltaTime, steer: true);

    // Crowds advance before component Updates, so gameplay code sees fresh agent state.
    public override void BeforeUpdate()
    {
        using FrameStatScope stats = NavigationModule.s_stat.Scope();
        Update(Time.DeltaTime, steer: Scene.IsPlaying);
    }

    /// <summary>Waits out in-flight queries.</summary>
    public override void Dispose() => Clear();

    /// <summary>As <see cref="Update(float)"/>, steering crowds only when <paramref name="steer"/>, since steering is gameplay.</summary>
    internal void Update(float deltaTime, bool steer)
    {
        if (steer)
        {
            PreUpdate?.Invoke(deltaTime);
            foreach (NavMeshCrowdEntry entry in _crowds.Values)
                entry.Crowd.Update(deltaTime, null);
        }

        // Links mark their tiles from LateUpdate, which runs after this, so what drains here is
        // the previous frame's edits — one frame of latency in exchange for a frame's worth of
        // them costing one pass. Immediately before the pump, so the tile work a rebuild queues
        // is drained this frame rather than waiting for the next.
        ReconcileBakedLinks();
        DrainLinkTiles();

        // Pumped outside play too: obstacles queue carves from OnEnable in the editor, and the
        // overlay shows a carve as a building is positioned. Only the live navmesh changes; the baked
        // asset never stores carves. Only flagged instances are pumped, so a navmesh nothing carves
        // costs nothing per frame.
        _cachePumpScratch.Clear();
        lock (_instancesLock)
        {
            foreach (NavMeshInstance instance in _instances)
                if (instance._cachePending)
                    _cachePumpScratch.Add(instance);
        }

        foreach (NavMeshInstance instance in _cachePumpScratch)
        {
            if (!instance.TryEnterWrite()) continue;

            bool upToDate;
            try
            {
                upToDate = instance.TileCache.Update(MaxTileUpdatesPerFrame);
            }
            finally
            {
                instance.ExitWrite();
            }

            // Reaching here means work was queued, so report unconditionally — idle instances
            // never enter the scratch list. Changed must NOT be gated on convergence: a carve
            // small enough to finish inside one Update would otherwise get no notification at
            // all. Settled is the gated one, for listeners that want the finished mesh rather
            // than each step toward it. (Pooled queries survive the tile swap — same invariant
            // as MutateTileCache.)
            instance.InvalidateLinkIds();
            NavMeshChanged?.Invoke();
            if (upToDate)
            {
                instance._cachePending = false;
                NavMeshSettled?.Invoke();
            }
        }

        DrainDeferredTileSwaps();
    }

    // Tile swaps waiting for their instance's carve queue to drain. A swap cannot run against a
    // cache mid-carve (an obstacle's pending list names the tiles the swap would replace, and the
    // next Update then throws on the bumped salt), and draining inline costs milliseconds per tile
    // under the write lock — so the swap waits for the pump to reach a settled frame instead.
    private readonly Queue<(NavMeshInstance Instance, Action Apply, int Waits)> _deferredTileSwaps = new();

    // A cache is not guaranteed to settle at all: an obstacle that moves every frame re-queues a
    // remove and an add from every LateUpdate, so the pump can refill as fast as it drains. Waiting
    // on that forever would never apply the swap and would grow the queue with every rebuild, so
    // after this many passes the swap pays the inline drain instead. Sized past a normal carve,
    // which settles in a few frames at MaxTileUpdatesPerFrame.
    internal const int MaxTileSwapWaits = 8;

    // Set while a deferred swap runs. A swap requested from inside one (a NavMeshChanged handler) is
    // queued behind it rather than applied, since the older swaps still queued would revert it.
    private bool _applyingDeferredSwap;

    internal bool IsApplyingDeferredSwap => _applyingDeferredSwap;

    /// <summary>Run <paramref name="apply"/> on the first frame <paramref name="instance"/>'s tile
    /// cache is settled, or after <see cref="MaxTileSwapWaits"/> passes regardless. FIFO, and at
    /// most one per instance per frame since an apply queues carve work of its own. Main thread
    /// only.</summary>
    internal void DeferTileSwap(NavMeshInstance instance, Action apply) => _deferredTileSwaps.Enqueue((instance, apply, 0));

    /// <summary>
    /// Apply everything held for this instance, in issue order. A swap applied directly has to come
    /// last or an older held batch lands on top of it and silently reverts those tiles.
    /// </summary>
    internal void FlushDeferredTileSwaps(NavMeshInstance instance)
    {
        if (_applyingDeferredSwap) return; // already applying in order
        for (int waiting = _deferredTileSwaps.Count; waiting > 0; waiting--)
        {
            (NavMeshInstance queued, Action apply, int waits) = _deferredTileSwaps.Dequeue();
            if (!ReferenceEquals(queued, instance))
                _deferredTileSwaps.Enqueue((queued, apply, waits));
            else if (!queued.Retired)
                RunTileSwap(apply);
        }
    }

    /// <summary>
    /// Apply what the pump has settled. One rotation of the queue, so a swap that still cannot run
    /// goes to the back without overtaking anything that was already behind it, and an apply that
    /// re-flags its instance leaves the rest of that instance's swaps for later frames.
    /// </summary>
    private void DrainDeferredTileSwaps()
    {
        for (int waiting = _deferredTileSwaps.Count; waiting > 0; waiting--)
        {
            (NavMeshInstance instance, Action apply, int waits) = _deferredTileSwaps.Dequeue();
            if (instance.Retired) continue; // its navmesh is gone; the batch has nothing to land on

            if (instance._cachePending && waits < MaxTileSwapWaits)
                _deferredTileSwaps.Enqueue((instance, apply, waits + 1));
            else
                RunTileSwap(apply);
        }
    }

    private void RunTileSwap(Action apply)
    {
        _applyingDeferredSwap = true;
        try
        {
            apply();
        }
        catch (Exception ex)
        {
            // Without this a Detour throw from the swap surfaces from the scene's update as a
            // once-only error, far from the rebuild that queued it, and takes the rest of the
            // frame's swaps with it.
            Debug.LogException($"[Navigation] A deferred tile swap threw and was dropped", ex);
        }
        finally
        {
            _applyingDeferredSwap = false;
        }
    }

    #endregion
}
