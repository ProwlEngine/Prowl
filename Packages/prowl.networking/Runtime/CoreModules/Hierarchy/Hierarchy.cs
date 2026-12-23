using System;
using System.Collections.Generic;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public delegate void IdentityAction(NetworkIdentity identity);

    public delegate void ObserverAction(PlayerID player, NetworkIdentity identity);

    public delegate void SpawnedAction(PlayerID player, SceneID scene, NetworkID identity);

    public delegate bool ValidateSpawnAction(PlayerID player, SpawnPacket data);

    public delegate void SpawnDelegate(GameObject instance, bool isSceneObject);

    public class Hierarchy : IPromoteToServerModule, ITransferToNewServer
    {
        private bool _asServer;

        private readonly NetworkManager _manager;
        private readonly SceneID _sceneId;
        private readonly SceneSection _scene;
        private readonly ScenePlayersModule _scenePlayers;
        private readonly PlayersManager _playersManager;
        private readonly Visibility _visibility;

        private readonly HierarchyPool _scenePool;
        private readonly HierarchyPool _prefabsPool;

        private readonly List<NetworkIdentity> _spawnedIdentities = new();

        /// <summary>Identities spawned in this scene, in spawn order (entries can be null or destroyed).</summary>
        internal List<NetworkIdentity> spawnedIdentities => _spawnedIdentities;
        private readonly Dictionary<NetworkIdentity, int> _spawnedIdentityIndices = new(ReferenceIdentityComparer.instance);
        private int _spawnedIdentityHoles;
        const int MIN_SPAWNED_HOLES_TO_COMPACT = 32;
        private readonly Dictionary<NetworkID, NetworkIdentity> _spawnedIdentitiesMap = new();

        private ulong _nextId;

        private bool _areSceneObjectsReady;

        /// <summary>
        /// Invoked to validate the spawning of a client-side object before it is instantiated.
        /// This event allows implementing custom rules to determine whether the object spawn
        /// should proceed or be rejected.
        /// </summary>
        private readonly List<ValidateSpawnAction> _clientSpawnValidators = new();

        public event ValidateSpawnAction onClientSpawnValidate
        {
            add
            {
                if (value != null)
                    _clientSpawnValidators.Add(value);
            }
            remove
            {
                if (value == null)
                    return;

                for (int i = _clientSpawnValidators.Count - 1; i >= 0; i--)
                {
                    if (_clientSpawnValidators[i] != value)
                        continue;

                    _clientSpawnValidators.RemoveAt(i);
                    return;
                }
            }
        }

        /// <summary>
        /// Fired when a NetworkIdentity is added to the hierarchy early in its lifecycle,
        /// before the standard identity initialization or observer assignment processes occur.
        /// This event is typically leveraged to perform custom logic or setup on new identities
        /// before they are fully managed by the hierarchy.
        /// </summary>
        public event IdentityAction onEarlyIdentityAdded;

        /// <summary>
        /// Triggered when a new identity is added to the network hierarchy.
        /// This event is invoked after the identity has been initialized and is ready to participate
        /// in the network lifecycle, such as spawning, synchronization, or visibility evaluation.
        /// </summary>
        public event IdentityAction onIdentityAdded;

        /// <summary>
        /// Triggered when a network identity is removed from the hierarchy.
        /// This event provides an opportunity to handle cleanup or additional logic
        /// associated with the removal of a network identity from the system.
        /// </summary>
        public event IdentityAction onIdentityRemoved;

        /// <summary>
        /// Triggered whenever a new observer is added to a networked identity.
        /// This event allows for custom logic to be executed when an observer becomes associated
        /// with a specific networked object within the hierarchy.
        /// </summary>
        public event ObserverAction onObserverAdded;

        /// <summary>
        /// Triggered after an observer has been added to a networked entity during the late evaluation phase.
        /// This event allows for additional logic to be executed after the observer is linked to the entity,
        /// such as custom visibility or state synchronization actions.
        /// </summary>
        public event ObserverAction onLateObserverAdded;

        /// <summary>
        /// Triggered when an observer is removed from the system or process.
        /// This event can be used to handle any necessary cleanup or updates
        /// associated with the removal of the observer.
        /// </summary>
        public event ObserverAction onObserverRemoved;

        /// <summary>
        /// Triggered when a spawn packet is sent to a client. This event provides details about the player,
        /// the scene, and the spawned object's identifier, enabling the implementation of custom behavior
        /// upon the transmission of spawn data.
        /// </summary>
        public event SpawnedAction onSentSpawnPacket;

        /// <summary>
        /// Fired in PostNetworkMessages after observer-add state RPCs have been flushed but before
        /// FinishSpawnPacket ships. Modules with per-spawn data that piggybacks on observer adds
        /// (e.g. GlobalOwnershipModule's pending ownership changes) flush here so their packets
        /// arrive before the receiver fires OnSpawned.
        /// </summary>
        public event Action<SceneID> onPreFinishSpawn;

        private bool _isPlayerReady;

        public Hierarchy(NetworkManager manager, SceneID sceneId, SceneSection scene,
            ScenePlayersModule players, PlayersManager playersManager, bool asServer)
        {
            isReadyToSpawn = asServer;
            _manager = manager;
            _sceneId = sceneId;
            _scene = scene;
            _scenePlayers = players;
            _visibility = new Visibility(_manager);
            _asServer = asServer;
            _playersManager = playersManager;

            _scenePool = NetworkPoolManager.GetScenePool(scene, sceneId, manager);
            _scenePool.Warmup(manager.prefabResolver.GetScenePrefabs(sceneId));
            _prefabsPool = NetworkPoolManager.GetPool(manager);

            SetupSceneObjects(scene);
        }

        public void PromoteToServerModule()
        {
            _asServer = true;
            _nextId = default;
            _isDisposed = false;

            // catch up with the server's next id
            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (ReferenceEquals(identity, null))
                    continue;

                if (identity.id.HasValue && identity.id.Value.id.value >= _nextId)
                    _nextId = identity.id.Value.id.value + 1;

                identity.ClearObservers();
            }
        }

        public void PostPromoteToServerModule()
        {
            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (ReferenceEquals(identity, null))
                    continue;

                var clientId = identity.GetNetworkID(false);
                if (clientId.HasValue)
                    identity.SetID(clientId.Value);

                if (identity.IsSpawned(false))
                {
                    var owner = identity.owner;
                    if (owner.HasValue)
                    {
                        identity.TriggerOnOwnerChanged(owner.Value, null, false, false);
                    }
                    identity.TriggerDespawnEvent(false);
                    identity.SetIsSpawned(false, false);
                }
            }

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (ReferenceEquals(identity, null))
                    continue;

                var prevOwner = identity.internalOwnerServer;
                identity.SetIdentity(_manager, this, _sceneId, _asServer, false);
                identity.internalOwnerServer = prevOwner;
                identity.TriggerEarlySpawnEvent(true);

                if (prevOwner.HasValue)
                {
                    identity.TriggerOnOwnerChanged(null, prevOwner.Value, true, false);
                    identity.TriggerOnOwnerDisconnected(prevOwner.Value);
                }

                identity.TriggerSpawnEvent(true);
            }

            RebuildSpawnedHierarchyLinks();

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (ReferenceEquals(identity, null))
                    continue;

                identity.TriggerPromoteToServer();
            }
        }

        private void RebuildSpawnedHierarchyLinks()
        {
            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (identity.IsNotValid() || !identity.isSpawned)
                    continue;

                identity.parent = identity.GetNearestParent();
                identity.RecalculateNearestPath();
            }

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (identity.IsNotValid() || !identity.isSpawned)
                    continue;

                if (identity.GameObject.GetComponent<NetworkIdentity>() != identity)
                    continue;

                identity.RecalculateDirectChildren();
            }
        }

        readonly List<GameObjectPrototype> _defaultPrototypes = new List<GameObjectPrototype>();

        private void SetupSceneObjects(SceneSection scene)
        {
            if (_manager.TryGetModule<HierarchyFactory>(!_asServer, out var factory) &&
                factory.TryGetHierarchy(_sceneId, out var other))
            {
                if (other._areSceneObjectsReady)
                {
                    _areSceneObjectsReady = true;
                    return;
                }
            }

            if (_areSceneObjectsReady)
                return;

            _defaultPrototypes.Clear();

            var allSceneIdentities = ListPool<NetworkIdentity>.Instantiate();
            SceneObjectsModule.GetSceneIdentities(scene, allSceneIdentities);

            var roots = HashSetPool<NetworkIdentity>.Instantiate();

            var count = allSceneIdentities.Count;
            for (int i = 0; i < count; i++)
            {
                var identity = allSceneIdentities[i];
                if (identity.IsNotValid())
                    continue;

                var root = identity.GetRootIdentity();

                if (root.IsNotValid() || !roots.Add(root))
                    continue;

                if (root.skipSceneAutoSpawning)
                    continue;

                var children = ListPool<NetworkIdentity>.Instantiate();
                root.GetComponentsInChildren(true, children);

                // don't spawn scene objects that don't pass the filters
                for (int j = 0; j < children.Count; j++)
                {
                    if (children[j].skipSceneAutoSpawning)
                        children.RemoveAt(j--);
                }

                var cc = children.Count;
                if (cc == 0)
                {
                    ListPool<NetworkIdentity>.Destroy(children);
                    continue;
                }

                onPreSpawn?.Invoke(root.GameObject, true);

                var pid = -i - 2;

                for (int j = 0; j < cc; j++)
                {
                    var child = children[j];

                    if (child.isSetup)
                        continue;

                    var trs = child.Transform;
                    var first = trs.GameObject.GetComponent<NetworkIdentity>();

                    child.PreparePrefabInfo(pid, child == first ? j : first.componentIndex, true, true);

                    if (!_asServer)
                        child.ResetIdentity();
                }

                if (_asServer)
                {
                    SpawnSceneObject(children);
                }
                else
                {
                    for (var j = 0; j < cc; j++)
                        _scenePool.RegisterActiveScenePiece(children[j]);
                }

                _defaultPrototypes.Add(HierarchyPool.GetFullPrototype(root.Transform, null, true));
                ListPool<NetworkIdentity>.Destroy(children);
            }

            ListPool<NetworkIdentity>.Destroy(allSceneIdentities);
            HashSetPool<NetworkIdentity>.Destroy(roots);
            _areSceneObjectsReady = true;
        }

        public void Enable()
        {
            _enabled = true;
            SpawnProxy.onGameObjectCreated += OnGameObjectCreated;
            _visibility.visibilityChanged += OnVisibilityChanged;
            _visibility.visibilityCleared += OnVisibilityCleared;
            _visibility.observerChanged += OnObserverChanged;
            _scenePlayers.onPrePlayerLoadedScene += OnPlayerLoadedScene;
            _scenePlayers.onPlayerUnloadedScene += OnPlayerUnloadedScene;
            _playersManager.onNetworkIDReceived += OnNetworkIDReceived;
            if (_asServer)
            {
                _playersManager.onBeforeReliableOrderedSend += FlushDeferredSpawns;
                _manager.onBeforeServerRpc += FlushDeferredSpawns;
            }

            Init();

            _playersManager.Subscribe<SpawnPacketBatch>(OnSpawnPacketBatch);
            _playersManager.Subscribe<SpawnPacket>(OnSpawnPacket);
            _playersManager.Subscribe<DespawnPacket>(OnDespawnPacket);
            _playersManager.Subscribe<FinishSpawnPacket>(OnFinishSpawnPacket);
            _playersManager.Subscribe<FinishSpawnPacketBatch>(OnFinishSpawnPacketBatch);
            _playersManager.Subscribe<AsyncSpawnReadyPacket>(OnAsyncSpawnReadyPacket);
            _playersManager.Subscribe<SceneSpawnReconcilePacket>(OnSceneSpawnReconcilePacket);
            _playersManager.Subscribe<ChangeParentPacket>(OnParentChangedPacket);
        }

        private void Init()
        {
            if (_playersManager.lastNid.HasValue)
                OnNetworkIDReceived(_playersManager.lastNid.Value);
            if (_playersManager.localPlayerId.HasValue)
                OnPlayerReceivedID(_playersManager.localPlayerId.Value);
            else _playersManager.onLocalPlayerReceivedID += OnPlayerReceivedID;
        }

        public void Disable()
        {
            _enabled = false;
            if (_asServer)
            {
                _playersManager.onBeforeReliableOrderedSend -= FlushDeferredSpawns;
                _manager.onBeforeServerRpc -= FlushDeferredSpawns;
            }
            _pendingUnauthorizedParentReverts.Clear();
            ClearAsyncSpawnState();
            _pendingLocalDespawnEchoes.Dispose();
            SpawnProxy.onGameObjectCreated -= OnGameObjectCreated;
            _visibility.visibilityChanged -= OnVisibilityChanged;
            _visibility.visibilityCleared -= OnVisibilityCleared;
            _visibility.observerChanged -= OnObserverChanged;
            _scenePlayers.onPrePlayerLoadedScene -= OnPlayerLoadedScene;
            _scenePlayers.onPlayerUnloadedScene -= OnPlayerUnloadedScene;
            _playersManager.onLocalPlayerReceivedID -= OnPlayerReceivedID;
            _playersManager.onNetworkIDReceived -= OnNetworkIDReceived;

            _playersManager.Unsubscribe<SpawnPacketBatch>(OnSpawnPacketBatch);
            _playersManager.Unsubscribe<SpawnPacket>(OnSpawnPacket);
            _playersManager.Unsubscribe<DespawnPacket>(OnDespawnPacket);
            _playersManager.Unsubscribe<FinishSpawnPacket>(OnFinishSpawnPacket);
            _playersManager.Unsubscribe<FinishSpawnPacketBatch>(OnFinishSpawnPacketBatch);
            _playersManager.Unsubscribe<AsyncSpawnReadyPacket>(OnAsyncSpawnReadyPacket);
            _playersManager.Unsubscribe<SceneSpawnReconcilePacket>(OnSceneSpawnReconcilePacket);
            _playersManager.Unsubscribe<ChangeParentPacket>(OnParentChangedPacket);

            if (!_manager.isTranferingToNewServer && (_asServer || !_manager.TryGetModule<HierarchyFactory>(true, out var factory) || !factory.TryGetHierarchy(_sceneId, out _)))
                NetworkPoolManager.RemovePool(_sceneId);
        }

        private void OnSceneSpawnReconcilePacket(PlayerID player, SceneSpawnReconcilePacket data, bool asServer)
        {
            if (data.sceneId != _sceneId)
                return;

            if (_asServer)
                return;

            _scenePool.ReconcileActiveScenePieces();
        }

        public void TransferToNewServer()
        {
            ClearAsyncSpawnState();
            _pendingLocalDespawnEchoes.Dispose();
            isReadyToSpawn = false;
            _nextId = default;
            _isPlayerReady = false;

            var hash = HashSetPool<NetworkIdentity>.Instantiate();

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var nid = _spawnedIdentities[i];
                if (nid.IsNotValid())
                    continue;

                var root = nid.GetRootIdentity();

                if (root.IsNotValid())
                    continue;

                hash.Add(root);
            }

            foreach (var r in hash)
            {
                if (r.IsNotValid()) continue;
                Despawn(r.GameObject, true, true);
            }

            HashSetPool<NetworkIdentity>.Destroy(hash);

            Init();
        }

        private void OnSpawnPacketBatch(PlayerID player, SpawnPacketBatch data, bool asServer)
        {
            if (data.sceneId != _sceneId)
                return;

            int count = data.spawnPackets.Count;
            for (var i = 0; i < count; ++i)
                HandleSpawn(player, data.spawnPackets[i], false);

            count = data.despawnPackets.Count;
            for (var i = 0; i < count; ++i)
                OnDespawnPacket(player, data.despawnPackets[i], asServer);

            FlushSpawnPackets();
            data.Dispose();
        }

        bool _isDisposed;
        bool _enabled;

        public bool Cleanup()
        {
            _pendingLocalDespawnEchoes.Dispose();

            var rules = _manager.networkRules;
            bool cleanupSpawned = rules.IsNotValid() || rules.ShouldCleanupSpawnedObjectsOnDisconnect();

            if (_isDisposed)
                return true;

            _isDisposed = true;
            ClearAsyncSpawnState();

            if (Application.IsQuitting)
            {
                return true;
            }

            var hash = HashSetPool<NetworkIdentity>.Instantiate();

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var nid = _spawnedIdentities[i];
                if (ReferenceEquals(nid, null))
                    continue;

                var root = nid.GetRootIdentity();

                if (root.IsNotValid() || (!cleanupSpawned && !root.isSceneObject))
                    continue;

                hash.Add(root);
            }

            foreach (var r in hash)
            {
                if (r.IsNotValid()) continue;
                Despawn(r.GameObject, true, true);
            }

            if (!_manager.isTranferingToNewServer)
            {
                for (var i = 0; i < _defaultPrototypes.Count; i++)
                {
                    var defaultPrototype = _defaultPrototypes[i];
                    CreatePrototype(defaultPrototype, null);
                    defaultPrototype.Dispose();
                }
                _defaultPrototypes.Clear();
            }

            HashSetPool<NetworkIdentity>.Destroy(hash);
            return true;
        }

        /// <summary>
        /// Indicates whether the system is ready to spawn networked objects.
        /// This flag is typically set when the necessary conditions for spawning
        /// objects, such as proper initialization and synchronization, have been met.
        /// </summary>
        public bool isReadyToSpawn { get; private set; }

        private void OnNetworkIDReceived(NetworkID nid)
        {
            if (nid.id >= _nextId)
                _nextId = nid.id.value + 1;

            isReadyToSpawn = true;
        }

        private void OnPlayerReceivedID(PlayerID player)
        {
            _isPlayerReady = true;

            if (_asServer || !_manager.isServer)
                return;

            if (!_manager.TryGetModule<HierarchyFactory>(true, out var factory) ||
                !factory.TryGetHierarchy(_sceneId, out var serverHierarchy))
                return;

            if (!serverHierarchy._scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                return;

            serverHierarchy.CatchupClient(player);
        }

        private void OnParentChangedPacket(PlayerID player, ChangeParentPacket data, bool asserver)
        {
            // when in host mode, let the server handle the spawning on their module
            if (!_asServer && _manager.isServer)
                return;

            if (data.sceneId != _sceneId)
                return;

            if (!TryGetIdentity(data.childId, out var identity))
                return;

            if (_asServer && !identity.HasChangeParentAuthority(player, !_asServer))
            {
                Debug.LogError($"Change parent failed for '{identity.GameObject.Name}' due to lack of permissions.");
                return;
            }

            NetworkIdentity parent = null;

            if (data.newParentId.HasValue && !TryGetIdentity(data.newParentId.Value, out parent))
            {
                Debug.LogError($"Change parent failed for '{identity.GameObject.Name}'. Parent `{data.newParentId.Value}` not found.");
                return;
            }

            if (parent.IsValid() && parent.Transform.IsChildOf(identity.Transform))
            {
                Debug.LogError($"Change parent failed for '{identity.GameObject.Name}'. Parent `{data.newParentId.Value}` is the object itself or one of its children.");
                return;
            }

            ApplyParentChange(identity, parent, data.path, true, data.worldPositionStays);

            if (_asServer)
            {
                // forward parent change to other observers
                var observers = DisposableList<PlayerID>.Create(identity.observers);
                observers.Remove(player);
                if (_playersManager.localPlayerId.HasValue)
                    observers.Remove(_playersManager.localPlayerId.Value);
                _playersManager.Send(observers, data);
            }
        }

        static NetworkIdentity ClosestParent(Transform trs)
        {
            if (trs.IsNotValid())
                return null;

            var parent = trs;
            while (parent.IsValid())
            {
                if (parent.GameObject.TryGetComponent<NetworkIdentity>(out var nid) && nid.isSpawned)
                    return nid;

                parent = parent.Parent;
            }

            return null;
        }

        void ApplyParentChange(NetworkIdentity identity, NetworkIdentity parent, int[] path, bool refreshVisibility, bool worldPositionStays = true, bool applyToTransform = true)
        {
            var idTrs = identity.Transform;
            var oldParent = identity.parent;

            var tmpList = ListPool<NetworkIdentity>.Instantiate();
            identity.GetComponents(tmpList);

            var first = tmpList[0];

            for (var i = 0; i < tmpList.Count; i++)
            {
                var child = tmpList[i];
                child.parent = parent;
                child.invertedPathToNearestParentArray = path;
            }

            ListPool<NetworkIdentity>.Destroy(tmpList);

            if (applyToTransform)
            {
                var nt = identity.GetComponent<NetworkTransform>();
                if (nt.IsValid()) nt.StartIgnoringParentChanges();

                var nrb = identity.GetComponent<NetworkRigidbodyBase>();
                if (nrb.IsValid()) nrb.StartIgnoringParentChanges();

                if (parent.IsValid())
                    HierarchyPool.WalkThePath(parent.Transform, idTrs, path, worldPositionStays);
                else
                    idTrs.SetParent(null, worldPositionStays);

                if (nt.IsValid()) nt.StopIgnoringParentChanges();
                if (nrb.IsValid()) nrb.StopIgnoringParentChanges();
            }

            if (parent.IsValid())
                parent.AddDirectChild(first);

            if (oldParent.IsValid() && parent != oldParent)
                oldParent.RemoveDirectChild(first);

            if (refreshVisibility && _asServer && _scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
            {
                for (var i = 0; i < players.Count; i++)
                {
                    var player = players[i];
                    _visibility.RefreshVisibilityForGameObject(player, first, parent);
                }

                FlushSpawnPackets();
            }
        }

        private readonly HashSet<NetworkIdentity> _pendingUnauthorizedParentReverts = new();

        private void OnUnauthorizedLocalParentChange(NetworkIdentity identity)
        {
            if (!_pendingUnauthorizedParentReverts.Add(identity))
                return;

            var rules = identity.networkRules;
            var localPlayer = _playersManager.localPlayerId;
            bool isOwner = identity.owner.HasValue && identity.owner == localPlayer;

            Debug.LogError($"Parent change of '{identity.GameObject.Name}' was ignored and will be reverted: " +
                $"local player {localPlayer}{(isOwner ? " (owner)" : " (not the owner)")} lacks change-parent authority " +
                $"under rules '{(rules.IsValid() && !string.IsNullOrEmpty(rules.Name) ? rules.Name : "<unnamed>")}'.\n" +
                "Reparent from the server, use NetworkRules whose 'changeParentAuth' includes this peer, " +
                "or call StartIgnoringParentChanges() on the NetworkTransform for intentional local-only parenting.");
        }

        private void RevertUnauthorizedParentChanges()
        {
            if (_pendingUnauthorizedParentReverts.Count == 0)
                return;

            var toRevert = ListPool<NetworkIdentity>.Instantiate();
            toRevert.AddRange(_pendingUnauthorizedParentReverts);
            _pendingUnauthorizedParentReverts.Clear();

            for (var i = 0; i < toRevert.Count; i++)
            {
                var identity = toRevert[i];
                if (identity.IsNotValid() || !identity.isSpawned)
                    continue;

                ApplyParentChange(identity, identity.parent, identity.invertedPathToNearestParentArray, false);
            }

            ListPool<NetworkIdentity>.Destroy(toRevert);
        }

        public void OnParentChanged(NetworkIdentity identity, Transform parent, bool worldPositionStays = true)
        {
            if (!_asServer)
            {
                if (!_playersManager.localPlayerId.HasValue)
                    return;

                bool hasAuthority = identity.HasChangeParentAuthority(_playersManager.localPlayerId.Value, _asServer);

                if (!hasAuthority)
                {
                    OnUnauthorizedLocalParentChange(identity);
                    return;
                }
            }

            if (parent.IsValid() && parent.GameObject.Section != _scene)
            {
                Debug.LogError($"Change parent failed for '{identity.GameObject.Name}'.\n" +
                                    $"Moving networked objects to a different scene is not supported.\n" +
                                    $"Original scene: `{parent.GameObject.Section.Name}`, new parent's scene: `{_scene.Name}`\n" +
                                    $"Try moving the player spawner to it's own game object in the scene or toggle off `Move To Persistent` on the `NetworkManager`.");
                return;
            }

            var closestNid = ClosestParent(parent);
            var oldParent = identity.parent;

            var tmpList = ListPool<NetworkIdentity>.Instantiate();
            identity.GetComponents(tmpList);

            var first = tmpList[0];
            first.parent = closestNid;
            first.RecalculateNearestPath();

            for (var i = 1; i < tmpList.Count; i++)
            {
                var child = tmpList[i];
                child.parent = closestNid;
                child.invertedPathToNearestParentArray = first.invertedPathToNearestParentArray;
            }

            ListPool<NetworkIdentity>.Destroy(tmpList);

            if (closestNid.IsValid())
                closestNid.AddDirectChild(first);

            if (oldParent.IsValid() && oldParent != closestNid)
                oldParent.RemoveDirectChild(first);

            if (_asServer && _scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
            {
                for (var i = 0; i < players.Count; i++)
                {
                    var player = players[i];
                    _visibility.RefreshVisibilityForGameObject(player, first, closestNid);
                }

                _manager.FlushBatchedRPCs();
                FlushSpawnPackets();
            }

            if (identity.id.HasValue)
            {
                var packet = new ChangeParentPacket
                {
                    sceneId = _sceneId,
                    childId = identity.id.Value,
                    newParentId = closestNid.IsValid() ? closestNid.id : null,
                    path = identity.invertedPathToNearestParentArray,
                    worldPositionStays = worldPositionStays
                };

                _manager.FlushBatchedRPCs();
                if (_asServer)
                    _playersManager.Send(identity.observers, packet);
                else _playersManager.SendToServer(packet);
            }
        }

        private readonly Dictionary<SpawnID, DisposableList<NetworkIdentity>> _pendingSpawns = new();
        private readonly HashSet<SpawnID> _asyncPendingSpawns = new();
        private readonly List<(SpawnID packetIdx, PlayerID player, bool asServer)> _pendingFinishSpawns = new();
        private readonly List<(PlayerID player, DespawnPacket packet, bool asServer)> _pendingDespawns = new();
        private DisposableList<NetworkID> _pendingLocalDespawnEchoes;
        private readonly HashSet<SpawnID> _cancelledPendingSpawns = new();
        private readonly Dictionary<SpawnID, PendingAsyncObserverSpawn> _pendingAsyncObservers = new();
        private readonly Dictionary<SpawnID, PendingAsyncObserverSpawn> _readyAsyncObservers = new();
        private readonly HashSet<(PlayerID player, NetworkID root)> _failedAsyncObserverRoots = new();
        private NetworkID _failedAsyncObserverRootFilter;
        private Predicate<(PlayerID player, NetworkID root)> _failedAsyncObserverRootPredicate;
        private readonly HashSet<SpawnID> _relayAsyncSpawns = new();
        private readonly HashSet<NetworkID> _failedAsyncSpawnRoots = new();
        private int _asyncVisibilityDepth;
        private int _asyncObserverPromotionDepth;
        // One-way: later catch-up packets must retain bypass checks after async/unpooled provenance appears.
        private bool _hasConfiguredPoolBypass;

        private bool HasActiveAsyncObserverState =>
            _asyncObserverPromotionDepth > 0 ||
            _pendingAsyncObservers.Count > 0 ||
            _readyAsyncObservers.Count > 0 ||
            _failedAsyncObserverRoots.Count > 0;

        private sealed class PendingAsyncObserverSpawn
        {
            public readonly PlayerID player;
            public readonly List<NetworkIdentity> identities;
            public readonly float createdAt;
            public bool sent;

            public PendingAsyncObserverSpawn(PlayerID player, List<NetworkIdentity> identities)
            {
                this.player = player;
                this.identities = identities;
                createdAt = Time.UnscaledTotalTime;
            }
        }

        internal static float asyncSpawnReadyTimeoutSeconds = 60f;

        internal static float debugHoldAsyncSpawnReadySeconds;

        private readonly List<(float dueTime, AsyncSpawnReadyPacket packet)> _heldAsyncSpawnReadies = new();

        private readonly List<(PlayerID player, NetworkIdentity root)> _collateralCancelRetries = new();
        private readonly List<(PlayerID player, NetworkIdentity root)> _collateralCancelRetriesArmed = new();

        private void RetryCollateralCancelledSpawns()
        {
            if (!_asServer)
                return;

            for (var i = 0; i < _collateralCancelRetriesArmed.Count; i++)
            {
                var (player, root) = _collateralCancelRetriesArmed[i];
                if (root.IsNotValid() || !root.isSpawned)
                    continue;

                EvaluateVisibility(player, root.Transform);
            }
            _collateralCancelRetriesArmed.Clear();

            if (_collateralCancelRetries.Count > 0)
            {
                _collateralCancelRetriesArmed.AddRange(_collateralCancelRetries);
                _collateralCancelRetries.Clear();
            }
        }


        private void ClearAsyncSpawnState()
        {
            foreach (var pending in _pendingAsyncObservers.Values)
            {
                for (var i = 0; i < pending.identities.Count; i++)
                {
                    var identity = pending.identities[i];
                    if (identity.IsValid())
                        identity.TryRemovePendingObserver(pending.player);
                }
            }
            _pendingAsyncObservers.Clear();

            foreach (var pair in _readyAsyncObservers)
            {
                var ready = pair.Value;
                _toCompleteNextFrame.Remove(pair.Key);
                for (var i = 0; i < ready.identities.Count; i++)
                {
                    var identity = ready.identities[i];
                    if (identity.IsValid())
                        identity.TryRemoveObserver(ready.player);
                }
            }
            _readyAsyncObservers.Clear();

            foreach (var failed in _failedAsyncObserverRoots)
            {
                if (!TryGetIdentity(failed.root, out var root) || root.IsNotValid())
                    continue;

                var identities = ListPool<NetworkIdentity>.Instantiate();
                GetComponentsInChildren(root.GameObject, identities);
                for (var i = 0; i < identities.Count; i++)
                {
                    var identity = identities[i];
                    if (identity.IsValid())
                        identity.TryRemovePendingObserver(failed.player);
                }
                ListPool<NetworkIdentity>.Destroy(identities);
            }
            _failedAsyncObserverRoots.Clear();
            _relayAsyncSpawns.Clear();
            _failedAsyncSpawnRoots.Clear();
            _cancelledPendingSpawns.Clear();
            _asyncPendingSpawns.Clear();
            _heldAsyncSpawnReadies.Clear();
            _collateralCancelRetries.Clear();
            _collateralCancelRetriesArmed.Clear();
            _asyncVisibilityDepth = 0;

        }

        private void OnFinishSpawnPacketBatch(PlayerID player, FinishSpawnPacketBatch data, bool asServer)
        {
            using (data)
            {
                if (data.sceneId != _sceneId || data.packetIds.isDisposed)
                    return;

                for (int i = 0; i < data.packetIds.Count; i++)
                {
                    OnFinishSpawnPacket(player, new FinishSpawnPacket
                    {
                        sceneId = data.sceneId,
                        packetIdx = data.packetIds[i]
                    }, asServer);
                }
            }
        }

        private void OnFinishSpawnPacket(PlayerID player, FinishSpawnPacket data, bool asServer)
        {
            if (data.sceneId != _sceneId)
                return;

            data.packetIdx = RestoreTarget(data.packetIdx, player);

            if (_cancelledPendingSpawns.Count > 0 && _cancelledPendingSpawns.Remove(data.packetIdx))
                return;

            if (_pendingSpawns.Remove(data.packetIdx, out var list))
            {
                if (_asyncPendingSpawns.Count > 0)
                    _asyncPendingSpawns.Remove(data.packetIdx);
                using (list)
                {
                    int count = list.Count;

                    switch (count)
                    {
                        case > 0 when list[0].IsNotValid() || !list[0].isSpawned:
                            if (_relayAsyncSpawns.Count > 0)
                                _relayAsyncSpawns.Remove(data.packetIdx);
                            return;
                        case > 0 when list[0].IsValid() && _asServer:
                        {
                            var spawner = data.packetIdx.scope;
                            for (var i = 0; i < count; i++)
                            {
                                var nid = list[i];
                                if (nid.IsNotValid() || !nid.isSpawned) continue;
                                if (!nid.IsObserver(spawner)) continue;
                                onObserverAdded?.Invoke(spawner, nid);
                                nid.TriggerOnPreObserverAdded(spawner, true);
                                _triggerLateObserverAdded.Add(new PlayerNid { player = spawner, nid = nid, isSpawner = true });
                            }

                            var lastNid = list[count - 1];
                            if (lastNid.IsValid() && lastNid.id.HasValue)
                                _playersManager.RegisterClientLastId(spawner, lastNid.id.Value);

                            bool relayAsync = _relayAsyncSpawns.Count > 0 &&
                                              _relayAsyncSpawns.Remove(data.packetIdx);
                            RefreshVisibilityAfterRemoteSpawn(list[0], relayAsync);

                            DrainObserverEventsFor(list);
                            break;
                        }
                    }

                    bool isHost = IsServerHost();

                    // trigger spawn event
                    for (var i = 0; i < count; i++)
                    {
                        var nid = list[i];
                        if (nid.IsNotValid() || !nid.isSpawned) continue;

                        nid.TriggerSpawnEvent(_asServer);
                        if (_asServer && isHost)
                            nid.TriggerSpawnEvent(false);
                        onIdentityAdded?.Invoke(nid);
                    }
                }
            }
            else
            {
                _pendingFinishSpawns.Add((data.packetIdx, player, asServer));
            }
        }

        private void DrainObserverEventsFor(DisposableList<NetworkIdentity> list)
        {
            for (int i = 0; i < _triggerLateObserverAdded.Count; i++)
            {
                var entry = _triggerLateObserverAdded[i];
                if (!ListContainsNid(list, entry.nid)) continue;
                if (entry.nid.IsNotValid() || !entry.nid.isSpawned) continue;
                entry.nid.TriggerOnObserverAdded(entry.player, entry.isSpawner);
                onLateObserverAdded?.Invoke(entry.player, entry.nid);
            }
            for (int i = _triggerLateObserverAdded.Count - 1; i >= 0; i--)
            {
                if (ListContainsNid(list, _triggerLateObserverAdded[i].nid))
                    _triggerLateObserverAdded.RemoveAt(i);
            }
        }

        private static bool ListContainsNid(DisposableList<NetworkIdentity> list, NetworkIdentity target)
        {
            for (int i = 0; i < list.Count; i++)
                if (list[i] == target) return true;
            return false;
        }

        private void RefreshVisibilityAfterRemoteSpawn(NetworkIdentity root, bool relayAsync)
        {
            if (root.IsNotValid())
                return;

            if (relayAsync)
                ++_asyncVisibilityDepth;

            try
            {
                if (_scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
                {
                    for (var i = 0; i < players.Count; i++)
                        _visibility.RefreshVisibilityForGameObject(players[i], root);
                }
            }
            finally
            {
                if (relayAsync)
                    --_asyncVisibilityDepth;
            }

            FlushSpawnPackets();
        }

        private void ProcessBufferedFinishSpawnsFor(SpawnID packetIdx)
        {
            for (int i = _pendingFinishSpawns.Count - 1; i >= 0; i--)
            {
                var (idx, spawner, _) = _pendingFinishSpawns[i];
                if (!idx.Equals(packetIdx))
                    continue;

                _pendingFinishSpawns.RemoveAt(i);

                if (!_pendingSpawns.Remove(packetIdx, out var list))
                    return;

                if (_asyncPendingSpawns.Count > 0)
                    _asyncPendingSpawns.Remove(packetIdx);

                bool disposeList = true;
                try
                {
                    int count = list.Count;
                    // root destroyed before finishing: drop & dispose, never re-add (re-adding leaks the pooled list)
                    if (count > 0 && list[0].IsNotValid())
                        return;
                    if (count > 0 && !list[0].isSpawned)
                    {
                        _pendingSpawns.Add(packetIdx, list);
                        disposeList = false;
                        return;
                    }

                    if (count > 0 && list[0].IsValid() && _asServer)
                    {
                        for (int j = 0; j < count; j++)
                        {
                            var nid = list[j];
                            if (nid.IsNotValid() || !nid.isSpawned) continue;
                            if (!nid.IsObserver(spawner)) continue;
                            onObserverAdded?.Invoke(spawner, nid);
                            nid.TriggerOnPreObserverAdded(spawner, true);
                            _triggerLateObserverAdded.Add(new PlayerNid { player = spawner, nid = nid, isSpawner = true });
                        }

                        var lastNid = list[count - 1];
                        if (lastNid.IsValid() && lastNid.id.HasValue)
                            _playersManager.RegisterClientLastId(spawner, lastNid.id.Value);

                        bool relayAsync = _relayAsyncSpawns.Count > 0 &&
                                          _relayAsyncSpawns.Remove(packetIdx);
                        RefreshVisibilityAfterRemoteSpawn(list[0], relayAsync);

                        DrainObserverEventsFor(list);
                    }

                    bool isHost = IsServerHost();
                    for (int j = 0; j < count; j++)
                    {
                        var nid = list[j];
                        if (nid.IsNotValid() || !nid.isSpawned) continue;
                        nid.TriggerSpawnEvent(_asServer);
                        if (_asServer && isHost)
                            nid.TriggerSpawnEvent(false);
                        onIdentityAdded?.Invoke(nid);
                    }
                }
                finally
                {
                    if (disposeList && !list.isDisposed)
                        list.Dispose();
                }
                return;
            }
        }

        private void ProcessBufferedDespawnsFor(GameObjectPrototype prototype)
        {
            List<DespawnPacket> matched = null;

            for (int i = _pendingDespawns.Count - 1; i >= 0; i--)
            {
                var (_, packet, _) = _pendingDespawns[i];

                for (int j = 0; j < prototype.framework.Count; j++)
                {
                    if (prototype.framework[j].id != packet.parentId)
                        continue;

                    _pendingDespawns.RemoveAt(i);
                    matched ??= new List<DespawnPacket>();
                    matched.Add(packet);
                    break;
                }
            }

            if (matched == null)
                return;

            for (int i = matched.Count - 1; i >= 0; i--)
            {
                var packet = matched[i];

                if (!TryGetIdentity(packet.parentId, out var nid) || nid.IsNotValid())
                    continue;

                try
                {
                    CancelPendingAsyncSpawnRoot(nid);
                    Despawn(nid.GameObject, true, true, packet.destroyAsync, SpawnProxy.DEFAULT_DESTROY_ASYNC_MS);
                }
                catch (Exception e)
                {
                    Debug.LogError($"ProcessBufferedDespawnsFor: exception despawning {nid.GameObject.Name}: {e.Message}\n{e.StackTrace}");
                }
            }
        }

        private bool RemoveBufferedDespawnsFor(NetworkID rootId)
        {
            bool removed = false;
            for (var i = _pendingDespawns.Count - 1; i >= 0; i--)
            {
                if (_pendingDespawns[i].packet.parentId != rootId)
                    continue;

                _pendingDespawns.RemoveAt(i);
                removed = true;
            }
            return removed;
        }

        private void OnPlayerUnloadedScene(PlayerID player, SceneID scene, bool asserver)
        {
            if (!asserver)
                return;

            if (scene != _sceneId)
                return;

            var roots = HashSetPool<NetworkIdentity>.Instantiate();
            var count = _spawnedIdentities.Count;

            for (var i = 0; i < count; i++)
            {
                var id = _spawnedIdentities[i];

                if (id.IsNotValid()) continue;

                var root = id.GetRootIdentity();

                if (root.IsNotValid() || !roots.Add(root))
                    continue;

                _visibility.ClearVisibilityForGameObject(root, player);
            }
            FlushSpawnPackets();
            HashSetPool<NetworkIdentity>.Destroy(roots);
        }

        private void OnSpawnPacket(PlayerID player, SpawnPacket data, bool asServer)
        {
            HandleSpawn(player, data, true);
        }

        private void HandleSpawn(PlayerID player, SpawnPacket data, bool flushData)
        {
            if (_asServer)
                data.packetIdx.scope = player;

            if (data.sceneId != _sceneId)
                return;

            switch (_asServer)
            {
                case true when !_manager.networkRules.HasSpawnAuthority(_manager, false):
                    Debug.LogError($"Spawn failed from client due to lack of permissions.");
                    RollbackSpawnOnClient(player, data);
                    return;
                // when in host mode, let the server handle the spawning on their module
                case false when _manager.isServer:
                    return;
            }

            ReplacePartialLocalHierarchy(data.prototype);

            if (data.prototype.framework.Count > 0)
            {
                for (var i = 0; i < data.prototype.framework.Count; i++)
                {
                    var piece = data.prototype.framework[i];
                    if (TryGetIdentity(piece.id, out var existing))
                    {
                        Debug.LogError($"Spawn failed for player `{player}`. Identity with id `{piece.id}` already exists: `{existing.GameObject.Name}`");
                        RejectAsyncSpawn(data);
                        return;
                    }
                }
            }

            if (_asServer && _clientSpawnValidators.Count > 0)
            {
                for (var i = 0; i < _clientSpawnValidators.Count; i++)
                {
                    var validator = _clientSpawnValidators[i];
                    if (!validator(player, data))
                    {
                        var declaring = validator.Method.DeclaringType;
                        var methodName = validator.Method.Name;
                        if (data.prototype.framework.Count > 0 &&
                            _manager.prefabResolver.TryGetPrefabData(data.prototype.framework[0].pid.prefabId,
                                out var pdata) &&
                            pdata.prefab.IsValid())
                        {
                            Debug.LogWarning($"Spawn validation of `{pdata.prefab.Name}` failed for player `{player}` by `{declaring?.Name}.{methodName}`");
                        }
                        else
                            Debug.LogWarning($"Spawn validation failed for player `{player}` by `{declaring?.Name}.{methodName}`");

                        RollbackSpawnOnClient(player, data);
                        return;
                    }
                }
            }

            if (data.prototype.framework.Count > 0)
            {
                var rootPrefabId = data.prototype.framework[0].pid.prefabId;
                if (_manager.prefabResolver.NeedsLoad(rootPrefabId))
                {
                    if (data.isAsync)
                    {
                        Debug.LogError($"InstantiateAsync spawn {data.packetIdx} was rejected because prefab {rootPrefabId} is not loaded on this peer. Preload it before instantiating so reliable ordered traffic can be applied immediately.");
                        RejectAsyncSpawn(data);
                        return;
                    }

                    ProcessSpawnWhenLoadedAsync(data, flushData, rootPrefabId);
                    return;
                }
            }

            CompleteReceivedSpawn(data, flushData);
        }

        private void ReplacePartialLocalHierarchy(GameObjectPrototype prototype)
        {
            if (_asServer || prototype.framework.Count <= 1)
                return;

            var rootId = prototype.framework[0].id;
            if (!TryGetIdentity(rootId, out var existingRoot))
                return;

            var existingPieces = 0;
            for (var i = 0; i < prototype.framework.Count; i++)
            {
                if (TryGetIdentity(prototype.framework[i].id, out _))
                    existingPieces++;
            }

            if (existingPieces >= prototype.framework.Count)
                return;

            Despawn(existingRoot.GameObject, true, true);
        }

        private async void ProcessSpawnWhenLoadedAsync(SpawnPacket data, bool flushData, PrefabID rootPrefabId)
        {
            try
            {
                var prototypeCopy = data.prototype.Clone();
                var customDataCopy = data.customData.Duplicate();
                var packetIdx = data.packetIdx;
                var sceneId = data.sceneId;
                var bypassPool = data.bypassPool;
                var isAsync = data.isAsync;

                try
                {
                    var loaded = await _manager.prefabResolver.LoadPrefabAsync(rootPrefabId);
                    if (loaded.prefab.IsNotValid())
                    {
                        Debug.LogError($"ProcessSpawnWhenLoadedAsync: failed to load prefab {rootPrefabId}.");
                        RejectDeferredAsyncSpawn(packetIdx, sceneId, isAsync, prototypeCopy);
                        prototypeCopy.Dispose();
                        customDataCopy.Dispose();
                        return;
                    }

                    if (_isDisposed || !_enabled)
                    {
                        prototypeCopy.Dispose();
                        customDataCopy.Dispose();
                        return;
                    }

                    var spawnData = new SpawnPacket
                    {
                        sceneId = sceneId,
                        packetIdx = packetIdx,
                        bypassPool = bypassPool,
                        isAsync = isAsync,
                        prototype = prototypeCopy,
                        customData = customDataCopy
                    };
                    CompleteReceivedSpawn(spawnData, flushData);
                    spawnData.Dispose();
                }
                catch (Exception e)
                {
                    Debug.LogError($"ProcessSpawnWhenLoadedAsync: exception for prefab {rootPrefabId}: {e.Message}\n{e.StackTrace}");
                    RejectDeferredAsyncSpawn(packetIdx, sceneId, isAsync, prototypeCopy);
                    try { prototypeCopy.Dispose(); } catch { /* ignore */ }
                    try { customDataCopy.Dispose(); } catch { /* ignore */ }
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        private void RejectDeferredAsyncSpawn(SpawnID packetIdx, SceneID sceneId, bool isAsync,
            GameObjectPrototype prototype)
        {
            if (!isAsync || _isDisposed)
                return;

            var packet = new SpawnPacket
            {
                packetIdx = packetIdx,
                sceneId = sceneId,
                isAsync = true,
                prototype = prototype
            };
            RejectAsyncSpawn(packet);
        }

        private void RejectAsyncSpawn(SpawnPacket packet)
        {
            if (!packet.isAsync)
                return;

            if (_asServer)
                RollbackSpawnOnClient(packet.packetIdx.scope, packet);
            else
                SendAsyncSpawnFailure(packet);
        }

        private void CompleteReceivedSpawn(SpawnPacket data, bool flushData)
        {
            if (!data.isAsync)
            {
                CompleteSpawn(data, flushData, data.bypassPool);
                return;
            }

            if (_asServer)
            {
                // Client-authoritative async spawns are integrated synchronously on the server so
                // reliable packets sent immediately after the source operation cannot overtake the
                // server identity. They still bypass pooling and relay asynchronously to observers.
                _relayAsyncSpawns.Add(data.packetIdx);
                if (!CompleteSpawn(data, flushData, true))
                {
                    _relayAsyncSpawns.Remove(data.packetIdx);
                    RollbackSpawnOnClient(data.packetIdx.scope, data);
                }
                return;
            }

            Debug.LogError("Received an asynchronous spawn, which is not supported.");
            SendAsyncSpawnFailure(data);
        }

        private bool CompleteSpawn(SpawnPacket data, bool flushData, bool forceUnpooled = false)
        {
            if (forceUnpooled)
                _hasConfiguredPoolBypass = true;

            var createdNids = DisposableList<NetworkIdentity>.Create(16);
            var go = forceUnpooled
                ? CreateUnpooledPrototype(data.prototype, createdNids.list)
                : CreatePrototype(data.prototype, createdNids.list);

            if (go.IsNotValid() || createdNids.Count == 0)
            {
                Debug.LogError($"CompleteSpawn: CreatePrototype failed for packet {data.packetIdx}.");
                createdNids.Dispose();
                if (go.IsValid())
                    SpawnProxy.DestroyDirectly(go);
                return false;
            }

            return CompleteSpawnWithInstance(data, flushData, go, createdNids);
        }

        private bool CompleteSpawnWithInstance(SpawnPacket data, bool flushData, GameObject go,
            DisposableList<NetworkIdentity> createdNids)
        {
            bool hasCustomData = data.customData.bitLength > 0;
            bool ownsPendingEntry = false;

            try
            {
                onPreSpawn?.Invoke(go, false);
                using var scope = data.customData.AutoScope();

                bool isHost = _asServer && IsServerHost();
                var spawner = data.packetIdx.scope;

                for (var i = 0; i < createdNids.Count; i++)
                {
                    var nid = createdNids[i];
                    if (_failedAsyncSpawnRoots.Count > 0 && nid.id.HasValue)
                        _failedAsyncSpawnRoots.Remove(nid.id.Value);
                    nid.SetIdentity(_manager, this, _sceneId, _asServer, isHost);
                    RegisterIdentity(nid, false, false);
                }

                if (hasCustomData)
                {
                    for (var i = 0; i < createdNids.Count; i++)
                    {
                        var nid = createdNids[i];
                        if (nid.IsValid())
                            nid.TriggerOnDeserialize(data.customData.packer);
                    }
                }

                for (var i = 0; i < createdNids.Count; i++)
                {
                    var nid = createdNids[i];
                    if (nid.IsNotValid())
                        continue;

                    TriggerEarlySpawnForRegisteredIdentity(nid);

                    if (_asServer)
                        nid.TryAddObserver(spawner);
                }

                for (var i = 0; i < createdNids.Count; i++)
                {
                    var nid = createdNids[i];
                    if (nid.IsValid())
                        nid.TriggerOnSpawnReceived();
                }

                if (!_pendingSpawns.TryAdd(data.packetIdx, createdNids))
                {
                    Debug.LogError($"CompleteSpawn: failed to add spawn packet {data.packetIdx} to pending spawns.");
                    RollbackFailedSpawn(data.packetIdx, go, createdNids, false);
                    return false;
                }
                ownsPendingEntry = true;

                if (data.isAsync && !_asServer)
                    _asyncPendingSpawns.Add(data.packetIdx);

                if (data.isAsync && !_asServer)
                    SendAsyncSpawnReady(data.packetIdx, true);

                ProcessBufferedFinishSpawnsFor(data.packetIdx);
                ProcessBufferedDespawnsFor(data.prototype);
            }
            catch (Exception e)
            {
                Debug.LogError($"CompleteSpawn: exception for packet {data.packetIdx}: {e.Message}\n{e.StackTrace}");

                // A buffered Finish may already have removed the entry and completed the spawn.
                // In that case an exception came from user spawn callbacks; the network transaction
                // is complete and must not be retroactively destroyed.
                if (ownsPendingEntry && !_pendingSpawns.ContainsKey(data.packetIdx))
                    return true;

                RollbackFailedSpawn(data.packetIdx, go, createdNids, ownsPendingEntry);
                return false;
            }

            if (flushData)
                FlushSpawnPackets();
            return true;
        }

        private void RollbackFailedSpawn(SpawnID packetIdx, GameObject go,
            DisposableList<NetworkIdentity> createdNids, bool ownsPendingEntry)
        {
            DisposableList<NetworkIdentity> pendingNids = default;
            if (ownsPendingEntry)
                _pendingSpawns.Remove(packetIdx, out pendingNids);

            _asyncPendingSpawns.Remove(packetIdx);
            _relayAsyncSpawns.Remove(packetIdx);

            if (!createdNids.isDisposed)
            {
                for (var i = 0; i < createdNids.Count; i++)
                    RollbackFailedIdentity(createdNids[i]);
            }
            else if (!pendingNids.isDisposed)
            {
                for (var i = 0; i < pendingNids.Count; i++)
                    RollbackFailedIdentity(pendingNids[i]);
            }
            else if (go.IsValid())
            {
                var identities = ListPool<NetworkIdentity>.Instantiate();
                go.GetComponentsInChildren(true, identities);
                for (var i = 0; i < identities.Count; i++)
                    RollbackFailedIdentity(identities[i]);
                ListPool<NetworkIdentity>.Destroy(identities);
            }

            if (!pendingNids.isDisposed)
                pendingNids.Dispose();
            if (!createdNids.isDisposed)
                createdNids.Dispose();

            if (go.IsValid())
                SpawnProxy.DestroyDirectly(go);
        }

        private void RollbackFailedIdentity(NetworkIdentity identity)
        {
            if (identity.IsNotValid())
                return;

            _toSpawnNextFrame.Remove(identity);
            _toSpawnNextFrameBuffer.Remove(identity);
            if (_triggerLateObserverAdded.Contains(identity))
            {
                for (var i = _triggerLateObserverAdded.Count - 1; i >= 0; i--)
                {
                    if (_triggerLateObserverAdded[i].nid == identity)
                        _triggerLateObserverAdded.RemoveAt(i);
                }
            }

            RemoveSpawnedIdentity(identity);
            if (!identity.id.HasValue ||
                !_spawnedIdentitiesMap.TryGetValue(identity.id.Value, out var registered) ||
                !ReferenceEquals(registered, identity))
                return;

            _spawnedIdentitiesMap.Remove(identity.id.Value);
            try
            {
                onIdentityRemoved?.Invoke(identity);
            }
            catch (Exception e)
            {
                Debug.LogError($"CompleteSpawn: exception while rolling back '{identity.Name}': {e.Message}\n{e.StackTrace}");
            }
        }

        private void SendAsyncSpawnReady(SpawnID packetIdx, bool success)
        {
            if (_asServer || !_enabled || _isDisposed)
                return;

            var packet = new AsyncSpawnReadyPacket
            {
                sceneId = _sceneId,
                packetIdx = packetIdx,
                success = success
            };

            if (debugHoldAsyncSpawnReadySeconds > 0f)
            {
                _heldAsyncSpawnReadies.Add((Time.UnscaledTotalTime + debugHoldAsyncSpawnReadySeconds, packet));
                return;
            }

            _playersManager.SendToServer(packet);
        }

        private void FlushHeldAsyncSpawnReadies()
        {
            if (_asServer || _heldAsyncSpawnReadies.Count == 0)
                return;

            float now = Time.UnscaledTotalTime;
            for (var i = 0; i < _heldAsyncSpawnReadies.Count; i++)
            {
                if (now < _heldAsyncSpawnReadies[i].dueTime)
                    continue;

                if (_enabled && !_isDisposed)
                    _playersManager.SendToServer(_heldAsyncSpawnReadies[i].packet);
                _heldAsyncSpawnReadies.RemoveAt(i--);
            }
        }

        private void SendAsyncSpawnFailure(SpawnPacket packet)
        {
            if (packet.prototype.framework.Count > 0)
            {
                var rootId = packet.prototype.framework[0].id;
                _failedAsyncSpawnRoots.Add(rootId);
                if (RemoveBufferedDespawnsFor(rootId))
                    _failedAsyncSpawnRoots.Remove(rootId);
            }
            SendAsyncSpawnReady(packet.packetIdx, false);
        }


        private bool TryCancelPendingAsyncInstantiation(NetworkID rootId)
        {
            return false;
        }

        private void RollbackSpawnOnClient(PlayerID player, SpawnPacket data)
        {
            if (_asServer)
                _cancelledPendingSpawns.Add(data.packetIdx);

            if (data.prototype.framework.Count > 0)
            {
                var packet = new DespawnPacket
                {
                    sceneId = _sceneId,
                    parentId = data.prototype.framework[0].id
                };
                _playersManager.Send(player, packet);
            }
        }

        private void OnDespawnPacket(PlayerID player, DespawnPacket data, bool asServer)
        {
            if (data.sceneId != _sceneId)
                return;

            if (!asServer && _manager.isServer)
            {
                // when in host mode, let the server handle the despawn on their module
                return;
            }

            if (!_asServer && _failedAsyncSpawnRoots.Count > 0 &&
                _failedAsyncSpawnRoots.Remove(data.parentId))
                return;

            if (!_asServer && TryCancelPendingAsyncInstantiation(data.parentId))
                return;

            if (!TryGetIdentity(data.parentId, out var identity))
            {
                if (!_asServer && !ConsumePendingLocalDespawnEcho(data.parentId))
                    _pendingDespawns.Add((player, data, asServer));
                return;
            }

            if (_asServer && !identity.HasDespawnAuthority(player, !_asServer))
            {
                Debug.LogError($"Despawn failed for '{identity.GameObject.Name}' due to lack of permissions.");
                return;
            }

            CancelPendingAsyncSpawnRoot(identity);
            Despawn(identity.GameObject, true, true, data.destroyAsync, SpawnProxy.DEFAULT_DESTROY_ASYNC_MS);
        }

        private bool ConsumePendingLocalDespawnEcho(NetworkID identityId)
        {
            if (_asServer || _pendingLocalDespawnEchoes.isDisposed ||
                !_pendingLocalDespawnEchoes.Remove(identityId))
                return false;

            if (_pendingLocalDespawnEchoes.Count == 0)
                _pendingLocalDespawnEchoes.Dispose();
            return true;
        }

        private void CancelPendingAsyncSpawnRoot(NetworkIdentity identity)
        {
            if (_asyncPendingSpawns.Count == 0 || identity.IsNotValid())
                return;

            // A nested despawn is part of the staged transaction: FinishSpawn must still
            // complete its surviving identities. Only cancelling the async root removes
            // the whole transaction because the server may intentionally omit its Finish.
            SpawnID found = default;
            DisposableList<NetworkIdentity> list = default;
            bool hasFound = false;

            foreach (var packetIdx in _asyncPendingSpawns)
            {
                if (!_pendingSpawns.TryGetValue(packetIdx, out var pending) ||
                    pending.Count == 0 || pending[0] != identity)
                    continue;

                found = packetIdx;
                list = pending;
                hasFound = true;
                break;
            }

            if (!hasFound)
                return;

            _pendingSpawns.Remove(found);
            if (!list.isDisposed)
                list.Dispose();
            _asyncPendingSpawns.Remove(found);

            for (var i = _pendingFinishSpawns.Count - 1; i >= 0; i--)
            {
                if (_pendingFinishSpawns[i].packetIdx.Equals(found))
                    _pendingFinishSpawns.RemoveAt(i);
            }
        }

        /// <summary>
        /// Evaluates the visibility of all spawned network identities for all players in the current scene.
        /// This operation gathers the list of players currently present in the scene and applies a visibility evaluation
        /// for each player based on the active set of spawned network identities.
        /// Intended to be called when visibility recalculations are required, such as after significant state changes.
        /// </summary>
        public void EvaluateAllVisibilities()
        {
            if (_asServer && _scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
                _visibility.EvaluateAll(players, _spawnedIdentities);
            FlushSpawnPackets();
        }

        private void OnPlayerLoadedScene(PlayerID player, SceneID scene, bool asserver)
        {
            if (!_asServer)
                return;

            if (scene != _sceneId)
                return;

            if (IsServerHost() && _manager.localPlayer == player)
                CatchupClient(player);

            var roots = HashSetPool<NetworkIdentity>.Instantiate();
            var count = _spawnedIdentities.Count;

            for (var i = 0; i < count; i++)
            {
                var id = _spawnedIdentities[i];

                if (id.IsNotValid()) continue;

                if (id.isManualSpawn)
                    continue;

                var root = id.GetRootIdentity();

                if (root.IsNotValid() || !roots.Add(root))
                    continue;

                _visibility.RefreshVisibilityForGameObject(player, root);
            }

            FlushSpawnPackets();
            SendSceneSpawnReconcile(player);
            HashSetPool<NetworkIdentity>.Destroy(roots);
        }

        private void SendSceneSpawnReconcile(PlayerID player)
        {
            if (!_asServer)
                return;

            _playersManager.Send(player, new SceneSpawnReconcilePacket
            {
                sceneId = _sceneId
            });
        }


        public void EvaluateVisibilityForPlayer(PlayerID player)
        {
            if (!_asServer || !_scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                return;

            var roots = HashSetPool<NetworkIdentity>.Instantiate();
            var count = _spawnedIdentities.Count;

            for (var i = 0; i < count; i++)
            {
                var id = _spawnedIdentities[i];
                if (id.IsNotValid() || id.isManualSpawn) continue;
                var root = id.GetRootIdentity();
                if (root.IsValid() && roots.Add(root))
                    _visibility.RefreshVisibilityForGameObject(player, root);
            }

            FlushSpawnPackets();
            HashSetPool<NetworkIdentity>.Destroy(roots);
        }

        /// <summary>
        /// Evaluates the visibility of a hierarchy of objects rooted at the specified transform
        /// for all players currently present in the associated scene. This operation is intended
        /// to be used on the server to ensure that visibility states are up-to-date for all relevant players.
        /// </summary>
        /// <param name="root">The root transform of the hierarchy of objects to evaluate visibility for.</param>
        public void EvaluateVisibility(Transform root)
        {
            if (_asServer && _scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
            {
                var identity = root.IsValid() ? root.GameObject.GetComponent<NetworkIdentity>() : null;
                for (var index = 0; index < players.Count; index++)
                {
                    var player = players[index];
                    _visibility.RefreshVisibilityForGameObject(player, identity);
                }

                FlushSpawnPackets();
            }
        }

        /// <summary>
        /// Evaluates the visibility of the specified root transform for a given player.
        /// This method checks if the player is loaded into the current scene and refreshes the visibility
        /// of the specified GameObject hierarchy. It is generally used to update client visibility
        /// when changes occur in the scene or the player's network state.
        /// </summary>
        /// <param name="player">The unique identifier of the player for whom the visibility is being evaluated.</param>
        /// <param name="root">The root transform of the GameObject hierarchy whose visibility is being evaluated.</param>
        public void EvaluateVisibility(PlayerID player, Transform root)
        {
            if (_asServer && _scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                _visibility.RefreshVisibilityForGameObject(player, root);
            FlushSpawnPackets();
        }

        private ulong _nextPacketIdx;

        struct PlayerNid
        {
            public PlayerID player;
            public NetworkIdentity nid;
            public bool isSpawner;
        }

        // Pending late observer-added callbacks, with a per-identity count so despawning an
        // identity that has none queued does not scan the whole list once per observer.
        private sealed class PlayerNidQueue
        {
            private readonly List<PlayerNid> _items = new();
            private readonly Dictionary<NetworkIdentity, int> _counts = new();

            public int Count => _items.Count;

            public PlayerNid this[int index] => _items[index];

            public void Add(PlayerNid item)
            {
                _items.Add(item);
                if (!ReferenceEquals(item.nid, null))
                    _counts[item.nid] = _counts.TryGetValue(item.nid, out var n) ? n + 1 : 1;
            }

            public void RemoveAt(int index)
            {
                var nid = _items[index].nid;
                _items.RemoveAt(index);
                if (!ReferenceEquals(nid, null) && _counts.TryGetValue(nid, out var n))
                {
                    if (n <= 1)
                        _counts.Remove(nid);
                    else
                        _counts[nid] = n - 1;
                }
            }

            public bool Contains(NetworkIdentity nid) => !ReferenceEquals(nid, null) && _counts.ContainsKey(nid);

            public void Clear()
            {
                _items.Clear();
                _counts.Clear();
            }
        }

        private readonly PlayerNidQueue _triggerLateObserverAdded = new PlayerNidQueue();
        private readonly Dictionary<PlayerID, SpawnPacketBatch> _spawnPackets = new();

        private void ClearPendingLateObserverAdded(PlayerID player, NetworkIdentity id)
        {
            if (!_triggerLateObserverAdded.Contains(id))
                return;

            for (var i = 0; i < _triggerLateObserverAdded.Count; i++)
            {
                if (_triggerLateObserverAdded[i].player == player && _triggerLateObserverAdded[i].nid == id)
                    _triggerLateObserverAdded.RemoveAt(i--);
            }
        }

        private bool MoveObserversToAsyncPending(SpawnID spawnId, PlayerID player,
            List<NetworkIdentity> identities)
        {
            var pendingIdentities = new List<NetworkIdentity>(identities.Count);
            for (var i = 0; i < identities.Count; i++)
            {
                var identity = identities[i];
                if (identity.IsValid() && identity.TryMoveObserverToPending(player))
                    pendingIdentities.Add(identity);
            }

            if (pendingIdentities.Count == 0)
                return false;

            _pendingAsyncObservers[spawnId] = new PendingAsyncObserverSpawn(player, pendingIdentities);
            return true;
        }

        private void RemovePendingAsyncObservers(PlayerID player, List<NetworkIdentity> identities,
            HashSet<NetworkIdentity> unconfirmed = null, List<NetworkIdentity> cancelledRoots = null,
            List<NetworkIdentity> confirmedRemoved = null)
        {
            if (_pendingAsyncObservers.Count == 0 && _readyAsyncObservers.Count == 0)
                return;

            var pendingIds = ListPool<SpawnID>.Instantiate();
            var readyIds = ListPool<SpawnID>.Instantiate();

            foreach (var pair in _pendingAsyncObservers)
            {
                var pending = pair.Value;
                if (pending.player == player && AsyncTransactionIntersects(pending.identities, identities))
                    pendingIds.Add(pair.Key);
            }

            foreach (var pair in _readyAsyncObservers)
            {
                var ready = pair.Value;
                if (ready.player == player && AsyncTransactionIntersects(ready.identities, identities))
                    readyIds.Add(pair.Key);
            }

            for (var keyIndex = 0; keyIndex < pendingIds.Count; keyIndex++)
            {
                if (!_pendingAsyncObservers.Remove(pendingIds[keyIndex], out var pending))
                    continue;

                AddAsyncTransactionRoot(pending, cancelledRoots);

                for (var i = 0; i < pending.identities.Count; i++)
                {
                    var identity = pending.identities[i];
                    if (identity.IsValid())
                    {
                        unconfirmed?.Add(identity);
                        identity.TryRemovePendingObserver(player);
                    }
                }
            }

            for (var keyIndex = 0; keyIndex < readyIds.Count; keyIndex++)
            {
                var key = readyIds[keyIndex];
                if (!_readyAsyncObservers.Remove(key, out var ready))
                    continue;
                _toCompleteNextFrame.Remove(key);
                AddAsyncTransactionRoot(ready, cancelledRoots);

                for (var i = 0; i < ready.identities.Count; i++)
                {
                    var identity = ready.identities[i];
                    if (identity.IsValid() && identity.TryRemoveObserver(player))
                        confirmedRemoved?.Add(identity);
                }
            }

            ListPool<SpawnID>.Destroy(pendingIds);
            ListPool<SpawnID>.Destroy(readyIds);
        }

        private static void AddAsyncTransactionRoot(PendingAsyncObserverSpawn pending,
            List<NetworkIdentity> roots)
        {
            if (roots == null || pending.identities.Count == 0)
                return;

            var root = pending.identities[0];
            if (root.IsValid() && !roots.Contains(root))
                roots.Add(root);
        }

        private void ConsumeFailedAsyncObserverRoots(PlayerID player, List<NetworkIdentity> candidates,
            List<NetworkIdentity> failedRoots, HashSet<NetworkIdentity> unconfirmed = null)
        {
            if (_failedAsyncObserverRoots.Count == 0)
                return;

            for (var i = 0; i < candidates.Count; i++)
            {
                var current = candidates[i];
                while (current.IsValid())
                {
                    if (current.id.HasValue &&
                        _failedAsyncObserverRoots.Remove((player, current.id.Value)) &&
                        !failedRoots.Contains(current))
                        failedRoots.Add(current);
                    current = current.parent;
                }
            }

            var transaction = ListPool<NetworkIdentity>.Instantiate();
            for (var i = 0; i < failedRoots.Count; i++)
            {
                var root = failedRoots[i];
                if (root.IsNotValid())
                    continue;
                transaction.Clear();
                GetComponentsInChildren(root.GameObject, transaction);
                for (var j = 0; j < transaction.Count; j++)
                {
                    var member = transaction[j];
                    if (member.IsNotValid())
                        continue;
                    member.TryRemovePendingObserver(player);
                    unconfirmed?.Add(member);
                }
            }
            ListPool<NetworkIdentity>.Destroy(transaction);
        }

        private static bool AsyncTransactionIntersects(List<NetworkIdentity> transaction,
            List<NetworkIdentity> identities)
        {
            for (var i = 0; i < identities.Count; i++)
            {
                if (transaction.Contains(identities[i]))
                    return true;
            }
            return false;
        }

        private void OnAsyncSpawnReadyPacket(PlayerID player, AsyncSpawnReadyPacket data, bool asServer)
        {
            if (!_asServer || data.sceneId != _sceneId)
                return;

            data.packetIdx = RestoreTarget(data.packetIdx, player);

            if (!_pendingAsyncObservers.TryGetValue(data.packetIdx, out var pending) ||
                pending.player != player || !pending.sent)
                return;

            _pendingAsyncObservers.Remove(data.packetIdx);

            if (!data.success)
            {
                var root = MarkAsyncObserverSpawnFailed(pending);
                // Clear the receiver's failure tombstone and any dependent staged spawns. The
                // identities remain pending until visibility turns false, suppressing retries.
                if (root.IsValid())
                    SendDespawnPacket(player, root, false);
                return;
            }

            // Make the ready transaction visible before invoking user callbacks. A callback may
            // remove visibility or despawn the root; that cancellation must suppress FinishSpawn.
            _readyAsyncObservers[data.packetIdx] = pending;

            _asyncObserverPromotionDepth++;
            try
            {
                for (var i = 0; i < pending.identities.Count; i++)
                {
                    var identity = pending.identities[i];
                    if (identity.IsNotValid() || !identity.isSpawned || !identity.TryPromotePendingObserver(player))
                        continue;

                    onObserverAdded?.Invoke(player, identity);
                    identity.TriggerOnPreObserverAdded(player, false);
                    _triggerLateObserverAdded.Add(new PlayerNid
                    {
                        player = player,
                        nid = identity,
                        isSpawner = false
                    });
                }

                for (var i = 0; i < pending.identities.Count; i++)
                {
                    var identity = pending.identities[i];
                    if (identity.IsNotValid() || !identity.id.HasValue ||
                        identity.GameObject.GetComponent<NetworkIdentity>() != identity)
                        continue;

                    _playersManager.Send(player, new ChangeParentPacket
                    {
                        sceneId = _sceneId,
                        childId = identity.id.Value,
                        newParentId = identity.parent.IsValid() ? identity.parent.id : null,
                        path = identity.invertedPathToNearestParentArray,
                        worldPositionStays = false
                    });
                }

                for (var i = 0; i < pending.identities.Count; i++)
                {
                    var identity = pending.identities[i];
                    if (identity.IsValid() && identity.id.HasValue && identity.IsObserver(player))
                        onSentSpawnPacket?.Invoke(player, _sceneId, identity.id.Value);
                }

                // Finish must be sent only after observer-state packets produced above have flushed,
                // and only if no callback cancelled the transaction while it was being promoted.
                if (_readyAsyncObservers.ContainsKey(data.packetIdx))
                    _toCompleteNextFrame.Add(data.packetIdx);
            }
            finally
            {
                _asyncObserverPromotionDepth--;
            }
        }

        private void ExpireTimedOutAsyncObservers()
        {
            if (!_asServer || _pendingAsyncObservers.Count == 0)
                return;

            float now = Time.UnscaledTotalTime;
            var expired = ListPool<SpawnID>.Instantiate();
            foreach (var pair in _pendingAsyncObservers)
            {
                var pending = pair.Value;
                if (!pending.sent || now - pending.createdAt < asyncSpawnReadyTimeoutSeconds)
                    continue;

                expired.Add(pair.Key);
            }

            for (var i = 0; i < expired.Count; i++)
            {
                if (!_pendingAsyncObservers.Remove(expired[i], out var pending))
                    continue;

                var root = pending.identities.Count > 0 ? pending.identities[0] : null;

                for (var j = 0; j < pending.identities.Count; j++)
                {
                    var identity = pending.identities[j];
                    if (identity.IsValid())
                        identity.TryRemovePendingObserver(pending.player);
                }

                Debug.LogWarning($"InstantiateAsync spawn {expired[i]} did not become ready on player {pending.player} within " +
                    $"{asyncSpawnReadyTimeoutSeconds:0} seconds. The remote operation was cancelled and the spawn " +
                    "is resent synchronously.");

                if (root.IsNotValid())
                    continue;

                SendDespawnPacket(pending.player, root, false);

                // A timeout is transient (slow remote instantiate, congested link), unlike an
                // explicit receiver failure it must not tombstone the player, or the identity
                // stays invisible to them for its entire lifetime. The pending state was cleared
                // above, so re-evaluating resends the spawn synchronously: no ready handshake,
                // no second timeout, and a late Ready for the old transaction is ignored.
                //For context, this was a previous bug that should now be fixed, hence the bigger comment
                if (root.isSpawned)
                    EvaluateVisibility(pending.player, root.Transform);
            }

            ListPool<SpawnID>.Destroy(expired);
        }

        private NetworkIdentity MarkAsyncObserverSpawnFailed(PendingAsyncObserverSpawn pending)
        {
            var root = pending.identities.Count > 0 ? pending.identities[0] : null;

            if (root.IsValid() && root.id.HasValue)
                _failedAsyncObserverRoots.Add((pending.player, root.id.Value));
            return root;
        }

        private struct PrototypeCacheEntry
        {
            public PlayerID observer;
            public GameObjectPrototype prototype;
            public List<NetworkIdentity> children;
            public List<NetworkIdentity> components;
        }

        private readonly Dictionary<Transform, PrototypeCacheEntry> _prototypeCache = new();


        private bool TryGetPrototypeCached(Transform scope, PlayerID player, List<NetworkIdentity> children,
            out GameObjectPrototype prototype, out bool borrowed)
        {
            borrowed = false;
            if (_prototypeCache.TryGetValue(scope, out var cached))
            {
                if (HierarchyPool.SameObserverPattern(cached.components, cached.observer, player))
                {
                    // Borrowed by this observer's spawn packet; the cache disposes it after the flush.
                    children.AddRange(cached.children);
                    prototype = cached.prototype;
                    borrowed = true;
                    return true;
                }

                return HierarchyPool.TryGetPrototype(scope, player, children, out prototype, null, cached.components);
            }

            var components = ListPool<NetworkIdentity>.Instantiate();
            if (!HierarchyPool.TryGetPrototype(scope, player, children, out prototype, components))
            {
                ListPool<NetworkIdentity>.Destroy(components);
                return false;
            }

            var keep = ListPool<NetworkIdentity>.Instantiate();
            keep.AddRange(children);
            _prototypeCache.Add(scope, new PrototypeCacheEntry
            {
                observer = player,
                prototype = prototype.Clone(),
                children = keep,
                components = components
            });
            return true;
        }

        private void ClearPrototypeCache()
        {
            if (_prototypeCache.Count == 0)
                return;

            foreach (var entry in _prototypeCache.Values)
            {
                var prototype = entry.prototype;
                prototype.Dispose();
                ListPool<NetworkIdentity>.Destroy(entry.children);
                ListPool<NetworkIdentity>.Destroy(entry.components);
            }

            _prototypeCache.Clear();
        }

        private void OnVisibilityChanged(PlayerID player, Transform scope, bool isVisible)
        {
            if (isVisible)
            {
                var children = ListPool<NetworkIdentity>.Instantiate();
                bool hasPrototype = TryGetPrototypeCached(scope, player, children, out var prototype,
                    out bool borrowedPrototype);
                if (hasPrototype)
                {
                    if (_scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                    {
                        bool sendAsync = _asyncVisibilityDepth > 0 &&
                                         player != _manager.localPlayer &&
                                         !player.isBot && !player.isServer;
                        var spawnId = SendSpawnPacket(player, prototype, children, true, sendAsync,
                            borrowedPrototype);

                        if (sendAsync && _pendingAsyncObservers.ContainsKey(spawnId))
                            return;
                    }

                    for (var i = 0; i < children.Count; i++)
                    {
                        var nid = children[i];
                        onObserverAdded?.Invoke(player, nid);
                        nid.TriggerOnPreObserverAdded(player, false);
                        _triggerLateObserverAdded.Add(new PlayerNid { player = player, nid = nid, isSpawner = false });
                    }
                }
                else Debug.LogError($"Failed to get prototype for '{scope.GameObject.Name}'.");
                return;
            }

            if (scope.GameObject.TryGetComponent<NetworkIdentity>(out var identity))
            {
                var children = ListPool<NetworkIdentity>.Instantiate();
                GetComponentsInChildren(identity.GameObject, children);
                OnVisibilityLost(player, identity, children);
                ListPool<NetworkIdentity>.Destroy(children);
            }
        }

        // A spawn that became visible to several players at once: the first builds the prototype
        // as usual, the others who see the same identities share it and its spawn packet, which
        // only differs per player in its target and in what OnSerialize writes for them.
        private void OnVisibleToPlayers(Transform scope, List<PlayerID> players)
        {
            OnVisibilityChanged(players[0], scope, true);
            if (players.Count == 1)
                return;

            if (!_prototypeCache.TryGetValue(scope, out var cached) || cached.children.Count == 0 ||
                cached.children[0].IsNotValid() || !cached.children[0].id.HasValue)
            {
                for (var i = 1; i < players.Count; i++)
                    OnVisibilityChanged(players[i], scope, true);
                return;
            }

            var spawned = cached.children;
            var rootId = spawned[0].id.Value;
            if (!_spawnIdxByRoot.TryGetValue(rootId, out var idx))
            {
                idx = _nextPacketIdx++;
                _spawnIdxByRoot.Add(rootId, idx);
            }

            bool bypassPool = _hasConfiguredPoolBypass && ShouldBypassConfiguredPool(spawned);
            BitPacker data = null;

            try
            {
                for (var p = 1; p < players.Count; p++)
                {
                    var player = players[p];
                    if (!HierarchyPool.SameObserverPattern(cached.components, cached.observer, player))
                    {
                        OnVisibilityChanged(player, scope, true);
                        continue;
                    }

                    if (_scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                    {
                        var customData = default(BitData);
                        if (player != _manager.localPlayer)
                        {
                            data ??= BitPackerPool.Get();
                            try
                            {
                                for (var i = 0; i < spawned.Count; i++)
                                    spawned[i].TriggerOnSerialize(data);
                            }
                            catch (Exception e)
                            {
                                Debug.LogException(e);
                                data.SetBitPosition(0);
                            }

                            if (data.positionInBits > 0)
                            {
                                customData = new BitData(data);
                                data = null;
                            }
                        }

                        var localcache = ListPool<NetworkIdentity>.Instantiate();
                        localcache.AddRange(spawned);
                        AddBatchedSpawnPacket(player, new SpawnPacket
                        {
                            sceneId = _sceneId,
                            packetIdx = new SpawnID(idx, player, _playersManager.localPlayerId),
                            bypassPool = bypassPool,
                            isAsync = false,
                            prototype = cached.prototype,
                            localcache = localcache,
                            customData = customData,
                            borrowedPrototype = true
                        });
                    }

                    for (var i = 0; i < spawned.Count; i++)
                    {
                        var nid = spawned[i];
                        onObserverAdded?.Invoke(player, nid);
                        nid.TriggerOnPreObserverAdded(player, false);
                        _triggerLateObserverAdded.Add(new PlayerNid { player = player, nid = nid, isSpawner = false });
                    }
                }
            }
            finally
            {
                data?.Dispose();
            }
        }

        private void AddBatchedSpawnPacket(PlayerID player, in SpawnPacket packet)
        {
            if (!_spawnPackets.TryGetValue(player, out var batch))
            {
                batch = new SpawnPacketBatch(
                    _sceneId,
                    DisposableList<SpawnPacket>.Create(),
                    DisposableList<DespawnPacket>.Create()
                );
                batch.spawnPackets.Add(packet);
                _spawnPackets.Add(player, batch);
            }
            else
            {
                batch.spawnPackets.Add(packet);
            }
        }

        private void OnObserverChanged(PlayerID player, NetworkIdentity identity, bool isObserver)
        {
            if (isObserver)
            {
                onObserverAdded?.Invoke(player, identity);
                identity.TriggerOnPreObserverAdded(player, false);
                _triggerLateObserverAdded.Add(new PlayerNid { player = player, nid = identity, isSpawner = false });
                return;
            }

            ClearPendingLateObserverAdded(player, identity);
            identity.TriggerOnObserverRemoved(player);
            onObserverRemoved?.Invoke(player, identity);
        }

        private void OnVisibilityCleared(Transform scope, HashSet<PlayerID> players)
        {
            if (!scope.GameObject.TryGetComponent<NetworkIdentity>(out var identity))
                return;

            var children = ListPool<NetworkIdentity>.Instantiate();
            GetComponentsInChildren(identity.GameObject, children);
            foreach (var player in players)
                OnVisibilityLost(player, identity, children);
            ListPool<NetworkIdentity>.Destroy(children);
        }

        private void OnVisibilityLost(PlayerID player, NetworkIdentity identity, List<NetworkIdentity> children)
        {

            if (!HasActiveAsyncObserverState)
            {
                for (var i = 0; i < children.Count; i++)
                {
                    var child = children[i];
                    if (child.TryRemoveMutedObserver(player))
                        continue;
                    ClearPendingLateObserverAdded(player, child);
                    child.TriggerOnObserverRemoved(player);
                    onObserverRemoved?.Invoke(player, child);
                }


                if (_scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
                {
                    if (_manager.HasPendingBatchedRPCs())
                        _manager.FlushBatchedRPCs();
                    SendDespawnPacket(player, identity, true);
                }
                return;
            }

            var unconfirmed = HashSetPool<NetworkIdentity>.Instantiate();
            var cancelledRoots = ListPool<NetworkIdentity>.Instantiate();
            var confirmedRemoved = ListPool<NetworkIdentity>.Instantiate();
            var failedRoots = ListPool<NetworkIdentity>.Instantiate();
            RemovePendingAsyncObservers(player, children, unconfirmed, cancelledRoots, confirmedRemoved);
            ConsumeFailedAsyncObserverRoots(player, children, failedRoots, unconfirmed);

            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];

                if (child.TryRemoveMutedObserver(player) || unconfirmed.Contains(child))
                    continue;

                ClearPendingLateObserverAdded(player, child);
                child.TriggerOnObserverRemoved(player);
                onObserverRemoved?.Invoke(player, child);
            }

            for (var i = 0; i < confirmedRemoved.Count; i++)
            {
                var removed = confirmedRemoved[i];
                if (removed.IsNotValid() || children.Contains(removed))
                    continue;
                ClearPendingLateObserverAdded(player, removed);
                removed.TriggerOnObserverRemoved(player);
                onObserverRemoved?.Invoke(player, removed);
            }

            HashSetPool<NetworkIdentity>.Destroy(unconfirmed);
            ListPool<NetworkIdentity>.Destroy(confirmedRemoved);

            if (_scenePlayers.IsPlayerLoadedInScene(player, _sceneId))
            {
                if (_manager.HasPendingBatchedRPCs())
                    _manager.FlushBatchedRPCs();
                bool identityCovered = false;
                for (var i = 0; i < cancelledRoots.Count; i++)
                {
                    var cancelledRoot = cancelledRoots[i];
                    if (cancelledRoot.IsNotValid())
                        continue;
                    identityCovered |= identity.Transform.IsChildOf(cancelledRoot.Transform);
                    SendDespawnPacket(player, cancelledRoot, true);

                    if (cancelledRoot != identity)
                        _collateralCancelRetries.Add((player, cancelledRoot));
                }

                for (var i = 0; i < failedRoots.Count; i++)
                {
                    var failedRoot = failedRoots[i];
                    if (failedRoot.IsValid())
                        identityCovered |= identity.Transform.IsChildOf(failedRoot.Transform);
                }

                if (!identityCovered)
                    SendDespawnPacket(player, identity, true);
            }
            ListPool<NetworkIdentity>.Destroy(cancelledRoots);
            ListPool<NetworkIdentity>.Destroy(failedRoots);
        }

        private void SendDespawnPacket(PlayerID player, NetworkIdentity identity, bool batched)
        {
            var identityId = identity.GetNetworkID(_asServer) ?? identity.id;
            if (!identityId.HasValue)
                return;

            SendDespawnPacket(player, identityId.Value, batched);
        }

        private void SendDespawnPacket(PlayerID player, NetworkID identityId, bool batched)
        {

            // dont send despawn packet to the local player
            if (player == _manager.localPlayer)
            {
                if (!_playersManager.keepsHostView)
                    return;

                player = PlayerID.hostView;
            }

            var packet = new DespawnPacket
            {
                sceneId = _sceneId,
                parentId = identityId,
                destroyAsync = _despawnDestroyAsync
            };

            if (batched)
            {
                if (!_spawnPackets.TryGetValue(player, out var batch))
                {
                    batch = new SpawnPacketBatch(
                        _sceneId,
                        DisposableList<SpawnPacket>.Create(),
                        DisposableList<DespawnPacket>.Create()
                    );
                    batch.despawnPackets.Add(packet);
                    _spawnPackets.Add(player, batch);
                }
                else
                {
                    batch.despawnPackets.Add(packet);
                }
            }
            else
            {
                if (player.isServer)
                    _playersManager.SendToServer(packet);
                else _playersManager.Send(player, packet);
            }
        }

        private SpawnID RestoreTarget(SpawnID id, PlayerID sender)
        {
            if (!_asServer || id.scope.Equals(sender))
                return id;
            return id.WithTarget(sender);
        }

        private readonly Dictionary<NetworkID, ulong> _spawnIdxByRoot = new();

        private readonly HashSet<NetworkID> _despawnedSinceFlush = new();
        private bool _spawnFlushDeferred;

        private readonly List<(PlayerID player, DisposableList<DespawnPacket> despawns)> _heldDespawns = new();
        private readonly List<NetworkID> _heldDespawnedIds = new();

        // Sends the tick's deferred spawns ahead of another reliable-ordered message. Queued
        // despawns stay queued: RPCs about to be flushed for those objects must still precede them.
        private void FlushDeferredSpawns()
        {
            if (!_spawnFlushDeferred)
                return;

            _heldDespawns.Clear();
            foreach (var (player, batch) in _spawnPackets)
            {
                if (batch.despawnPackets.Count > 0)
                    _heldDespawns.Add((player, batch.despawnPackets));
            }

            for (var i = 0; i < _heldDespawns.Count; i++)
            {
                var player = _heldDespawns[i].player;
                var batch = _spawnPackets[player];
                if (batch.spawnPackets.Count == 0)
                {
                    batch.spawnPackets.Dispose();
                    _spawnPackets.Remove(player);
                    continue;
                }

                batch.despawnPackets = DisposableList<DespawnPacket>.Create();
                _spawnPackets[player] = batch;
            }

            _heldDespawnedIds.Clear();
            _heldDespawnedIds.AddRange(_despawnedSinceFlush);

            FlushSpawnPackets();

            for (var i = 0; i < _heldDespawns.Count; i++)
            {
                var (player, despawns) = _heldDespawns[i];
                _spawnPackets[player] = new SpawnPacketBatch(_sceneId, DisposableList<SpawnPacket>.Create(), despawns);
            }

            for (var i = 0; i < _heldDespawnedIds.Count; i++)
                _despawnedSinceFlush.Add(_heldDespawnedIds[i]);

            _heldDespawns.Clear();
            _heldDespawnedIds.Clear();
        }

        // Batches carry all spawns before all despawns, so an id despawned earlier in this
        // flush window must be sent before it is spawned again.
        private void FlushIfRespawningDespawnedId(List<NetworkIdentity> spawned)
        {
            if (_despawnedSinceFlush.Count == 0)
                return;

            for (var i = 0; i < spawned.Count; i++)
            {
                var id = spawned[i].IsValid() ? spawned[i].id : null;
                if (id.HasValue && _despawnedSinceFlush.Contains(id.Value))
                {
                    FlushSpawnPackets();
                    return;
                }
            }
        }

        private SpawnID SendSpawnPacket(PlayerID player, GameObjectPrototype prototype,
            List<NetworkIdentity> spawned, bool batched, bool isAsync = false, bool borrowedPrototype = false)
        {
            if (batched && _asServer)
                FlushIfRespawningDespawnedId(spawned);

            ulong idx;
            if (batched && _asServer && spawned.Count > 0 && spawned[0].IsValid() && spawned[0].id.HasValue)
            {
                var rootId = spawned[0].id.Value;
                if (!_spawnIdxByRoot.TryGetValue(rootId, out idx))
                {
                    idx = _nextPacketIdx++;
                    _spawnIdxByRoot.Add(rootId, idx);
                }
            }
            else idx = _nextPacketIdx++;

            var spawnId = new SpawnID(idx, player, _playersManager.localPlayerId);
            if (_asServer && isAsync)
                isAsync = MoveObserversToAsyncPending(spawnId, player, spawned);
            var data = BitPackerPool.Get();

            try
            {
                if (player != _manager.localPlayer)
                {
                    for (var i = 0; i < spawned.Count; i++)
                    {
                        var identity = spawned[i];
                        identity.TriggerOnSerialize(data);
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                data.SetBitPosition(0);
            }

            bool bypassPool = _hasConfiguredPoolBypass && ShouldBypassConfiguredPool(spawned);

            var customData = default(BitData);
            if (data.positionInBits > 0)
                customData = new BitData(data);
            else
                data.Dispose();

            var packet = new SpawnPacket
            {
                sceneId = _sceneId,
                packetIdx = spawnId,
                bypassPool = bypassPool,
                isAsync = isAsync,
                prototype = prototype,
                localcache = spawned,
                customData = customData,
                borrowedPrototype = borrowedPrototype
            };

            if (batched)
            {
                if (!_spawnPackets.TryGetValue(player, out var batch))
                {
                    batch = new SpawnPacketBatch(
                        _sceneId,
                        DisposableList<SpawnPacket>.Create(),
                        DisposableList<DespawnPacket>.Create()
                    );
                    batch.spawnPackets.Add(packet);
                    _spawnPackets.Add(player, batch);
                }
                else
                {
                    batch.spawnPackets.Add(packet);
                }
            }
            else
            {
                if (player.isServer)
                    _playersManager.SendToServer(packet);
                else _playersManager.Send(player, packet);
                packet.Dispose();
                if (!(_asServer && isAsync))
                    _toCompleteNextFrame.Add(spawnId);
            }

            return spawnId;
        }

        private bool ShouldBypassConfiguredPool(List<NetworkIdentity> spawned)
        {
            for (var i = 0; i < spawned.Count; i++)
            {
                var identity = spawned[i];
                if (identity.IsNotValid() || identity.shouldBePooled)
                    continue;

                if (_manager.prefabResolver.TryGetPrefabData(identity.scopedPrefabId, out var prefabData) &&
                    prefabData.pooling.pooled)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Called before a gameobject is spawned.
        /// Both locally and for incoming remote spawns.
        /// </summary>
        public static event SpawnDelegate onPreSpawn;

        public void OnGameObjectCreated(GameObject obj, GameObject prefab)
        {
            if (obj.IsNotValid())
                return;

            if (!_asServer && _manager.isServer)
                return;

            if (obj.Section != _scene)
                return;

            if (!_manager.prefabResolver.TryGetPrefabData(prefab, _sceneId, out var data))
                return;

            NetworkManager.SetupPrefabInfo(obj, data.prefabId, data.pooling.pooled);

            if (!ShouldAutoSpawn(obj, false))
                return;

            InternalSpawn(obj);
        }

        private bool ShouldAutoSpawn(GameObject obj, bool isAsync)
        {
            if (!obj.TryGetComponent<NetworkIdentity>(out var identity))
                return true;

            return identity.ShouldAutoSpawnOnInstantiate(_manager, isAsync);
        }


        internal void InternalSpawn(GameObject gameObject, bool instantiateRemotelyAsync = false)
        {
            if (!isReadyToSpawn)
            {
                Debug.LogError("Failed to spawn object. Hierarchy module is not ready.\n" +
                                    "Use scene events to check when ready before spawning on client.");
                return;
            }

            if (gameObject.IsNotValid())
                return;

            if (!gameObject.TryGetComponent<NetworkIdentity>(out var id))
            {
                Debug.LogError($"Failed to spawn object '{gameObject.Name}'. No NetworkIdentity found.");
                return;
            }

            if (id.isSpawned || id.isDestroyingAsync)
                return;

            if (!id.isSetup)
            {
                Debug.LogError($"Failed to spawn object '{gameObject.Name}'. It has no prefab info, " +
                                    "so peers could not recreate it. Register its prefab in a NetworkPrefabs asset " +
                                    "(global or scene scoped) and instantiate it through SpawnProxy.");
                return;
            }

            if (!id.HasSpawnAuthority(_manager, _asServer))
            {
                Debug.LogError($"Spawn failed from for '{gameObject.Name}' due to lack of permissions.");
                return;
            }

            PlayerID scope = default;

            if (!_asServer)
            {
                if (!_playersManager.localPlayerId.HasValue)
                {
                    Debug.LogError($"Failed to spawn object '{gameObject.Name}'. No local player id found.");
                    return;
                }

                scope = _playersManager.localPlayerId.Value;
            }

            onPreSpawn?.Invoke(gameObject, false);

            var baseNid = new NetworkID(_nextId++, scope);
                SetupIdsLocally(id, ref baseNid);
            ApplyParentChange(id, id.parent, id.invertedPathToNearestParentArray, false, applyToTransform: false);

            if (!_asServer)
            {
                var children = ListPool<NetworkIdentity>.Instantiate();
                var prototype = HierarchyPool.GetFullPrototype(gameObject.Transform, children);
                SendSpawnPacket(default, prototype, children, false, instantiateRemotelyAsync);
            }
            else if (_scenePlayers.TryGetPlayersInScene(_sceneId, out var players))
            {
                if (instantiateRemotelyAsync)
                    ++_asyncVisibilityDepth;

                try
                {
                    var visible = ListPool<PlayerID>.Instantiate();
                    if (!instantiateRemotelyAsync && _asyncVisibilityDepth == 0 &&
                        _visibility.TryRefreshSpawnForAll(players, id, visible))
                    {
                        if (visible.Count > 0)
                            OnVisibleToPlayers(id.Transform, visible);
                    }
                    else
                    {
                        for (var i = 0; i < players.Count; i++)
                        {
                            var player = players[i];
                            _visibility.RefreshVisibilityForGameObject(player, id);
                        }
                    }

                    ListPool<PlayerID>.Destroy(visible);
                }
                finally
                {
                    if (instantiateRemotelyAsync)
                        --_asyncVisibilityDepth;
                }

                // Spawns of one tick go out as one batch per observer: the reliable window counts
                // messages, so a message per spawn stalls behind it on high-latency links. Anything
                // sent reliable-ordered before the tick's flush flushes these first (see
                // FlushDeferredSpawns), so nothing referencing the new objects can overtake them.
                _spawnFlushDeferred = true;
            }

            AutoAssignOwnership(id);
        }

        private static int _supressAutoOwner;

        public static void SupressAutoOwner()
        {
            ++_supressAutoOwner;
        }

        public static void ResumeAutoOwner()
        {
            --_supressAutoOwner;
            if (_supressAutoOwner < 0)
                _supressAutoOwner = 0;
        }

        private void AutoAssignOwnership(NetworkIdentity id)
        {
            bool shouldSupressAutoOwner = _supressAutoOwner > 0;

            if (shouldSupressAutoOwner)
                return;

            if (!id.ShouldClientGiveOwnershipOnSpawn(_manager))
                return;

            PlayersManager playersManager;

            switch (_asServer)
            {
                case true when _manager.isClient:
                    playersManager = _manager.GetModule<PlayersManager>(false);
                    break;
                case false:
                    playersManager = _playersManager;
                    break;
                default:
                    return;
            }

            if (playersManager.localPlayerId.HasValue)
                id.GiveOwnershipInternal(playersManager.localPlayerId.Value, false, true);
        }

        public static void GetComponentsInChildren(GameObject go, List<NetworkIdentity> list)
        {
            if (go.IsNotValid())
                return;

            // workaround for the fact that GetComponents clears the list
            var tmpList = ListPool<NetworkIdentity>.Instantiate();
            int startIdx = list.Count;
            go.GetComponents(tmpList);
            list.AddRange(tmpList);
            ListPool<NetworkIdentity>.Destroy(tmpList);

            if (list.Count <= startIdx)
                return;

            var identity = list[startIdx];
            var children = identity.directChildren;
            var dcount = children.Count;

            for (int j = 0; j < dcount; j++)
            {
                var child = children[j];
                if (child.IsNotValid())
                    continue;
                GetComponentsInChildren(child.GameObject, list);
            }
        }

        public void Despawn(GameObject gameObject, bool bypassPermissions = false, bool bypassBroadcast = false)
        {
            Despawn(gameObject, bypassPermissions, bypassBroadcast, false, 0f);
        }

        private bool _despawnDestroyAsync;

        internal void Despawn(GameObject gameObject, bool bypassPermissions, bool bypassBroadcast, bool destroyAsync,
            float msPerFrame)
        {
            var children = ListPool<NetworkIdentity>.Instantiate();
                GetComponentsInChildren(gameObject, children);

            if (children.Count == 0)
            {
                ListPool<NetworkIdentity>.Destroy(children);
                return;
            }

            int c = children.Count;
            for (int i = 0; i < c; i++)
            {
                if (!children[i].isSpawned)
                {
                    children.RemoveAt(i--);
                    --c;
                }
            }

            if (c == 0)
            {
                ListPool<NetworkIdentity>.Destroy(children);
                return;
            }
            if (!bypassPermissions &&
                !children[0].HasDespawnAuthority(_playersManager?.localPlayerId ?? default, _asServer))
            {
                Debug.LogError($"Despawn failed for '{gameObject.Name}' due to lack of permissions.");
                ListPool<NetworkIdentity>.Destroy(children);
                return;
            }

            NetworkID? localDespawnId = null;
            if (!_asServer && !bypassBroadcast)
            {
                localDespawnId = children[0].GetNetworkID(false) ?? children[0].id;
                if (localDespawnId.HasValue)
                    TrackPendingLocalDespawnEcho(localDespawnId.Value);
            }

            bool isHost = IsServerHost();

            // Try to despawn the object properly if despawn was on the same tick (by first calling OnSpawned)
            {
                for (var i = 0; i < c; i++)
                    CompletePendingSpawnsFor(children[i], isHost);
            }

            bool wasDestroyAsync = _despawnDestroyAsync;
            _despawnDestroyAsync = destroyAsync;

            if (_asServer)
            {
                    _visibility.ClearVisibilityForGameObject(children[0]);

                {
                    for (var i = 0; i < c; i++)
                    {
                        var child = children[i];

                        TriggerDespawnEvent(child, child.shouldBePooled);
                    }
                }

                {
                    // RPCs already queued for these identities must reach observers before the
                    // despawn. Without any, the despawn rides in this tick's spawn batch, unless
                    // one of its ids is spawned again first (see SendSpawnPacket).
                    for (var i = 0; i < c; i++)
                    {
                        var despawnedId = children[i].id;
                        if (despawnedId.HasValue)
                            _despawnedSinceFlush.Add(despawnedId.Value);
                    }

                    if (_manager.HasPendingBatchedRPCs())
                    {
                        _manager.FlushBatchedRPCs();
                        FlushSpawnPackets();
                    }
                }
            }
            else if (!bypassBroadcast)
            {
                for (var i = 0; i < c; i++)
                {
                    var child = children[i];

                    TriggerDespawnEvent(child, child.shouldBePooled);
                }

                _manager.FlushBatchedRPCs();
                if (localDespawnId.HasValue)
                    SendDespawnPacket(default, localDespawnId.Value, false);
            }
            else
            {
                for (var i = 0; i < c; i++)
                {
                    var child = children[i];

                    TriggerDespawnEvent(child, child.shouldBePooled);
                }
            }

            _despawnDestroyAsync = wasDestroyAsync;

            {
                for (var i = 0; i < c; i++)
                {
                    var child = children[i];

                    UnregisterIdentity(child);

                    if (child.shouldBePooled)
                        child.ResetIdentity();
                }
            }

            var pair = new PoolPair(_scenePool, _prefabsPool);
            HierarchyPool.PutBackInPool(pair, gameObject, false, destroyAsync, msPerFrame);

            ListPool<NetworkIdentity>.Destroy(children);
        }

        private void TrackPendingLocalDespawnEcho(NetworkID identityId)
        {
            if (_pendingLocalDespawnEchoes.isDisposed)
                _pendingLocalDespawnEchoes = DisposableList<NetworkID>.Create(1);
            if (!_pendingLocalDespawnEchoes.Contains(identityId))
                _pendingLocalDespawnEchoes.Add(identityId);
        }

        private void SetupIdsLocally(NetworkIdentity root, ref NetworkID baseNid)
        {
            bool isHost = IsServerHost();
            using var siblings = DisposableList<NetworkIdentity>.Create(16);
            root.GetComponents(siblings.list);

            // handle root
            for (var i = 0; i < siblings.Count; i++)
            {
                var sibling = siblings[i];
                sibling.SetID(new NetworkID(baseNid, (uint)i));
                sibling.SetIdentity(_manager, this, _sceneId, _asServer, isHost);
                RegisterIdentity(sibling, true);
            }

            // update next id
            _nextId += (uint)siblings.list.Count;
            baseNid = new NetworkID(_nextId, baseNid.scope);

            // handle children
            if (root.directChildren == null)
                return;

            for (var i = 0; i < root.directChildren.Count; i++)
            {
                SetupIdsLocally(root.directChildren[i], ref baseNid);
            }
        }

        public NetworkID ReserveNetworkID()
        {
            if (_asServer)
                return new NetworkID(_nextId++, default);
            return new NetworkID(_nextId++, _playersManager.localPlayerId ?? default);
        }

        /// <summary>
        /// Reserves <paramref name="count"/> consecutive network IDs and returns the first one.
        /// The others are <c>new NetworkID(first, offset)</c> for offsets below <paramref name="count"/>.
        /// </summary>
        public NetworkID ReserveNetworkIDs(int count)
        {
            if (count <= 0)
                throw new ArgumentOutOfRangeException(nameof(count));

            var first = ReserveNetworkID();
            _nextId += (ulong)(count - 1);
            return first;
        }

        private void SpawnSceneObject(List<NetworkIdentity> children)
        {
            bool isHost = IsServerHost();

            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (child.isSceneObject)
                {
                    var id = new NetworkID(default, _nextId++);
                    child.SetID(id);
                    if (_asServer)
                    {
                        child.SetIdentity(_manager, this, _sceneId, _asServer, isHost);
                        RegisterIdentity(child, true);
                    }
                }
            }
        }

        private static bool SamePrototype(in GameObjectPrototype a, in GameObjectPrototype b)
        {
            if (a.framework.list != null && ReferenceEquals(a.framework.list, b.framework.list) &&
                ReferenceEquals(a.path, b.path))
                return true;

            if (a.position != b.position || a.rotation != b.rotation || a.scale != b.scale ||
                !Nullable.Equals(a.parentID, b.parentID) || a.defaultParentSiblingIndex != b.defaultParentSiblingIndex)
                return false;

            if (!SameInts(a.path, b.path))
                return false;

            var fa = a.framework;
            var fb = b.framework;
            if (fa.list != null && ReferenceEquals(fa.list, fb.list))
                return true;

            if (fa.Count != fb.Count)
                return false;

            for (var i = 0; i < fa.Count; i++)
            {
                var pa = fa[i];
                var pb = fb[i];
                if (!pa.pid.Equals(pb.pid) || !pa.id.Equals(pb.id) || pa.childCount.value != pb.childCount.value ||
                    pa.isActive != pb.isActive || !pa.localTransform.Equals(pb.localTransform) ||
                    !SameInts(pa.inversedRelativePath, pb.inversedRelativePath))
                    return false;
            }

            return true;
        }

        private static bool SameInts(int[] a, int[] b)
        {
            int la = a?.Length ?? 0;
            int lb = b?.Length ?? 0;
            if (la != lb)
                return false;
            for (var i = 0; i < la; i++)
            {
                if (a![i] != b![i])
                    return false;
            }

            return true;
        }

        private static bool SameBatch(in SpawnPacketBatch a, in SpawnPacketBatch b)
        {
            var sa = a.spawnPackets;
            var sb = b.spawnPackets;
            if (sa.Count != sb.Count)
                return false;

            for (var i = 0; i < sa.Count; i++)
            {
                var pa = sa[i];
                var pb = sb[i];
                if (!pa.packetIdx.SameWire(pb.packetIdx) || pa.isAsync != pb.isAsync || pa.bypassPool != pb.bypassPool ||
                    !pa.customData.Equals(pb.customData) || !SamePrototype(pa.prototype, pb.prototype))
                    return false;
            }

            var da = a.despawnPackets;
            var db = b.despawnPackets;
            if (da.Count != db.Count)
                return false;

            for (var i = 0; i < da.Count; i++)
            {
                if (!da[i].parentId.Equals(db[i].parentId) || da[i].destroyAsync != db[i].destroyAsync)
                    return false;
            }

            return true;
        }

        private readonly List<(PlayerID first, List<PlayerID> members)> _batchGroups = new();

        /// <summary>
        /// Players whose spawn batch could not be sent (e.g. larger than the transport can fragment).
        /// They never received those spawns and nothing resends them, so they are out of sync for
        /// good: they get no further spawn batches and are kicked at the end of
        /// <see cref="PostNetworkMessages"/>. Kicking inside the flush would re-enter spawn and
        /// visibility code from whatever user call triggered it.
        /// </summary>
        private readonly HashSet<PlayerID> _spawnFlushFailedPlayers = new();
        private readonly List<PlayerID> _spawnFlushFailedScratch = new();

        private void FlushSpawnPackets()
        {
            _spawnFlushDeferred = false;
            _spawnIdxByRoot.Clear();
            _despawnedSinceFlush.Clear();

            if (_spawnPackets.Count == 0)
            {
                ClearPrototypeCache();
                return;
            }

            // Whatever happens below, the queued batches must be released and cleared. Leaving them
            // queued after a failed send makes every later flush fail again with a bigger batch.
            try
            {
                foreach (var (player, batch) in _spawnPackets)
                {
                    if (player.isServer || _spawnFlushFailedPlayers.Contains(player))
                        continue;

                    bool grouped = false;
                    for (var g = 0; g < _batchGroups.Count && !grouped; g++)
                    {
                        var group = _batchGroups[g];
                        if (SameBatch(_spawnPackets[group.first], batch))
                        {
                            group.members.Add(player);
                            grouped = true;
                        }
                    }

                    if (!grouped)
                    {
                        var members = ListPool<PlayerID>.Instantiate();
                        members.Add(player);
                        _batchGroups.Add((player, members));
                    }
                }

                for (var g = 0; g < _batchGroups.Count; g++)
                {
                    var (first, members) = _batchGroups[g];
                    var batch = _spawnPackets[first];
                    try
                    {
                        if (members.Count == 1)
                            _playersManager.Send(first, batch);
                        else
                            _playersManager.Send(members, batch);
                    }
                    catch (Exception e)
                    {
                        // Swallowed on purpose: the exception would otherwise abort the host code
                        // that triggered this flush (a spawn, despawn or parent change) half-way.
                        // For a group send the exception does not say which members got the batch,
                        // so the whole group is treated as failed.
                        for (var m = 0; m < members.Count; m++)
                            _spawnFlushFailedPlayers.Add(members[m]);

                        Debug.LogError($"Failed to send spawn batch ({batch.spawnPackets.Count} spawns, {batch.despawnPackets.Count} despawns) " +
                            $"in scene {_sceneId} to {string.Join(", ", members)}. " +
                            $"These players are missing objects and will be kicked. Error: {e.Message}");
                    }
                }

                foreach (var (player, batch) in _spawnPackets)
                {
                    int count = batch.spawnPackets.Count;
                    bool failed = _spawnFlushFailedPlayers.Contains(player);

                    if (player.isServer)
                    {
                        _playersManager.SendToServer(batch);
                    }
                    else
                    {
                        for (var i = 0; i < count; i++)
                        {
                            var packet = batch.spawnPackets[i];

                            // Marked sent even on failure so ExpireTimedOutAsyncObservers can clean it up.
                            if (packet.isAsync &&
                                _pendingAsyncObservers.TryGetValue(packet.packetIdx, out var pendingAsync))
                                pendingAsync.sent = true;

                            if (failed || (_asServer && packet.isAsync))
                                continue;

                            if (packet.localcache != null)
                            {
                                for (var j = 0; j < packet.localcache.Count; j++)
                                {
                                    var piece = packet.localcache[j];
                                    if (piece.IsNotValid()) continue;
                                    var pieceid = piece.id;
                                    if (!pieceid.HasValue) continue;
                                    onSentSpawnPacket?.Invoke(player, _sceneId, pieceid.Value);
                                }
                            }
                            else if (packet.prototype.framework.Count > 0)
                            {
                                for (var j = 0; j < packet.prototype.framework.Count; j++)
                                {
                                    var piece = packet.prototype.framework[j];
                                    onSentSpawnPacket?.Invoke(player, _sceneId, piece.id);
                                }
                            }
                        }
                    }

                    if (failed)
                        continue;

                    for (var i = 0; i < count; i++)
                    {
                        var packet = batch.spawnPackets[i];
                        if (!(_asServer && packet.isAsync))
                            _toCompleteNextFrame.Add(packet.packetIdx);
                    }
                }
            }
            finally
            {
                for (var g = 0; g < _batchGroups.Count; g++)
                    ListPool<PlayerID>.Destroy(_batchGroups[g].members);
                _batchGroups.Clear();

                foreach (var pair in _spawnPackets)
                {
                    try
                    {
                        pair.Value.Dispose();
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                }

                _spawnPackets.Clear();
                ClearPrototypeCache();
            }
        }

        private void KickPlayersWithFailedSpawnFlush()
        {
            if (_spawnFlushFailedPlayers.Count == 0)
                return;

            _spawnFlushFailedScratch.Clear();
            _spawnFlushFailedScratch.AddRange(_spawnFlushFailedPlayers);
            _spawnFlushFailedPlayers.Clear();

            for (var i = 0; i < _spawnFlushFailedScratch.Count; i++)
            {
                var player = _spawnFlushFailedScratch[i];

                // Another scene's hierarchy may have kicked them already this frame.
                if (!_asServer || !_playersManager.IsPlayerConnected(player))
                    continue;

                Debug.LogError($"Kicking {player}: a spawn batch could not be sent to them, so their world is out of sync.");

                try
                {
                    _playersManager.KickPlayer(player);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }

            _spawnFlushFailedScratch.Clear();
        }

        public void PreNetworkMessages()
        {
            _manager.FlushBatchedRPCs();
        }

        public void PostNetworkMessages()
        {
            RevertUnauthorizedParentChanges();
            RetryCollateralCancelledSpawns();
            FlushHeldAsyncSpawnReadies();
            ExpireTimedOutAsyncObservers();
            FlushSpawnPackets();
            SendDelayedObserverEvents();
            TriggerSpawnSentEvents();
            _manager.FlushBatchedRPCs();
            onPreFinishSpawn?.Invoke(_sceneId);
            SendDelayedCompleteSpawns();
            SpawnDelayedIdentities();
            KickPlayersWithFailedSpawnFlush();
        }

        private void TriggerSpawnSentEvents()
        {
            if (_toSpawnNextFrame.Count == 0)
                return;

            var snapshot = ListPool<NetworkIdentity>.Instantiate();
            snapshot.AddRange(_toSpawnNextFrame);

            for (var i = 0; i < snapshot.Count; i++)
            {
                var nid = snapshot[i];
                if (nid.IsNotValid() || !nid.isSpawned)
                    continue;
                nid.TriggerOnSpawnSent();
            }

            ListPool<NetworkIdentity>.Destroy(snapshot);
        }

        private void CompletePendingSpawnsFor(NetworkIdentity toSpawn, bool isHost)
        {
            if (_toSpawnNextFrame.Remove(toSpawn))
            {
                if (toSpawn.IsNotValid() || !toSpawn.isSpawned)
                    return;

                toSpawn.TriggerSpawnEvent(_asServer);

                if (_asServer && isHost)
                {
                    toSpawn.SetIsSpawned(true, false);
                    toSpawn.TriggerSpawnEvent(false);
                }

                onIdentityAdded?.Invoke(toSpawn);
            }
        }

        private readonly Dictionary<(NetworkIdentity nid, bool isSpawner), List<PlayerID>> _observerBatches = new();
        private readonly List<(NetworkIdentity nid, bool isSpawner)> _observerBatchOrder = new();

        private void SendDelayedObserverEvents()
        {
            int count = _triggerLateObserverAdded.Count;
            if (count == 0)
                return;

            if (count == 1)
            {
                var single = _triggerLateObserverAdded[0];
                _triggerLateObserverAdded.Clear();
                if (single.nid.IsValid() && single.nid.isSpawned)
                {
                    single.nid.TriggerOnObserverAdded(single.player, single.isSpawner);
                    onLateObserverAdded?.Invoke(single.player, single.nid);
                }
                return;
            }

            // A spawn queues all of its observers back to back: reuse the previous entry's group
            // instead of a dictionary lookup per (identity, observer).
            NetworkIdentity lastNid = null;
            bool lastSpawner = false;
            List<PlayerID> lastPlayers = null;

            for (var i = 0; i < count; i++)
            {
                var entry = _triggerLateObserverAdded[i];
                if (lastPlayers != null && ReferenceEquals(entry.nid, lastNid) && entry.isSpawner == lastSpawner)
                {
                    lastPlayers.Add(entry.player);
                    continue;
                }

                if (entry.nid.IsNotValid() || !entry.nid.isSpawned)
                    continue;

                var key = (entry.nid, entry.isSpawner);
                if (!_observerBatches.TryGetValue(key, out var players))
                {
                    players = ListPool<PlayerID>.Instantiate();
                    _observerBatches.Add(key, players);
                    _observerBatchOrder.Add(key);
                }

                players.Add(entry.player);
                lastNid = entry.nid;
                lastSpawner = entry.isSpawner;
                lastPlayers = players;
            }

            _triggerLateObserverAdded.Clear();

            for (var g = 0; g < _observerBatchOrder.Count; g++)
            {
                var key = _observerBatchOrder[g];
                var players = _observerBatches[key];
                if (key.nid.IsValid() && key.nid.isSpawned)
                {
                    key.nid.TriggerOnObserversAdded(players, key.isSpawner);
                    for (var i = 0; i < players.Count; i++)
                        onLateObserverAdded?.Invoke(players[i], key.nid);
                }

                ListPool<PlayerID>.Destroy(players);
            }

            _observerBatches.Clear();
            _observerBatchOrder.Clear();
        }

        private readonly Dictionary<SpawnID, List<PlayerID>> _completeTargets = new();
        private readonly List<SpawnID> _completeOrder = new();

        private void SendDelayedCompleteSpawns()
        {
            if (_toCompleteNextFrame.Count == 0)
                return;

            if (!_asServer)
            {
                if (_toCompleteNextFrame.Count == 1)
                {
                    _playersManager.SendToServer(new FinishSpawnPacket
                    {
                        sceneId = _sceneId,
                        packetIdx = _toCompleteNextFrame[0]
                    });
                }
                else
                {
                    using var ids = DisposableList<SpawnID>.Create(_toCompleteNextFrame.Count);
                    for (var i = 0; i < _toCompleteNextFrame.Count; i++)
                        ids.Add(_toCompleteNextFrame[i]);

                    _playersManager.SendToServer(new FinishSpawnPacketBatch
                    {
                        sceneId = _sceneId,
                        packetIds = ids
                    });
                }

                _toCompleteNextFrame.Clear();
                return;
            }

            for (var i = 0; i < _toCompleteNextFrame.Count; i++)
            {
                var toComplete = _toCompleteNextFrame[i];
                var key = toComplete.WithTarget(default);
                if (!_completeTargets.TryGetValue(key, out var targets))
                {
                    targets = ListPool<PlayerID>.Instantiate();
                    _completeTargets.Add(key, targets);
                    _completeOrder.Add(key);
                }

                targets.Add(toComplete.target);

                if (_readyAsyncObservers.Count > 0)
                    _readyAsyncObservers.Remove(toComplete);
            }

            if (_completeOrder.Count == 1)
            {
                var key = _completeOrder[0];
                var targets = _completeTargets[key];
                var packet = new FinishSpawnPacket
                {
                    sceneId = _sceneId,
                    packetIdx = key
                };

                if (targets.Count == 1)
                    _playersManager.Send(targets[0], packet);
                else
                    _playersManager.Send(targets, packet);
                ListPool<PlayerID>.Destroy(targets);
            }
            else
            {
                // Batch consecutive keys targeting the exact same player set into one FinishSpawnPacketBatch.
                int i = 0;
                while (i < _completeOrder.Count)
                {
                    var firstTargets = _completeTargets[_completeOrder[i]];
                    int runEnd = i + 1;
                    while (runEnd < _completeOrder.Count &&
                           PlayerListsEqual(firstTargets, _completeTargets[_completeOrder[runEnd]]))
                    {
                        runEnd++;
                    }

                    int runLen = runEnd - i;
                    if (runLen == 1)
                    {
                        var packet = new FinishSpawnPacket
                        {
                            sceneId = _sceneId,
                            packetIdx = _completeOrder[i]
                        };
                        if (firstTargets.Count == 1)
                            _playersManager.Send(firstTargets[0], packet);
                        else
                            _playersManager.Send(firstTargets, packet);
                    }
                    else
                    {
                        using var ids = DisposableList<SpawnID>.Create(runLen);
                        for (int k = i; k < runEnd; k++)
                            ids.Add(_completeOrder[k]);

                        var batch = new FinishSpawnPacketBatch
                        {
                            sceneId = _sceneId,
                            packetIds = ids
                        };
                        if (firstTargets.Count == 1)
                            _playersManager.Send(firstTargets[0], batch);
                        else
                            _playersManager.Send(firstTargets, batch);
                    }

                    for (int k = i; k < runEnd; k++)
                        ListPool<PlayerID>.Destroy(_completeTargets[_completeOrder[k]]);

                    i = runEnd;
                }
            }

            _completeTargets.Clear();
            _completeOrder.Clear();
            _toCompleteNextFrame.Clear();
        }

        private static bool PlayerListsEqual(List<PlayerID> a, List<PlayerID> b)
        {
            int count = a.Count;
            if (count != b.Count)
                return false;
            for (int i = 0; i < count; i++)
            {
                if (a[i] != b[i])
                    return false;
            }
            return true;
        }

        private void CatchupClient(PlayerID playerId)
        {
            HashSet<NetworkIdentity> hostViewRoots = null;
            if (_playersManager.keepsHostView)
                hostViewRoots = HashSetPool<NetworkIdentity>.Instantiate();

            for (var i = 0; i < _spawnedIdentities.Count; i++)
            {
                var identity = _spawnedIdentities[i];
                if (ReferenceEquals(identity, null))
                    continue;

                if (!identity.isSpawned)
                    continue;

                if (identity.IsSpawned(false))
                    continue;

                if (!identity.id.HasValue)
                    continue;

                if (_toSpawnNextFrame.Contains(identity))
                    continue;

                identity.SetIsSpawned(true, false);
                identity.TriggerEarlySpawnEvent(false);

                onSentSpawnPacket?.Invoke(playerId, _sceneId, identity.id.Value);

                if (identity.TryAddObserver(playerId))
                {
                    onObserverAdded?.Invoke(playerId, identity);
                    identity.TriggerOnPreObserverAdded(playerId, false);
                    _triggerLateObserverAdded.Add(new PlayerNid { player = playerId, nid = identity, isSpawner = false });
                }

                identity.TriggerSpawnEvent(false);
                onIdentityAdded?.Invoke(identity);

                if (hostViewRoots != null)
                {
                    var root = identity.GetRootIdentity();
                    if (root.IsValid())
                        hostViewRoots.Add(root);
                }
            }

            if (hostViewRoots == null)
                return;

            foreach (var root in hostViewRoots)
            {
                if (root.IsValid())
                    SpawnForHostView(playerId, root);
            }

            HashSetPool<NetworkIdentity>.Destroy(hostViewRoots);

            if (!_spawnPackets.Remove(PlayerID.hostView, out var batch))
                return;

            try
            {
                _playersManager.Send(PlayerID.hostView, batch);

                for (var i = 0; i < batch.spawnPackets.Count; i++)
                    _toCompleteNextFrame.Add(batch.spawnPackets[i].packetIdx);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                batch.Dispose();
            }
        }

        private void SpawnForHostView(PlayerID observer, NetworkIdentity root)
        {
            var children = ListPool<NetworkIdentity>.Instantiate();

            if (HierarchyPool.TryGetPrototype(root.Transform, observer, children, out var prototype))
                SendSpawnPacket(PlayerID.hostView, prototype, children, true);
            else ListPool<NetworkIdentity>.Destroy(children);
        }

        private bool IsServerHost()
        {
            if (!_asServer)
                return false;

            if (_manager.TryGetModule<HierarchyFactory>(false, out var factory) &&
                factory.TryGetHierarchy(_sceneId, out var other))
            {
                return other._isPlayerReady;
            }

            return false;
        }

        private void SpawnDelayedIdentities()
        {
            bool isHost = IsServerHost();

            // swap buffers to avoid editing while iterating
            var actual = _toSpawnNextFrame;
            _toSpawnNextFrame = _toSpawnNextFrameBuffer;
            _toSpawnNextFrameBuffer = actual;

            // trigger spawn events
            foreach (var toSpawn in actual)
            {
                if (toSpawn.IsNotValid() || !toSpawn.isSpawned) continue;

                toSpawn.TriggerSpawnEvent(_asServer);

                if (_asServer && isHost)
                {
                    toSpawn.SetIsSpawned(true, false);
                    toSpawn.TriggerSpawnEvent(false);
                }

                onIdentityAdded?.Invoke(toSpawn);
            }

            actual.Clear();
        }

        public static void SetLocalPosAndRot(Transform t, Float3 pos, Quaternion rot, Float3 scale)
        {
            var cc = t.GameObject.GetComponent<CharacterController>();
            bool wasCCEnabled = cc.IsValid() && cc.Enabled;

            if (wasCCEnabled)
                cc.Enabled = false;

            t.SetLocalPositionAndRotation(pos, rot);
            t.LocalScale = scale;

            if (t.GameObject.TryGetComponent<Rigidbody3D>(out var rb))
            {
                rb.MovePosition(t.Position);
                rb.MoveRotation(t.Rotation);
            }


            if (wasCCEnabled)
                cc.Enabled = true;
        }

        /// <summary>
        /// Creates a new GameObject instance based on the provided prototype and optionally associates it with a list of network identities.
        /// This method handles initializing the GameObject's position, rotation, scale, and parenting. If activation conditions are met,
        /// the created GameObject is activated before being returned.
        /// </summary>
        /// <param name="prototype">The prototype containing the configuration details for the GameObject to be created.</param>
        /// <param name="createdNids">An optional list of NetworkIdentity objects that will be associated with the created GameObject. Can be null.</param>
        /// <returns>The newly created GameObject configured according to the given prototype, or null if creation fails.</returns>
        public GameObject CreatePrototype(GameObjectPrototype prototype, List<NetworkIdentity> createdNids)
        {
            var pair = new PoolPair(_scenePool, _prefabsPool);

            if (!HierarchyPool.TryBuildPrototype(pair, prototype, createdNids, out var result, out var shouldActivate))
                return null;

            return FinalizePrototypeInstance(result, prototype, shouldActivate);
        }

        private static bool HaveMatchingNetworkFramework(GameObjectPrototype expected, GameObjectPrototype actual)
        {
            if (expected.framework.Count != actual.framework.Count)
                return false;

            for (var i = 0; i < expected.framework.Count; i++)
            {
                var a = expected.framework[i];
                var b = actual.framework[i];
                if (!a.pid.Equals(b.pid) || a.childCount != b.childCount ||
                    !HaveMatchingPath(a.inversedRelativePath, b.inversedRelativePath))
                    return false;
            }
            return true;
        }

        private static bool HaveMatchingPath(int[] a, int[] b)
        {
            int aLength = a?.Length ?? 0;
            int bLength = b?.Length ?? 0;
            if (aLength != bLength)
                return false;

            for (var i = 0; i < aLength; i++)
            {
                if (a![i] != b![i])
                    return false;
            }
            return true;
        }

        private static readonly HashSet<int> _reportedAsyncShapeMismatches = new();

        private static void ReportAsyncShapeMismatch(GameObject prefab, GameObject instance, string mismatch)
        {
            if (prefab.IsNotValid() || !_reportedAsyncShapeMismatches.Add(prefab.GetHashCode()))
                return;

            Debug.LogError($"`InstantiateAsync` could not network-spawn prefab `{prefab.Name}` because its NetworkIdentity hierarchy changed during asynchronous instantiation ({mismatch}). " +
                "Do not add, remove, destroy, reparent, reorder, or rename NetworkIdentity objects in OnAddedToScene. Perform network hierarchy changes after spawning, or use regular Instantiate.");
        }

        private GameObject CreateUnpooledPrototype(GameObjectPrototype prototype, List<NetworkIdentity> createdNids)
        {
            if (prototype.framework.Count == 0)
                return null;

            var poolRoot = _scene.Instance.Create(_scene, "[Networking] Unpooled Prototype Pieces");
            poolRoot.HideFlags = HideFlags.HideAndDontSave;
            poolRoot.Enabled = false;
            var temporaryPool = new HierarchyPool(poolRoot.Transform, _manager.prefabResolver, true);

            try
            {
                var pair = new PoolPair(_scenePool, temporaryPool, temporaryPool);
                if (!HierarchyPool.TryBuildPrototype(pair, prototype, createdNids, out var result,
                        out var shouldActivate))
                    return null;

                if (createdNids != null)
                {
                    for (var i = 0; i < createdNids.Count; i++)
                    {
                        var identity = createdNids[i];
                        if (identity.IsNotValid() || identity.prefabId < 0)
                            continue;
                        identity.PreparePrefabInfo(identity.scopedPrefabId, identity.componentIndex, false, false);
                    }
                }

                result = FinalizePrototypeInstance(result, prototype, shouldActivate);
                var actual = HierarchyPool.GetFullPrototype(result.Transform, null, true);
                bool shapeMatches = HaveMatchingNetworkFramework(prototype, actual);
                actual.Dispose();
                if (!shapeMatches)
                {
                    var prefabId = prototype.framework[0].pid.prefabId;
                    if (_manager.prefabResolver.TryGetPrefabData(prefabId, out var prefabData))
                        ReportAsyncShapeMismatch(prefabData.prefab, result,
                            "the NetworkIdentity framework changed when the instance was activated");
                    else
                        Debug.LogError("`InstantiateAsync` could not apply a spawn packet because its NetworkIdentity framework changed when the instance was activated.");
                    createdNids?.Clear();
                    SpawnProxy.DestroyDirectly(result);
                    return null;
                }

                return result;
            }
            finally
            {
                temporaryPool.Dispose();
            }
        }

        private GameObject FinalizePrototypeInstance(GameObject result, GameObjectPrototype prototype,
            bool shouldActivate)
        {

            var resultTrs = result.Transform;
            result.Transform.SetParent(null, false);

            if (prototype.parentID.HasValue)
            {
                if (TryGetIdentity(prototype.parentID.Value, out var parent))
                {
                    result.Transform.SetParent(parent.Transform, false);
                    if (result.TryGetComponent<NetworkIdentity>(out var nid))
                        ApplyParentChange(nid, parent, prototype.path, false);
                    SetLocalPosAndRot(resultTrs, prototype.position, prototype.rotation, prototype.scale);
                }
                else
                {
                    if (result.Section != _scene)
                    {
                        try
                        {
                            result.MoveTo(_scene);
                        }
                        catch (Exception e)
                        {
                            Debug.LogException(e);
                        }
                    }

                    Debug.LogError($"Failed to find parent for '{result.Name}' with id '{prototype.parentID}'.");
                }
            }
            else if (prototype.defaultParentSiblingIndex.HasValue &&
                     result.TryGetComponent<NetworkIdentity>(out var nid) && nid.defaultParent.IsValid())
            {
                result.Transform.SetParent(nid.defaultParent, false);
                result.Transform.SetSiblingIndex(prototype.defaultParentSiblingIndex.Value);
                SetLocalPosAndRot(resultTrs, prototype.position, prototype.rotation, prototype.scale);
            }
            else
            {
                if (result.Section != _scene)
                {
                    try
                    {
                        result.MoveTo(_scene);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                }
                SetLocalPosAndRot(resultTrs, prototype.position, prototype.rotation, prototype.scale);
            }

            if (shouldActivate && !result.Enabled)
                result.Enabled = true;

            return result;
        }

        HashSet<NetworkIdentity> _toSpawnNextFrame = new HashSet<NetworkIdentity>();
        HashSet<NetworkIdentity> _toSpawnNextFrameBuffer = new HashSet<NetworkIdentity>();

        readonly List<SpawnID> _toCompleteNextFrame = new List<SpawnID>();

        /// <summary>
        /// For manual spawning of identities with custom spawn data.
        /// Custom data is deserialized after identity setup and before early-spawn callbacks.
        /// After this call, you should call <see cref="ManualFinalizeSpawn(NetworkIdentity)"/> to finalize the spawning.
        /// This needs to be called manually on all conserned clients.
        /// </summary>
        public void ManualEarlySpawn(NetworkIdentity identity, NetworkID id, BitData customData = default)
        {
            AddSpawnedIdentity(identity);
            _spawnedIdentitiesMap.Add(id, identity);

            bool isHost = IsServerHost();

            identity.isManualSpawn = true;
            identity.SetID(id);
            identity.SetIdentity(_manager, this, _sceneId, _asServer, isHost);

            if (customData.bitLength > 0 && customData.packer != null)
            {
                using var scope = customData.AutoScope();
                identity.TriggerOnDeserialize(customData.packer);
            }

            identity.TriggerEarlySpawnEvent(_asServer);
            if (isHost) identity.TriggerEarlySpawnEvent(false);

            onEarlyIdentityAdded?.Invoke(identity);
        }

        /// <summary>
        /// For manual despawning of identities.
        /// </summary>
        public void ManualDespawn(NetworkIdentity identity)
        {
            if (_asServer)
            {
                var observersCopy = ListPool<PlayerID>.Instantiate();
                observersCopy.AddRange(identity.observers);
                for (var i = 0; i < observersCopy.Count; i++)
                    ManualRemoveObserver(identity, observersCopy[i]);
                ListPool<PlayerID>.Destroy(observersCopy);
            }
            else if (!identity.IsSpawned(false))
            {
                // Clients mirror server-driven manual spawns; an identity the client never
                // spawned has nothing to tear down.
                return;
            }

            TriggerDespawnEvent(identity);
            UnregisterIdentity(identity);

            identity.SetIsSpawned(false, false);
            onIdentityRemoved?.Invoke(identity);
        }

        /// <summary>
        /// For manual finalization of spawning an identity.
        /// This needs to be called manually on all conserned clients.
        /// </summary>
        public void ManualFinalizeSpawn(NetworkIdentity identity)
        {
            bool isHost = IsServerHost();

            identity.TriggerOnSpawnReceived();

            identity.TriggerSpawnEvent(_asServer);
            if (isHost) identity.TriggerSpawnEvent(false);

            onIdentityAdded?.Invoke(identity);
        }

        /// <summary>
        /// For manual spawning on clients that already know the owner of what they spawn.
        /// Call it between <see cref="ManualEarlySpawn"/> and <see cref="ManualFinalizeSpawn(NetworkIdentity)"/>
        /// so spawn callbacks see the owner, as they do for regular spawns. It only changes this
        /// client's view; ownership updates from the server keep applying. Servers use GiveOwnership.
        /// </summary>
        public void ManualSetOwner(NetworkIdentity identity, PlayerID? owner)
        {
            if (_asServer)
                return;

            if (_manager.TryGetModule<GlobalOwnershipModule>(false, out var ownership))
                ownership.ApplyManualOwner(identity, owner);
        }

        /// <summary>
        /// Once the identity is created, you should call this method to refresh visibility for all players in the scene.
        /// This will send visibility updates to all players in the scene.
        /// </summary>
        public void ManualAddObserver(NetworkIdentity identity, PlayerID player)
        {
            if (!_asServer)
                return;

            if (identity.TryAddObserver(player))
            {
                onObserverAdded?.Invoke(player, identity);
                identity.TriggerOnPreObserverAdded(player, true);


                identity.TriggerOnObserverAdded(player, true);
                onLateObserverAdded?.Invoke(player, identity);

                if (identity.id.HasValue)
                    onSentSpawnPacket?.Invoke(player, _sceneId, identity.id.Value);
            }
        }

        /// <summary>
        /// Manually remove an observer from the identity.
        /// </summary>
        public void ManualRemoveObserver(NetworkIdentity identity, PlayerID player)
        {
            if (!_asServer)
                return;

            if (!HasActiveAsyncObserverState)
            {
                if (identity.TryRemoveObserver(player))
                {
                    ClearPendingLateObserverAdded(player, identity);
                    identity.TriggerOnObserverRemoved(player);
                    onObserverRemoved?.Invoke(player, identity);
                }
                return;
            }

            var identities = ListPool<NetworkIdentity>.Instantiate();
            var cancelledRoots = ListPool<NetworkIdentity>.Instantiate();
            var confirmedRemoved = ListPool<NetworkIdentity>.Instantiate();
            var failedRoots = ListPool<NetworkIdentity>.Instantiate();
            identity.GameObject.GetComponents(identities);
            ConsumeFailedAsyncObserverRoots(player, identities, failedRoots);
            RemovePendingAsyncObservers(player, identities, null, cancelledRoots, confirmedRemoved);

            bool identityHandled = false;
            for (var i = 0; i < cancelledRoots.Count; i++)
            {
                var root = cancelledRoots[i];
                if (root.IsNotValid())
                    continue;
                identityHandled |= identity.Transform.IsChildOf(root.Transform);
                SendDespawnPacket(player, root, false);
            }
            for (var i = 0; i < failedRoots.Count; i++)
            {
                var root = failedRoots[i];
                if (root.IsValid())
                    identityHandled |= identity.Transform.IsChildOf(root.Transform);
            }

            ListPool<NetworkIdentity>.Destroy(identities);
            ListPool<NetworkIdentity>.Destroy(cancelledRoots);
            ListPool<NetworkIdentity>.Destroy(failedRoots);

            for (var i = 0; i < confirmedRemoved.Count; i++)
            {
                var removed = confirmedRemoved[i];
                if (removed.IsNotValid())
                    continue;
                identityHandled |= removed == identity;
                ClearPendingLateObserverAdded(player, removed);
                removed.TriggerOnObserverRemoved(player);
                onObserverRemoved?.Invoke(player, removed);
            }
            ListPool<NetworkIdentity>.Destroy(confirmedRemoved);

            if (identityHandled)
                return;

            if (identity.TryRemoveObserver(player))
            {
                ClearPendingLateObserverAdded(player, identity);
                identity.TriggerOnObserverRemoved(player);
                onObserverRemoved?.Invoke(player, identity);
            }
        }

        /// <summary>
        /// Local spawn will trigger the spawn event next frame immediately after the identity is registered.
        /// </summary>
        private void RegisterIdentity(NetworkIdentity identity, bool isLocalSpawn, bool triggerEarlySpawn = true)
        {
            if (identity.IsValid() && identity.id.HasValue)
            {
                AddSpawnedIdentity(identity);
                _spawnedIdentitiesMap.Add(identity.id.Value, identity);

                if (triggerEarlySpawn)
                    TriggerEarlySpawnForRegisteredIdentity(identity);

                if (isLocalSpawn)
                    _toSpawnNextFrame.Add(identity);
            }
        }

        private void TriggerEarlySpawnForRegisteredIdentity(NetworkIdentity identity)
        {
            if (identity.IsNotValid() || !identity.id.HasValue)
                return;

            identity.TriggerEarlySpawnEvent(_asServer);
            if (_asServer && _manager.isClient)
                identity.TriggerEarlySpawnEvent(false);

            onEarlyIdentityAdded?.Invoke(identity);
        }

        private void TriggerDespawnEvent(NetworkIdentity identity, bool preserveModules = false)
        {
            if (_asServer && IsServerHost())
                identity.TriggerDespawnEvent(false, preserveModules);
            identity.TriggerDespawnEvent(_asServer, preserveModules);
        }

        sealed class ReferenceIdentityComparer : IEqualityComparer<NetworkIdentity>
        {
            public static readonly ReferenceIdentityComparer instance = new();
            public bool Equals(NetworkIdentity x, NetworkIdentity y) => ReferenceEquals(x, y);
            public int GetHashCode(NetworkIdentity obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        private void AddSpawnedIdentity(NetworkIdentity identity)
        {
            if (_spawnedIdentityIndices.TryAdd(identity, _spawnedIdentities.Count))
                _spawnedIdentities.Add(identity);
        }

        private void RemoveSpawnedIdentity(NetworkIdentity identity)
        {
            if (!_spawnedIdentityIndices.Remove(identity, out var index))
                return;

            _spawnedIdentities[index] = null;

            if (++_spawnedIdentityHoles >= MIN_SPAWNED_HOLES_TO_COMPACT &&
                _spawnedIdentityHoles * 2 > _spawnedIdentities.Count)
                CompactSpawnedIdentities();
        }

        private void CompactSpawnedIdentities()
        {
            int count = _spawnedIdentities.Count;
            int write = 0;

            for (var read = 0; read < count; read++)
            {
                var identity = _spawnedIdentities[read];
                if (ReferenceEquals(identity, null))
                    continue;

                _spawnedIdentities[write] = identity;
                _spawnedIdentityIndices[identity] = write++;
            }

            _spawnedIdentities.RemoveRange(write, count - write);
            _spawnedIdentityHoles = 0;
        }

        private void UnregisterIdentity(NetworkIdentity identity)
        {
            if (identity.id.HasValue)
            {
                RemoveFailedAsyncObserverRoots(identity.id.Value);
                RemoveSpawnedIdentity(identity);
                _spawnedIdentitiesMap.Remove(identity.id.Value);
                    onIdentityRemoved?.Invoke(identity);
            }
        }

        private void RemoveFailedAsyncObserverRoots(NetworkID root)
        {
            if (_failedAsyncObserverRoots.Count == 0)
                return;

            _failedAsyncObserverRootFilter = root;
            _failedAsyncObserverRootPredicate ??= MatchesFailedAsyncObserverRootFilter;
            _failedAsyncObserverRoots.RemoveWhere(_failedAsyncObserverRootPredicate);
        }

        private bool MatchesFailedAsyncObserverRootFilter((PlayerID player, NetworkID root) pair)
        {
            return pair.root == _failedAsyncObserverRootFilter;
        }

        internal void CleanupDestroyedIdentity(NetworkIdentity identity)
        {
            _toSpawnNextFrame.Remove(identity);
            _toSpawnNextFrameBuffer.Remove(identity);

            var nid = identity.GetNetworkID(_asServer) ?? identity.id;
            if (!nid.HasValue)
                return;

            // a proper Despawn already unregistered it; nothing left to clean up
            if (!_spawnedIdentitiesMap.TryGetValue(nid.Value, out var registered) ||
                !ReferenceEquals(registered, identity))
                return;

            if (!HasActiveAsyncObserverState)
            {
                if (_enabled && !_isDisposed && _asServer && _playersManager != null &&
                    identity.observers.Count > 0)
                {
                    using var syncTargets = DisposableList<PlayerID>.Create(identity.observers);
                    if (_playersManager.localPlayerId.HasValue)
                        syncTargets.Remove(_playersManager.localPlayerId.Value);
                    if (syncTargets.Count > 0)
                        _playersManager.Send(syncTargets,
                            new DespawnPacket { sceneId = _sceneId, parentId = nid.Value });
                }

                RemoveSpawnedIdentity(identity);
                _spawnedIdentitiesMap.Remove(nid.Value);
                onIdentityRemoved?.Invoke(identity);
                return;
            }

            var destroyed = ListPool<NetworkIdentity>.Instantiate();
            GetComponentsInChildren(identity.GameObject, destroyed);

            using var targets = DisposableList<PlayerID>.Create(identity.observers);
            for (var identityIndex = 0; identityIndex < destroyed.Count; identityIndex++)
            {
                var member = destroyed[identityIndex];
                if (member.IsNotValid())
                    continue;
                for (var i = 0; i < member.observers.Count; i++)
                {
                    var observer = member.observers[i];
                    if (!targets.Contains(observer))
                        targets.Add(observer);
                }
                for (var i = 0; i < member.pendingObservers.Count; i++)
                {
                    var pendingPlayer = member.pendingObservers[i];
                    if (!targets.Contains(pendingPlayer))
                        targets.Add(pendingPlayer);
                }
            }

            for (var i = targets.Count - 1; i >= 0; i--)
            {
                var target = targets[i];
                var cancelledRoots = ListPool<NetworkIdentity>.Instantiate();
                var confirmedRemoved = ListPool<NetworkIdentity>.Instantiate();
                var failedRoots = ListPool<NetworkIdentity>.Instantiate();
                ConsumeFailedAsyncObserverRoots(target, destroyed, failedRoots);
                RemovePendingAsyncObservers(target, destroyed, null, cancelledRoots, confirmedRemoved);

                for (var removedIndex = 0; removedIndex < confirmedRemoved.Count; removedIndex++)
                {
                    var removed = confirmedRemoved[removedIndex];
                    if (removed.IsNotValid() || removed == identity)
                        continue;
                    ClearPendingLateObserverAdded(target, removed);
                    removed.TriggerOnObserverRemoved(target);
                    onObserverRemoved?.Invoke(target, removed);
                }

                if (_enabled && !_isDisposed && _asServer && _playersManager != null &&
                    (!_playersManager.localPlayerId.HasValue || target != _playersManager.localPlayerId.Value))
                {
                    bool identityCovered = false;
                    for (var rootIndex = 0; rootIndex < cancelledRoots.Count; rootIndex++)
                    {
                        var root = cancelledRoots[rootIndex];
                        if (root.IsNotValid())
                            continue;
                        identityCovered |= identity.Transform.IsChildOf(root.Transform);
                        SendDespawnPacket(target, root, false);
                    }
                    for (var rootIndex = 0; rootIndex < failedRoots.Count; rootIndex++)
                    {
                        var root = failedRoots[rootIndex];
                        if (root.IsValid())
                            identityCovered |= identity.Transform.IsChildOf(root.Transform);
                    }

                    if (!identityCovered)
                        SendDespawnPacket(target, identity, false);
                }

                ListPool<NetworkIdentity>.Destroy(cancelledRoots);
                ListPool<NetworkIdentity>.Destroy(confirmedRemoved);
                ListPool<NetworkIdentity>.Destroy(failedRoots);
            }
            ListPool<NetworkIdentity>.Destroy(destroyed);
            RemoveFailedAsyncObserverRoots(nid.Value);

            RemoveSpawnedIdentity(identity);
            _spawnedIdentitiesMap.Remove(nid.Value);
            onIdentityRemoved?.Invoke(identity);
        }


        public bool TryGetIdentity(NetworkID id, out NetworkIdentity identity)
        {
            if (_spawnedIdentitiesMap.TryGetValue(id, out identity))
                return identity.IsValid();

            if (!_asServer && _manager.isServer)
            {
                if (_manager.TryGetModule<HierarchyFactory>(true, out var factory) &&
                    factory.TryGetHierarchy(_sceneId, out var other))
                {
                    return other.TryGetIdentity(id, out identity);
                }
            }

            return false;
        }

    }
}
