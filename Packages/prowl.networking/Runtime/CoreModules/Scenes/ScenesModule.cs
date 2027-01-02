using System;
using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;

namespace Prowl.Networking.Modules
{
    public enum LoadSceneMode : byte
    {
        Single,
        Additive
    }

    public struct PendingSceneOperation
    {
        public Guid sceneAsset;
        public SceneID idToAssign;
        public NetworkSceneSettings settings;
        public SceneLoad operation;
    }

    public struct SceneState
    {
        /// <summary>
        /// The scene section this ID is associated with
        /// </summary>
        public SceneSection scene;

        /// <summary>
        /// The network settings for this scene
        /// </summary>
        public NetworkSceneSettings settings;

        public SceneState(SceneSection scene, NetworkSceneSettings settings)
        {
            this.scene = scene;
            this.settings = settings;
        }
    }

    public struct NetworkSceneSettings
    {
        public LoadSceneMode mode;
        public bool isPublic;
    }

    public delegate void OnSceneActionEvent(SceneID scene, bool asServer);

    public delegate void OnSceneVisibilityEvent(SceneID scene, bool isVisible, bool asServer);

    [PackerDependencies]
    public partial class ScenesModule : INetworkModule, IFixedUpdate, ICleanup, IConnectionStateListener, ITransferToNewServer, IPromoteToServerModule
    {
        private readonly NetworkManager _networkManager;
        private readonly PlayersManager _players;

        private readonly SceneHistory _history;
        private bool _asServer;

        private readonly List<PendingSceneOperation> _pendingOperations = new List<PendingSceneOperation>();
        private readonly Queue<SceneAction> _actionsQueue = new Queue<SceneAction>();

        private readonly Dictionary<SceneID, SceneState> _scenes = new Dictionary<SceneID, SceneState>();
        private readonly Dictionary<SceneSection, SceneID> _idToScene = new Dictionary<SceneSection, SceneID>(ReferenceEqualityComparer.Instance);
        private readonly List<SceneID> _rawScenes = new List<SceneID>();
        private readonly HashSet<SceneID> _sceneActionScenes = new HashSet<SceneID>();

        /// <summary>
        /// First callback for when a scene is loaded
        /// </summary>
        public event OnSceneActionEvent onPreSceneLoaded;

        /// <summary>
        /// Callback for when a scene is loaded
        /// </summary>
        public event OnSceneActionEvent onSceneLoaded;

        /// <summary>
        /// Callback for after onSceneLoaded has been called
        /// </summary>
        public event OnSceneActionEvent onPostSceneLoaded;

        /// <summary>
        /// First callback for when a scene is unloaded
        /// </summary>
        public event OnSceneActionEvent onPreSceneUnloaded;

        /// <summary>
        /// Callback for when a scene is unloaded
        /// </summary>
        public event OnSceneActionEvent onSceneUnloaded;

        /// <summary>
        /// Callback for after onSceneUnloaded has been called
        /// </summary>
        public event OnSceneActionEvent onPostSceneUnloaded;

        /// <summary>
        /// Callback for when a scene's visibility changes
        /// </summary>
        public event OnSceneVisibilityEvent onSceneVisibilityChanged;

        private ushort _nextSceneID = 1;
        private ScenePlayersModule _scenePlayers;

        public IReadOnlyList<SceneID> scenes => _rawScenes;
        public IReadOnlyDictionary<SceneID, SceneState> sceneStates => _scenes;

        private SceneID GetNextID() => new(_nextSceneID++);

        public ScenesModule(NetworkManager manager, PlayersManager players)
        {
            _networkManager = manager;
            _players = players;
            _history = new SceneHistory();
        }

        internal void SetScenePlayers(ScenePlayersModule scenePlayersModule)
        {
            _scenePlayers = scenePlayersModule;
        }

        public bool TryGetSceneState(SceneID sceneID, out SceneState state)
        {
            return _scenes.TryGetValue(sceneID, out state);
        }

        private void AddScene(SceneSection scene, NetworkSceneSettings settings, SceneID id)
        {
            if (_scenes.TryGetValue(id, out var state))
            {
                Debug.LogError($"Scene with ID {id} already exists under {state.scene.Name}");
                return;
            }

            _scenes.Add(id, new SceneState(scene, settings));
            _idToScene.Add(scene, id);
            _rawScenes.Add(id);

            PlayLoadEventsForScene(id);
        }

        private bool HasScene(SceneSection scene)
        {
            foreach (var state in _scenes.Values)
            {
                if (state.scene == scene)
                    return true;
            }

            return false;
        }

        private void PlayLoadEventsForScene(SceneID id)
        {
            onPreSceneLoaded?.Invoke(id, _asServer);
            onSceneLoaded?.Invoke(id, _asServer);
            onPostSceneLoaded?.Invoke(id, _asServer);
        }

        /// <summary>
        /// Used to modify whether the given scene is public or not
        /// </summary>
        /// <param name="scene">The SceneID of the scene to modify</param>
        /// <param name="isPublic">Whether the given scene should be public</param>
        public void UpdateSceneVisibility(SceneID scene, bool isPublic)
        {
            if (_asServer)
            {
                Debug.LogError("Only clients can change scene visibility; for now at least ;)");
                return;
            }

            if (!_scenes.TryGetValue(scene, out var state))
            {
                Debug.LogError($"Scene with ID {scene} not found");
                return;
            }

            state.settings.isPublic = isPublic;
            _scenes[scene] = state;

            onSceneVisibilityChanged?.Invoke(scene, isPublic, _asServer);
        }

        private readonly List<SceneID> _scenesToTriggerUnloadEvent = new List<SceneID>();

        private void RemoveScene(SceneSection scene)
        {
            RemoveScene(scene, false);
        }

        private void RemoveScene(SceneSection scene, bool playUnloadEventsImmediately)
        {
            if (!_idToScene.TryGetValue(scene, out var id))
                return;

            _scenes.Remove(id);
            _idToScene.Remove(scene);
            _rawScenes.Remove(id);
            _sceneActionScenes.Remove(id);
            _scenesToTriggerUnloadEvent.Remove(id);

            if (playUnloadEventsImmediately)
                PlayUnloadEventsForScene(id);
            else _scenesToTriggerUnloadEvent.Add(id);
        }

        private void PlayUnloadEventsForScene(SceneID id)
        {
            onPreSceneUnloaded?.Invoke(id, _asServer);
            onSceneUnloaded?.Invoke(id, _asServer);
            onPostSceneUnloaded?.Invoke(id, _asServer);
        }

        public void OnConnectionState(ConnectionState state, bool asServer)
        {
            if (state != ConnectionState.Connected)
                return;

            if (!_wasSetup)
                Setup(asServer);
        }

        private bool _wasSetup;

        private Scene world => _networkManager.Scene;

        private SceneSection GetPersistentSection() => world.IsValid() ? world.Persistent : null;

        static bool IsPersistentSection(SceneSection scene)
        {
            return scene != null && scene.IsPersistent;
        }

        /// <summary>
        /// Forgets every tracked scene except the persistent section, as a LoadSceneMode.Single load unloads them.
        /// The scenes are collected first because RemoveScene shrinks _rawScenes.
        /// </summary>
        private void RemoveScenesReplacedBySingleLoad()
        {
            using var toRemove = DisposableList<SceneSection>.Create(_rawScenes.Count);

            for (var i = 0; i < _rawScenes.Count; i++)
            {
                var scene = _scenes[_rawScenes[i]].scene;
                if (!IsPersistentSection(scene))
                    toRemove.Add(scene);
            }

            for (var i = 0; i < toRemove.Count; i++)
                RemoveScene(toRemove[i]);
        }


        public void PromoteToServerModule()
        {
            _asServer = true;
            RemoveUnloadedSceneStates();
            _rebuildHistoryOnNextPlayerJoin = true;
            _players.Unsubscribe<SceneActionsBatch>(OnSceneActionsBatch);
            _players.Unsubscribe<FirstSceneActionsBatch>(OnSceneActionsBatch);
            _players.onPrePlayerJoined += OnPlayerJoined;
            _scenePlayers.onPlayerJoinedScene += OnPlayerJoinedScene;
            _scenePlayers.onPlayerLeftScene += OnPlayerLeftScene;
        }

        private bool _rebuildHistoryOnNextPlayerJoin;

        private void RemoveUnloadedSceneStates()
        {
            for (var i = _rawScenes.Count - 1; i >= 0; i--)
            {
                var id = _rawScenes[i];

                if (!_scenes.TryGetValue(id, out var state))
                {
                    _rawScenes.RemoveAt(i);
                    _sceneActionScenes.Remove(id);
                    _scenesToTriggerUnloadEvent.Remove(id);
                    continue;
                }

                if (state.scene.IsValid())
                    continue;

                _scenes.Remove(id);
                _rawScenes.RemoveAt(i);
                _sceneActionScenes.Remove(id);
                _scenesToTriggerUnloadEvent.Remove(id);

                if (_idToScene.TryGetValue(state.scene, out var mappedId) && mappedId == id)
                    _idToScene.Remove(state.scene);
            }
        }

        private void RebuildHistoryFromLoadedBuildScenes()
        {
            _history.Clear();

            for (var i = 0; i < _rawScenes.Count; i++)
            {
                var id = _rawScenes[i];
                if (!_sceneActionScenes.Contains(id))
                    continue;

                if (!_scenes.TryGetValue(id, out var state))
                    continue;

                if (!state.scene.IsValid())
                    continue;

                var source = state.scene.Source;
                if (source.IsNotValid())
                    continue;

                _history.AddLoadAction(new LoadSceneAction
                {
                    sceneAsset = source.AssetID,
                    sceneID = id,
                    parameters = state.settings
                });
            }

            _history.Flush();
        }

        private bool _isTransferingToNewServer;

        public void PostPromoteToServerModule()
        {

        }

        public void TransferToNewServer()
        {
            _isTransferingToNewServer = true;
        }

        private void Setup(bool asServer)
        {
            _wasSetup = true;
            _asServer = asServer;

            var currentScene = _networkManager.GameObject.Section;
            var originalScene = _networkManager.originalScene;

            var hasPersistentSection = IsPersistentSection(currentScene) ||
                                          IsPersistentSection(originalScene);

            AddScene(currentScene, new NetworkSceneSettings
            {
                mode = LoadSceneMode.Single,
                isPublic = true
            }, GetNextID());

            if (currentScene != originalScene && originalScene.IsValid())
            {
                AddScene(originalScene, new NetworkSceneSettings
                {
                    mode = LoadSceneMode.Additive,
                    isPublic = true
                }, GetNextID());
            }

            var rules = _networkManager.networkRules;

            if (!hasPersistentSection && rules.IsValid() && rules.ShouldAlwaysIncludePersistentSection())
            {
                var persistentSection = GetPersistentSection();
                AddScene(persistentSection, new NetworkSceneSettings
                {
                    mode = LoadSceneMode.Additive,
                    isPublic = true
                }, GetNextID());
            }

            if (!asServer)
                MirrorAlreadyLoadedHostScenes();

            if (!asServer)
            {
                _players.Subscribe<SceneActionsBatch>(OnSceneActionsBatch);
                _players.Subscribe<FirstSceneActionsBatch>(OnSceneActionsBatch);
            }
            else
            {
                _players.onPrePlayerJoined += OnPlayerJoined;
                _scenePlayers.onPlayerJoinedScene += OnPlayerJoinedScene;
                _scenePlayers.onPlayerLeftScene += OnPlayerLeftScene;
            }

            Scene.Loaded += OnSceneLoaded;
        }

        private void MirrorAlreadyLoadedHostScenes()
        {
            if (!_networkManager.isServer)
                return;

            if (!_networkManager.TryGetModule<ScenesModule>(true, out var serverModule))
                return;

            foreach (var pair in serverModule.sceneStates)
            {
                var sceneId = pair.Key;
                var state = pair.Value;

                if (!serverModule._sceneActionScenes.Contains(sceneId))
                    continue;

                if (!state.scene.IsValid())
                    continue;

                if (_scenes.ContainsKey(sceneId) || HasScene(state.scene))
                    continue;

                _sceneActionScenes.Add(sceneId);
                AddScene(state.scene, state.settings, sceneId);

                var nextSceneId = (int)sceneId.id + 1;
                if (nextSceneId > _nextSceneID && nextSceneId <= ushort.MaxValue)
                    _nextSceneID = (ushort)nextSceneId;
            }
        }

        public void Enable(bool asServer)
        {
        }

        public void Disable(bool asServer)
        {
            if (!asServer)
            {
                _players.Unsubscribe<SceneActionsBatch>(OnSceneActionsBatch);
                _players.Unsubscribe<FirstSceneActionsBatch>(OnSceneActionsBatch);
            }
            else
            {
                _players.onPrePlayerJoined -= OnPlayerJoined;
                _scenePlayers.onPlayerJoinedScene -= OnPlayerJoinedScene;
                _scenePlayers.onPlayerLeftScene -= OnPlayerLeftScene;
            }

            Scene.Loaded -= OnSceneLoaded;
        }

        private void OnPlayerJoined(PlayerID player, bool isReconnect, bool asServer)
        {
            if (!asServer)
                return;

            if (_rebuildHistoryOnNextPlayerJoin)
            {
                _rebuildHistoryOnNextPlayerJoin = false;
                RebuildHistoryFromLoadedBuildScenes();
            }

            var history = _history.GetFullHistory();

            _playerFilteredActions.Clear();

            for (var i = 0; i < history.actions.Count; i++)
            {
                var action = history.actions[i];

                var target = action.type switch
                {
                    SceneActionType.Load => action.loadSceneAction.sceneID,
                    SceneActionType.Unload => action.unloadSceneAction.sceneID,
                    SceneActionType.SetActive => action.setActiveSceneAction.sceneID,
                    _ => default
                };

                if (ShouldSendSceneActionOnJoin(player, target, isReconnect))
                    _playerFilteredActions.Add(action);
            }

            _players.Send(player, new FirstSceneActionsBatch { actions = _playerFilteredActions });
        }

        private bool ShouldSendSceneActionOnJoin(PlayerID player, SceneID target, bool isReconnect)
        {
            if (_scenePlayers.IsPlayerInScene(player, target))
                return true;

            if (!isReconnect)
                return false;

            return _scenes.TryGetValue(target, out var state) && state.settings.isPublic;
        }

        private void OnPlayerLeftScene(PlayerID player, SceneID scene, bool asServer)
        {
            if (!asServer)
                return;

            bool isSceneStillValid = _scenes.TryGetValue(scene, out var state) && state.scene.IsValid();

            if (!isSceneStillValid)
                return;

            _playerFilteredActions.Clear();
            _playerFilteredActions.Add(new SceneAction
            {
                type = SceneActionType.Unload,
                unloadSceneAction = new UnloadSceneAction
                {
                    sceneID = scene
                }
            });

            _players.Send(player, new SceneActionsBatch { actions = _playerFilteredActions });
        }

        private void OnPlayerJoinedScene(PlayerID player, SceneID scene, bool asServer)
        {
            if (!asServer)
                return;

            var history = _history.GetFullHistory();

            _playerFilteredActions.Clear();

            // send all actions for the scene
            FilterActionsForPlayerBySceneID(player, scene, history.actions, _playerFilteredActions);

            if (_playerFilteredActions.Count > 0)
                _players.Send(player, new SceneActionsBatch { actions = _playerFilteredActions });
        }

        /// <summary>
        /// Returns the pending operations for this module.
        /// This allows you to check if a scene is still loading or unloading and the progress of the operation.
        /// </summary>
        /// <returns>List of pending operations</returns>
        public IReadOnlyList<PendingSceneOperation> GetPendingOperations()
        {
            return _pendingOperations;
        }

        private void OnSceneLoaded(SceneLoadedArgs args)
        {
            var scene = args.Section;

            if (scene.Source.IsNotValid() || !ReferenceEquals(scene.Instance, world))
                return;

            var mode = args.Additive ? LoadSceneMode.Additive : LoadSceneMode.Single;
            var loadedAsset = scene.Source.AssetID;

            for (int i = 0; i < _pendingOperations.Count; i++)
            {
                var operation = _pendingOperations[i];

                if (operation.sceneAsset == loadedAsset && operation.settings.mode == mode)
                {
                    _sceneActionScenes.Add(operation.idToAssign);
                    AddScene(scene, operation.settings, operation.idToAssign);
                    _pendingOperations.RemoveAt(i);
                    break;
                }
            }
        }

        private bool IsScenePending(SceneID sceneId)
        {
            for (int i = 0; i < _pendingOperations.Count; i++)
            {
                if (_pendingOperations[i].idToAssign == sceneId)
                    return true;
            }
            return false;
        }

        int GetCurrentLoadedScenes()
        {
            int count = 0;

            for (int i = 0; i < _rawScenes.Count; i++)
            {
                if (_scenes.TryGetValue(_rawScenes[i], out var state))
                {
                    if (IsPersistentSection(state.scene))
                        continue;

                    if (state.scene.IsLoaded)
                        count++;
                }
            }

            return count;
        }

        private void HandleNextSceneAction()
        {
            if (_actionsQueue.Count == 0) return;

            var action = _actionsQueue.Peek();
            switch (action.type)
            {
                case SceneActionType.Load:
                    {
                        if (_networkManager.isHost && !_asServer)
                        {
                            _actionsQueue.Dequeue();
                            break;
                        }

                        var loadAction = action.loadSceneAction;

                        // A reconnect delivers the same load action twice: once in the
                        // first-join batch and once when the player is re-added to the
                        // public scene. Loading again would duplicate the unity scene
                        // and clash with the already assigned SceneID.
                        if (_scenes.ContainsKey(loadAction.sceneID) || IsScenePending(loadAction.sceneID))
                        {
                            _sceneActionScenes.Add(loadAction.sceneID);
                            _actionsQueue.Dequeue();
                            break;
                        }

                        var sceneAsset = AssetDatabase.Load<SceneAsset>(loadAction.sceneAsset);

                        if (sceneAsset.IsNotValid())
                        {
                            Debug.LogError($"Scene asset '{loadAction.sceneAsset}' not found");
                            _actionsQueue.Dequeue();
                            break;
                        }

                        SceneLoad operation;

                        try
                        {
                            operation = StartLoad(sceneAsset, loadAction.parameters.mode);
                        }
                        catch (System.Exception e)
                        {
                            Debug.LogError($"Error loading scene: {e}");
                            break;
                        }

                        if (loadAction.parameters.mode == LoadSceneMode.Single)
                        {
                            RemoveScenesReplacedBySingleLoad();
                        }

                        _pendingOperations.Add(new PendingSceneOperation
                        {
                            sceneAsset = loadAction.sceneAsset,
                            settings = loadAction.parameters,
                            idToAssign = loadAction.sceneID,
                            operation = operation
                        });
                        _sceneActionScenes.Add(loadAction.sceneID);

                        _actionsQueue.Dequeue();
                        break;
                    }
                case SceneActionType.Unload:
                    {
                        var currentlyLoadedCount = GetCurrentLoadedScenes();
                        if (currentlyLoadedCount == 1)
                        {
                            // wait for the next load action
                            break;
                        }

                        var idx = action.unloadSceneAction.sceneID;

                        if (_networkManager.isHost && !_asServer)
                        {
                            _scenesToTriggerUnloadEvent.Add(idx);
                            _actionsQueue.Dequeue();
                            break;
                        }

                        // if the scene is pending, don't do anything for now
                        if (IsScenePending(idx)) break;

                        if (!_scenes.TryGetValue(idx, out var sceneState))
                        {
                            Debug.LogError($"Couldn't find scene with index {idx} to unload");
                            _actionsQueue.Dequeue();
                            break;
                        }

                        UnloadSection(sceneState.scene);
                        RemoveScene(sceneState.scene);
                        _actionsQueue.Dequeue();
                        break;
                    }
            }
        }

        private void OnSceneActionsBatch(PlayerID player, FirstSceneActionsBatch data, bool asServer)
        {
            if (!_isTransferingToNewServer)
            {
                HandleScenes(data.actions);
                return;
            }

            _isTransferingToNewServer = false;

            ReconcileTransferScenes(data.actions);
        }

        private void ReconcileTransferScenes(List<SceneAction> actions)
        {
            _actionsQueue.Clear();

            if (actions == null)
                return;

            var targetScenes = new HashSet<SceneID>();
            var targetBuildScenes = new Dictionary<SceneID, Guid>();
            var missingActions = new List<SceneAction>();
            var replayLoadEvents = new List<SceneID>();

            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];

                switch (action.type)
                {
                    case SceneActionType.Load:
                    {
                        var loadAction = action.loadSceneAction;
                        targetScenes.Add(loadAction.sceneID);
                        targetBuildScenes[loadAction.sceneID] = loadAction.sceneAsset;
                        _sceneActionScenes.Add(loadAction.sceneID);

                        if (TryReconcileLoadedTransferScene(loadAction, loadAction.sceneAsset, replayLoadEvents))
                            break;

                        if (!IsBuildScenePending(loadAction.sceneID, loadAction.sceneAsset))
                            missingActions.Add(action);

                        break;
                    }
                    case SceneActionType.Unload:
                    case SceneActionType.SetActive:
                    default:
                        missingActions.Add(action);
                        break;
                }
            }

            RemoveStaleTransferScenes(targetScenes, targetBuildScenes);

            for (var i = 0; i < replayLoadEvents.Count; i++)
                PlayLoadEventsForScene(replayLoadEvents[i]);

            if (missingActions.Count > 0)
                HandleScenes(missingActions);
        }

        private bool TryReconcileLoadedTransferScene(
            LoadSceneAction loadAction,
            Guid sceneAsset,
            ICollection<SceneID> replayLoadEvents)
        {
            if (_scenes.TryGetValue(loadAction.sceneID, out var existing))
            {
                if (existing.scene.IsValid() && existing.scene.SourceAssetId() == sceneAsset)
                {
                    _scenes[loadAction.sceneID] = new SceneState(existing.scene, loadAction.parameters);
                    _sceneActionScenes.Add(loadAction.sceneID);
                    replayLoadEvents.Add(loadAction.sceneID);
                    return true;
                }

                RemoveScene(existing.scene, true);
            }

            var loadedScene = FindLoadedSection(sceneAsset);
            if (!loadedScene.IsValid())
                return false;

            BindLoadedTransferScene(loadedScene, loadAction.parameters, loadAction.sceneID);
            replayLoadEvents.Add(loadAction.sceneID);
            return true;
        }

        private bool IsBuildScenePending(SceneID sceneId, Guid sceneAsset)
        {
            for (var i = 0; i < _pendingOperations.Count; i++)
            {
                var operation = _pendingOperations[i];
                if (operation.idToAssign == sceneId && operation.sceneAsset == sceneAsset)
                    return true;
            }

            return false;
        }

        private void BindLoadedTransferScene(SceneSection scene, NetworkSceneSettings settings, SceneID id)
        {
            if (_idToScene.TryGetValue(scene, out var oldId))
            {
                if (oldId == id)
                {
                    _scenes[id] = new SceneState(scene, settings);
                    _sceneActionScenes.Add(id);
                    _scenesToTriggerUnloadEvent.Remove(id);
                    return;
                }

                RemoveScene(scene, true);
            }

            if (_scenes.TryGetValue(id, out var oldState))
                RemoveScene(oldState.scene, true);

            _scenes[id] = new SceneState(scene, settings);
            _idToScene[scene] = id;
            _sceneActionScenes.Add(id);
            if (!_rawScenes.Contains(id))
                _rawScenes.Add(id);

            _scenesToTriggerUnloadEvent.Remove(id);
        }

        private void RemoveStaleTransferScenes(
            HashSet<SceneID> targetScenes,
            IReadOnlyDictionary<SceneID, Guid> targetBuildScenes)
        {
            for (var i = _pendingOperations.Count - 1; i >= 0; i--)
            {
                var operation = _pendingOperations[i];
                if (!targetBuildScenes.TryGetValue(operation.idToAssign, out var sceneAsset) ||
                    operation.sceneAsset != sceneAsset)
                {
                    _pendingOperations.RemoveAt(i);
                }
            }

            for (var i = _rawScenes.Count - 1; i >= 0; i--)
            {
                var id = _rawScenes[i];
                if (targetScenes.Contains(id))
                    continue;

                if (!_scenes.TryGetValue(id, out var state))
                    continue;

                if (ShouldKeepLocalSceneDuringTransfer(state.scene))
                    continue;

                RemoveScene(state.scene, true);

                if (state.scene.IsValid())
                    UnloadSection(state.scene);
            }
        }

        private bool ShouldKeepLocalSceneDuringTransfer(SceneSection scene)
        {
            if (!scene.IsValid())
                return false;

            if (IsPersistentSection(scene))
                return true;

            if (_networkManager.GameObject.Section == scene)
                return true;

            var originalScene = _networkManager.originalScene;
            return originalScene.IsValid() && originalScene == scene;
        }

        private void OnSceneActionsBatch(PlayerID player, SceneActionsBatch data, bool asServer)
        {
            HandleScenes(data.actions);
        }

        private void HandleScenes(List<SceneAction> actions)
        {
            if (_networkManager.isServer || _asServer)
            {
                var serverModule = _networkManager.GetModule<ScenesModule>(true);
                for (var i = 0; i < actions.Count; i++)
                {
                    var action = actions[i];

                    switch (action.type)
                    {
                        case SceneActionType.Load:
                        {
                            if (_scenes.ContainsKey(action.loadSceneAction.sceneID))
                                continue;

                            if (serverModule.TryGetSceneState(action.loadSceneAction.sceneID, out var state))
                            {
                                _sceneActionScenes.Add(action.loadSceneAction.sceneID);
                                AddScene(state.scene, state.settings, action.loadSceneAction.sceneID);
                            }
                            break;
                        }
                        case SceneActionType.Unload:
                        {
                            if (!_scenes.ContainsKey(action.unloadSceneAction.sceneID))
                                continue;

                            if (serverModule.TryGetSceneState(action.unloadSceneAction.sceneID, out var state))
                                RemoveScene(state.scene);
                            break;
                        }

                        case SceneActionType.SetActive:
                        default:
                            break;
                    }
                }

                return;
            }

            for (var i = 0; i < actions.Count; i++)
                _actionsQueue.Enqueue(actions[i]);

            HandleNextSceneAction();
        }

        private SceneLoad StartLoad(SceneAsset sceneAsset, LoadSceneMode mode)
        {
            return mode == LoadSceneMode.Single ? sceneAsset.Load(world) : sceneAsset.LoadAdditive(world);
        }

        private static void UnloadSection(SceneSection section)
        {
            if (section.IsValid() && !section.IsPersistent)
                section.Unload();
        }

        private SceneSection FindLoadedSection(Guid sceneAsset)
        {
            if (world.IsNotValid())
                return null;

            var sections = world.Sections;
            for (int i = 0; i < sections.Count; i++)
            {
                if (sections[i].SourceAssetId() == sceneAsset)
                    return sections[i];
            }

            return null;
        }

        /// <summary>
        /// Loads a scene asynchronously
        /// </summary>
        /// <param name="scene">The scene to load</param>
        /// <param name="mode">Whether the scene replaces the loaded ones or is added to them</param>
        public SceneLoad LoadSceneAsync(SceneAsset scene, LoadSceneMode mode = LoadSceneMode.Single)
        {
            return LoadSceneAsync(scene, new NetworkSceneSettings
            {
                mode = mode,
                isPublic = true
            });
        }

        public SceneID lastSceneId => new((ushort)(_nextSceneID - 1));

        /// <summary>
        /// Loads a scene asynchronously
        /// </summary>
        /// <param name="scene">The scene to load</param>
        /// <param name="settings">The NetworkSceneSettings to use when loading the scene</param>
        public SceneLoad LoadSceneAsync(SceneAsset scene, NetworkSceneSettings settings)
        {
            if (!_asServer)
            {
                Debug.LogError("Only server can load scenes; for now at least ;)");
                return null;
            }

            if (scene.IsNotValid())
            {
                Debug.LogError("Can't load a null scene");
                return null;
            }

            var idToAssign = GetNextID();

            if (settings.mode == LoadSceneMode.Single)
            {
                if (TryGetSceneID(_networkManager.GameObject.Section, out var nmId) &&
                    TryGetSceneState(nmId, out var nmScene))
                {
                    if (!IsPersistentSection(nmScene.scene))
                    {
                        Debug.LogError("Network manager is not in the persistent section and you are trying to" +
                                            " load a new scene with LoadSceneMode.Single");
                    }
                }

                RemoveScenesReplacedBySingleLoad();
            }

            _history.AddLoadAction(new LoadSceneAction
            {
                sceneAsset = scene.AssetID,
                sceneID = idToAssign,
                parameters = settings
            });
            _sceneActionScenes.Add(idToAssign);

            var op = StartLoad(scene, settings.mode);
            var operation = new PendingSceneOperation
            {
                sceneAsset = scene.AssetID,
                settings = settings,
                idToAssign = idToAssign,
                operation = op
            };

            _pendingOperations.Add(operation);

            if (_asServer && _networkManager.isHost)
            {
                var clientModule = _networkManager.GetModule<ScenesModule>(false);
                clientModule._pendingOperations.Add(operation);
            }

            return op;
        }

        /// <summary>
        /// Unloads a scene by its name
        /// </summary>
        /// <param name="sceneName">Name of the scene to unload</param>
        public void UnloadSceneAsync(string sceneName)
        {
            SceneSection scene = null;

            if (world.IsValid())
            {
                var sections = world.Sections;
                for (int i = 0; i < sections.Count; i++)
                {
                    if (sections[i].Name == sceneName)
                    {
                        scene = sections[i];
                        break;
                    }
                }
            }

            if (!scene.IsValid())
            {
                Debug.LogError($"Scene with name '{sceneName}' not found");
                return;
            }

            UnloadSceneAsync(scene);
        }

        /// <summary>
        /// Unloads a scene by its loaded section
        /// </summary>
        /// <param name="scene">The SceneSection to unload</param>
        public void UnloadSceneAsync(SceneSection scene)
        {
            if (!_asServer)
            {
                Debug.LogError("Only server can unload scenes; for now at least ;)");
                return;
            }

            if (_networkManager.GameObject.Section == scene)
            {
                Debug.LogError("Can't unload the network manager scene");
                return;
            }

            if (!_idToScene.TryGetValue(scene, out var sceneIndex))
            {
                Debug.LogError($"Scene {scene.Name} not found in scenes list");
                return;
            }

            _history.AddUnloadAction(new UnloadSceneAction { sceneID = sceneIndex });
            UnloadSection(scene);
            RemoveScene(scene);
        }

        /// <summary>
        /// Unloads a scene by its SceneID.
        /// Use this when you have the SceneID from onSceneLoaded or sceneStates.
        /// </summary>
        /// <param name="sceneId">The SceneID of the scene to unload</param>
        public void UnloadSceneAsync(SceneID sceneId)
        {
            if (!_asServer)
            {
                Debug.LogError("Only server can unload scenes; for now at least ;)");
                return;
            }

            if (!_scenes.TryGetValue(sceneId, out var state))
            {
                Debug.LogError($"Scene with ID {sceneId} not found in scenes list");
                return;
            }

            if (_networkManager.GameObject.Section == state.scene)
            {
                Debug.LogError("Can't unload the network manager scene");
                return;
            }

            UnloadSceneAsync(state.scene);
        }

        static readonly List<SceneAction> _playerFilteredActions = new List<SceneAction>();

        private void FilterActionsForPlayer(PlayerID player, IReadOnlyList<SceneAction> actions,
            ICollection<SceneAction> destination)
        {
            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];

                var target = action.type switch
                {
                    SceneActionType.Load => action.loadSceneAction.sceneID,
                    SceneActionType.Unload => action.unloadSceneAction.sceneID,
                    SceneActionType.SetActive => action.setActiveSceneAction.sceneID,
                    _ => default
                };

                if (_scenePlayers.IsPlayerInScene(player, target))
                    destination.Add(action);
            }
        }

        private void FilterActionsForPlayerBySceneID(PlayerID player, SceneID id, IReadOnlyList<SceneAction> actions,
            ICollection<SceneAction> destination)
        {
            for (var i = 0; i < actions.Count; i++)
            {
                var action = actions[i];

                var target = action.type switch
                {
                    SceneActionType.Load => action.loadSceneAction.sceneID,
                    SceneActionType.Unload => action.unloadSceneAction.sceneID,
                    SceneActionType.SetActive => action.setActiveSceneAction.sceneID,
                    _ => default
                };

                if (target != id)
                    continue;

                if (_scenePlayers.IsPlayerInScene(player, target))
                    destination.Add(action);
            }
        }

        public void FixedUpdate()
        {
            HandleNextSceneAction();

            if (_history.hasUnflushedActions)
                FlushActions();

            if (_scenesToTriggerUnloadEvent.Count > 0)
            {
                for (var i = 0; i < _scenesToTriggerUnloadEvent.Count; i++)
                {
                    var scene = _scenesToTriggerUnloadEvent[i];
                    PlayUnloadEventsForScene(scene);
                }
                _scenesToTriggerUnloadEvent.Clear();
            }
        }

        private void FlushActions()
        {
            var delta = _history.GetDelta();

            for (var i = 0; i < _players.players.Count; i++)
            {
                var player = _players.players[i];

                _playerFilteredActions.Clear();

                FilterActionsForPlayer(player, delta.actions, _playerFilteredActions);

                if (_playerFilteredActions.Count > 0)
                {
                    _players.Send(player, new SceneActionsBatch { actions = _playerFilteredActions });
                }
            }

            _history.Flush();
        }

        private readonly List<SceneSection> _pendingUnloads = new List<SceneSection>();
        private CleanupStage _cleanupStage;

        enum CleanupStage
        {
            None,
            Skip,
            LoadEmptyScene,
            WaitOneFrame,
            UnloadScenes,
            UnloadScenesOnly,
            LoadOGScene,
            LoadOGSceneOnly,
            UnloadEmptyScene,
            ResetScene,
            Done
        }

        private SceneSection _emptyScene;
        private SceneLoad _ogSceneLoad;

        public bool Cleanup()
        {
            if (!_wasSetup)
                return true;

            var rules = _networkManager.networkRules;

            if (rules.IsValid() && !rules.ShouldCleanupScenesOnDisconnect())
                return true;

            if (Application.IsQuitting)
                return true;

            if (!_networkManager.isOffline)
                return true;

            if (_pendingOperations.Count > 0)
                return false;


            switch (_cleanupStage)
            {
                case CleanupStage.None:
                    {
                        if (rules.SceneCleanupModeOnDisconnect() == SceneCleanupMode.All)
                        {
                            if (_networkManager.originalSceneAsset.IsNotValid())
                            {
                                Debug.LogError("Unable to load original scene on cleanup because its index is invalid");
                                _cleanupStage = CleanupStage.Skip;
                            }
                            else
                                _cleanupStage = CleanupStage.LoadOGSceneOnly;
                        }
                        else
                        {
                            _cleanupStage = _networkManager.IsPersistent()
                                ? CleanupStage.LoadEmptyScene
                                : CleanupStage.UnloadScenesOnly;
                        }

                        if (_networkManager.TryGetModule(!_asServer, out ScenesModule module) && module._wasSetup)
                            module._cleanupStage = CleanupStage.Skip;

                        return false;
                    }
                case CleanupStage.Skip: return false;
                case CleanupStage.Done: return true;
                case CleanupStage.LoadEmptyScene:
                    {
                        _cleanupStage = CleanupStage.WaitOneFrame;
                        _emptyScene = world.CreateSection("EmptyScene");
                        return false;
                    }
                case CleanupStage.WaitOneFrame:
                    {
                        _cleanupStage = CleanupStage.UnloadScenes;
                        return false;
                    }
                case CleanupStage.UnloadScenes:
                    {
                        if (UnloadAllScenesCleanup(false))
                            _cleanupStage = CleanupStage.LoadOGScene;
                        return false;
                    }
                case CleanupStage.UnloadScenesOnly:
                    {
                        if (UnloadAllScenesCleanup(true))
                        {
                            if (_networkManager.TryGetModule(!_asServer, out ScenesModule module))
                                module._cleanupStage = CleanupStage.Done;
                            _cleanupStage = CleanupStage.Done;
                        }

                        return false;
                    }
                case CleanupStage.LoadOGScene:
                    {
                        if (_ogSceneLoad == null)
                        {
                            if (_networkManager.originalSceneAsset.IsValid())
                            {
                                _ogSceneLoad = StartLoad(_networkManager.originalSceneAsset, LoadSceneMode.Additive);
                            }
                            else
                            {
                                _cleanupStage = CleanupStage.UnloadEmptyScene;
                            }
                        }

                        if (_ogSceneLoad is { Phase: SceneLoadPhase.Done })
                        {
                            _cleanupStage = CleanupStage.ResetScene;
                        }

                        return false;
                    }
                case CleanupStage.LoadOGSceneOnly:
                    {
                        if (_ogSceneLoad == null)
                        {
                            _ogSceneLoad = StartLoad(_networkManager.originalSceneAsset, LoadSceneMode.Single);
                        }

                        if (_ogSceneLoad is { Phase: SceneLoadPhase.Done })
                        {
                            _scenes.Clear();

                            if (_networkManager.TryGetModule(!_asServer, out ScenesModule module))
                                module._cleanupStage = CleanupStage.Done;

                            _cleanupStage = CleanupStage.Done;
                        }

                        return false;
                    }
                case CleanupStage.ResetScene:
                    {
                        _networkManager.ResetOriginalScene(_ogSceneLoad.Section);
                        _cleanupStage = CleanupStage.UnloadEmptyScene;
                        return false;
                    }
                case CleanupStage.UnloadEmptyScene:
                    {
                        if (_emptyScene != null)
                        {
                            UnloadSection(_emptyScene);
                            _emptyScene = null;
                            return false;
                        }

                        if (_networkManager.TryGetModule(!_asServer, out ScenesModule module))
                            module._cleanupStage = CleanupStage.Done;
                        _cleanupStage = CleanupStage.Done;
                        return false;
                    }
                default: return true;
            }
        }

        private bool UnloadAllScenesCleanup(bool keepNetworkManager)
        {
            // unload all scenes that aren't the network manager scene
            if (_scenes.Count > 0)
            {
                _pendingUnloads.Clear();

                foreach (var (id, scene) in _scenes)
                {
                    var section = scene.scene;

                    if (keepNetworkManager && _networkManager.GameObject.Section == section)
                        continue;

                    if (!section.IsValid())
                        continue;

                    if (IsPersistentSection(section))
                        continue;

                    UnloadSection(section);
                    _pendingUnloads.Add(section);
                }

                _scenes.Clear();
            }

            if (_pendingUnloads.Count > 0)
            {
                for (int i = 0; i < _pendingUnloads.Count; i++)
                {
                    if (_pendingUnloads[i].IsLoaded)
                        return false;
                }
            }


            return true;
        }

        /// <summary>
        /// Attempts to get the Networked SceneId of a scene
        /// </summary>
        /// <param name="scene">SceneSection to try and get</param>
        /// <param name="sceneId">Networked SceneID of the scene</param>
        /// <returns>Whether it successfully retrieved a scene or not</returns>
        public bool TryGetSceneID(SceneSection scene, out SceneID sceneId)
        {
            return _idToScene.TryGetValue(scene, out sceneId);
        }


        /// <summary>
        /// Attempts to get the Networked SceneId of a scene
        /// </summary>
        /// <param name="scene">The scene asset the section was loaded from</param>
        /// <param name="sceneId">Networked SceneID of the scene</param>
        /// <returns>Whether it successfully retrieved a scene or not</returns>
        public bool TryGetScene(SceneAsset scene, out SceneID sceneId)
        {
            for (int i = 0; i < _rawScenes.Count; i++)
            {
                if (_scenes.TryGetValue(_rawScenes[i], out var state))
                {
                    if (scene.IsValid() && state.scene.SourceAssetId() == scene.AssetID)
                    {
                        sceneId = _rawScenes[i];
                        return true;
                    }
                }
            }

            sceneId = default;
            return false;
        }

        /// <summary>
        /// Checks whether a scene is loaded on the network
        /// </summary>
        /// <param name="scene">The scene asset to check</param>
        /// <returns>Whether the scene is loaded on the network or not</returns>
        public bool IsSceneLoaded(SceneAsset scene)
        {
            for (int i = 0; i < _rawScenes.Count; i++)
            {
                if (_scenes.TryGetValue(_rawScenes[i], out var state))
                {
                    if (scene.IsValid() && state.scene.SourceAssetId() == scene.AssetID)
                        return true;
                }
            }

            return false;
        }
    }
}
