using System.Globalization;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.ComponentModel;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Network Transform")]
    [PackerDependencies(typeof(NetworkID), typeof(SceneID))]
    public sealed class NetworkTransform : NetworkIdentity, INetworkTransform
    {
        public static INetworkTransformPositionTransform defaultPositionTransform { get; set; }

        public static float defaultPositionTolerance { get; set; } = DEFAULT_POSITION_TOLERANCE;

        public static float defaultRotationTolerance { get; set; }

        private float? _positionTolerance;
        private float? _rotationTolerance;

        public float positionTolerance
        {
            get => _positionTolerance ?? defaultPositionTolerance;
            set => _positionTolerance = Maths.Max(0f, value);
        }

        public float rotationTolerance
        {
            get => _rotationTolerance ?? defaultRotationTolerance;
            set => _rotationTolerance = Maths.Max(0f, value);
        }

        public void ResetTolerances()
        {
            _positionTolerance = null;
            _rotationTolerance = null;
        }

        [Header("What to Sync")]
        [Tooltip("Whether to sync the position of the transform. And if so, in what space.")]
        [SerializeField]
        private SyncMode _syncPosition = SyncMode.Local;

        [Tooltip("Whether to sync the rotation of the transform. And if so, in what space.")]
        [SerializeField]
        private SyncMode _syncRotation = SyncMode.Local;

        [Tooltip("Whether to sync the scale of the transform.")]
        [SerializeField]
        private bool _syncScale = true;

        [Tooltip("Whether to sync the parent of the transform. Only works if the parent is a NetworkIdentity.")]
        [SerializeField]
        private bool _syncParent = true;

        [Header("How to Sync")]
        [Tooltip("What to interpolate when syncing the transform.")]
        [SerializeField]
        private TransformSyncMode _interpolateSettings =
            TransformSyncMode.Position | TransformSyncMode.Rotation | TransformSyncMode.Scale;
        [Tooltip("The minimum amount of buffered ticks to store.\nThis is used for interpolation.")]
        [SerializeField] private int _minBufferSize = 1;
        [Tooltip("The maximum amount of buffered ticks to store.\nThis is used for interpolation.")]
        [SerializeField] private int _maxBufferSize = 2;
        [Tooltip("Applies received movement through an active Character Controller while preserving trigger contacts. The received pose remains authoritative if collisions or Min Move Distance prevent reaching it.")]
        [SerializeField]
        private bool _characterControllerPatch;
        [Header("When to Sync")]
        [Tooltip(
            "If true, the client can send transform data to the server. If false, the client can't send transform data to the server.")]
        [SerializeField]
        private bool _ownerAuth = true;

        [SerializeField]
        private InterpolationTiming _interpolationTiming = InterpolationTiming.Update;

        [Tooltip("Skips sends while motion stays reconstructible by receivers, reducing bandwidth " +
                 "for steady motion (linear or curved) without adding render delay. More aggressive " +
                 "levels skip more at the cost of reconstruction precision on observers. Erratic " +
                 "motion falls back to normal per-tick syncing automatically. Can be changed at " +
                 "runtime; inspector changes during play replicate to all peers.")]
        [SerializeField, InspectorName("Adaptive Sync")]
        private AdaptiveSyncLevel _adaptiveSynchronization = AdaptiveSyncLevel.Balanced;

        private bool _adaptiveDebugDump;

        private NetworkTransformSyncStrategy _customStrategy;
        private NetworkTransformSyncStrategy _activeStrategy;
        private bool _hasStrategy;

        private static readonly NetworkTransformDefaultStrategy[] _defaultStrategies = CreateDefaultStrategies();

        private static NetworkTransformDefaultStrategy[] CreateDefaultStrategies()
        {
            var strategies = new NetworkTransformDefaultStrategy[4];
            for (int i = 0; i < strategies.Length; i++)
            {
                strategies[i] = new NetworkTransformDefaultStrategy();
                strategies[i].ApplyLevel((AdaptiveSyncLevel)(i + 1));
            }

            return strategies;
        }

        /// <summary>
        /// Whether to sync the parent of the transform. Only works if the parent is a NetworkIdentity.
        /// </summary>
        public bool syncParent => _syncParent;

        public int ticksBehind
        {
            get
            {
                if (syncPosition)
                    return _position.bufferSize;
                if (syncRotation)
                    return _rotation.bufferSize;
                if (syncScale)
                    return _scale.bufferSize;
                return 0;
            }
        }

        /// <summary>
        /// Whether to sync the position of the transform.
        /// </summary>
        public bool syncPosition => _syncPosition != SyncMode.No;

        /// <summary>
        /// Whether to sync the rotation of the transform.
        /// </summary>
        public bool syncRotation => _syncRotation != SyncMode.No;

        /// <summary>
        /// Whether to sync the scale of the transform.
        /// </summary>
        public bool syncScale => _syncScale;

        /// <summary>
        /// Whether to interpolate the position of the transform.
        /// </summary>
        public bool interpolatePosition => (_interpolateSettings & TransformSyncMode.Position) != 0;

        /// <summary>
        /// Whether to interpolate the rotation of the transform.
        /// </summary>
        public bool interpolateRotation => (_interpolateSettings & TransformSyncMode.Rotation) != 0;

        /// <summary>
        /// Whether to interpolate the scale of the transform.
        /// </summary>
        public bool interpolateScale => (_interpolateSettings & TransformSyncMode.Scale) != 0;

        /// <summary>
        /// Whether the client controls the transform if they are the owner.
        /// </summary>
        public bool ownerAuth => _ownerAuth;

        /// <summary>
        /// Whether adaptive reduced-rate syncing is active.
        /// </summary>
        public bool hasSyncStrategy => _hasStrategy;

        internal NetworkTransformSyncStrategy activeStrategy => _activeStrategy;

        /// <summary>
        /// Whether adaptive reduced-rate syncing is enabled. Setting true selects
        /// <see cref="AdaptiveSyncLevel.Balanced"/>; use <see cref="adaptiveSyncLevel"/> for
        /// finer control.
        /// </summary>
        public bool adaptiveSync
        {
            get => _adaptiveSynchronization != AdaptiveSyncLevel.Off;
            set => adaptiveSyncLevel = value ? AdaptiveSyncLevel.Balanced : AdaptiveSyncLevel.Off;
        }

        /// <summary>
        /// How aggressively adaptive sync skips sends. Uses the built-in default strategy tuned
        /// for the level unless a custom strategy is injected via <see cref="SetSyncStrategy"/>;
        /// injected strategies keep their own tuning (see
        /// <see cref="NetworkTransformSyncStrategy.ApplyLevel"/>) and any level other than
        /// <see cref="AdaptiveSyncLevel.Off"/> activates them unchanged.
        /// Setting this at runtime re-initializes the sync stream locally; it is NOT replicated
        /// to other peers — set it everywhere yourself. Changing the value in the inspector
        /// during play mode does replicate, so all peers stay consistent while tuning.
        /// </summary>
        public AdaptiveSyncLevel adaptiveSyncLevel
        {
            get => _adaptiveSynchronization;
            set => ApplyAdaptiveLevelInternal(value);
        }

        private void ApplyAdaptiveLevelInternal(AdaptiveSyncLevel level)
        {
            if (_adaptiveSynchronization == level)
                return;

            _adaptiveSynchronization = level;
            ApplyStrategySettings();

            if (isSpawned)
                ResetUnreliableStream();
        }


        private ushort _skipCacheFrom;
        private ushort _skipCacheCurrent;
        private ushort _skipCachePrev;
        private bool _skipCacheHasPrev;
        private bool _skipCacheResult;
        private bool _hasSkipCache;

        internal ushort extrapVerifyBase;
        internal ushort extrapVerifyPrev;
        internal ushort extrapVerifyPrevPrev;
        internal byte extrapVerifyFlags;
        internal ushort extrapVerifyThrough;
        internal bool hasExtrapVerify;

        internal bool CanSkipCached(NTLastAdaptiveWrite lastWrite, ushort currentTick,
            in NetworkTransformState current)
        {
            if (_hasSkipCache && _skipCacheFrom == lastWrite.tick && _skipCacheCurrent == currentTick &&
                _skipCacheHasPrev == lastWrite.hasPrev && _skipCachePrev == lastWrite.prevTick)
                return _skipCacheResult;

            _skipCacheResult = _activeStrategy.CanSkip(this, lastWrite, currentTick, current);
            _skipCacheFrom = lastWrite.tick;
            _skipCacheCurrent = currentTick;
            _skipCachePrev = lastWrite.prevTick;
            _skipCacheHasPrev = lastWrite.hasPrev;
            _hasSkipCache = true;
            return _skipCacheResult;
        }

        /// <summary>
        /// Injects a custom sync strategy. Pass null to revert to the built-in default strategy.
        /// Call before spawning for full effect; when called on a spawned transform the new
        /// strategy applies immediately. Sharing one instance across transforms is safe as
        /// long as any strategy state is input-keyed memoization, as in the built-in strategies.
        /// </summary>
        public void SetSyncStrategy(NetworkTransformSyncStrategy strategy)
        {
            _customStrategy = strategy;
            ApplyStrategySettings();
        }

        private void ApplyStrategySettings()
        {
            _resting = false;
            WakeAdaptiveRender();
            _activeStrategy = _adaptiveSynchronization == AdaptiveSyncLevel.Off
                ? null
                : _customStrategy ?? _defaultStrategies[Maths.Clamp((int)_adaptiveSynchronization, 1, 4) - 1];
            _hasStrategy = _activeStrategy != null;

            var nm = networkManager;
            if (nm.IsNotValid() || nm.tickModule == null)
                return;

            int minSize;
            int maxSize;

            if (_hasStrategy)
            {
                minSize = 1;
                maxSize = 2;
                _adaptiveSpacing = Maths.Clamp(
                    Maths.RoundToInt(nm.tickModule.tickRate * _activeStrategy!.maxSendInterval), 2,
                    CAPTURE_HISTORY_SIZE - 2);
            }
            else
            {
                minSize = _minBufferSize;
                maxSize = Maths.CeilToInt(nm.tickModule.tickRate * 0.15f) * 2;
            }

            if (_position != null)
            {
                _position.minBufferSize = minSize;
                _position.maxBufferSize = maxSize;
            }

            if (_rotation != null)
            {
                _rotation.minBufferSize = minSize;
                _rotation.maxBufferSize = maxSize;
            }

            if (_scale != null)
            {
                _scale.minBufferSize = minSize;
                _scale.maxBufferSize = maxSize;
            }
        }

        Interpolated<Vector3WithParent> _position;
        Interpolated<QuaternionWithParent> _rotation;
        Interpolated<ScaleWithParent> _scale;

        static readonly LerpFunction<Vector3WithParent> _positionLerp = Vector3WithParent.Lerp;
        static readonly LerpFunction<Vector3WithParent> _positionNoLerp = Vector3WithParent.NoLerp;
        static readonly LerpFunction<QuaternionWithParent> _rotationLerp = QuaternionWithParent.Lerp;
        static readonly LerpFunction<QuaternionWithParent> _rotationNoLerp = QuaternionWithParent.NoLerp;
        static readonly LerpFunction<ScaleWithParent> _scaleLerp = ScaleWithParent.Lerp;
        static readonly LerpFunction<ScaleWithParent> _scaleNoLerp = ScaleWithParent.NoLerp;

        public Float3 latestReadPosition
        {
            get
            {
                if (_lastReadData.absolutePosition.HasValue &&
                    TryResolvePositionTransform(out var trs))
                    return trs.ToLocal(this, _lastReadData.absolutePosition.Value);
                return _lastReadData.position.GetValueOrDefault();
            }
        }

        public Quaternion latestReadRotation => _lastReadData.rotation;

        public Float3 latestReadScale => _lastReadData.scale;

        private Transform _trs;
        private Rigidbody3D _rb;
        private bool _hasRigidbody;
        private const float DEFAULT_POSITION_TOLERANCE = 1e-4f;
        private const float POSE_VECTOR_EPSILON_SQR = DEFAULT_POSITION_TOLERANCE * DEFAULT_POSITION_TOLERANCE;
        private Transform _networkPosePositionParent;
        private Float3 _networkPosePositionAnchor;
        private bool _hasNetworkPoseAbsolute;
        private Double3 _networkPoseAbsolute;
        private Transform _networkPoseRotationParent;
        private Quaternion _networkPoseRotationAnchor;
        private CharacterController _controller;

        public Float3 position { get; private set; }
        public Quaternion rotation { get; private set; }
        public Float3 localScale { get; private set; }

        private Action _onFrameUpdate;
        private Action _onLateFixedUpdate;
        private int _lateFixedUpdateHandle = ListenerList<Action>.InvalidHandle;
        private ListenerList<Action> _frameUpdateList;
        private int _frameUpdateHandle = ListenerList<Action>.InvalidHandle;

        private bool _resting;
        private bool _hasRawPose;
        private bool _latestDirty = true;
        private Float3 _rawPosition;
        private Quaternion _rawRotation;
        private Float3 _rawScale;

        private bool _positionTransformExplicit;
        private bool _useAbsoluteFrame;

        public INetworkTransformPositionTransform positionTransform { get; private set; }

        public void SetPositionTransform(INetworkTransformPositionTransform transform)
        {
            positionTransform = transform;
            _positionTransformExplicit = transform != null;
        }

        private void ResolvePositionTransform()
        {
            if (!_positionTransformExplicit)
                positionTransform = defaultPositionTransform;

            _useAbsoluteFrame = positionTransform != null &&
                                (_syncPosition == SyncMode.World ||
                                 (_syncPosition == SyncMode.Local && _trs.IsValid() && _trs.Parent.IsNotValid()));
        }

        public override void OnAddedToScene()
        {
            _onFrameUpdate = OnFrameUpdate;
            _onLateFixedUpdate = LateFixedUpdate;
            _trs = Transform;
            _rb = GetComponent<Rigidbody3D>();
            _hasRigidbody = _rb.IsValid();
            _controller = GetComponent<CharacterController>();
            CacheCurrentPose();
        }

        public override void OnEnable()
        {
            CacheCurrentPose();
            _resting = false;
            RegisterFrameUpdate();
            if (hasBody)
                _lateFixedUpdateHandle = NetworkLoop.afterFixedUpdate.Add(_onLateFixedUpdate);

            if (_trs.IsNotValid())
                return;

            if (_wasOnSpawnedCalled)
            {
                if (_cachedIsController)
                {
                    ForceSync();
                }
                else
                {
                    RefreshCurrentState();
                    TeleportToData(_currentData);
                }
            }
        }

        public override void OnDisable()
        {
            UnregisterFrameUpdate();
            if (_lateFixedUpdateHandle != ListenerList<Action>.InvalidHandle)
                NetworkLoop.afterFixedUpdate.RemoveAt(_lateFixedUpdateHandle, _onLateFixedUpdate);
            _lateFixedUpdateHandle = ListenerList<Action>.InvalidHandle;
        }

        private void RegisterFrameUpdate()
        {
            _frameUpdateList = _interpolationTiming switch
            {
                InterpolationTiming.LateUpdate => NetworkLoop.beforeLateUpdate,
                InterpolationTiming.AfterLateUpdate => NetworkLoop.afterLateUpdate,
                _ => NetworkLoop.beforeUpdate
            };
            _frameUpdateHandle = _frameUpdateList.Add(_onFrameUpdate);
        }

        private void UnregisterFrameUpdate()
        {
            _frameUpdateList?.RemoveAt(_frameUpdateHandle, _onFrameUpdate);
            _frameUpdateList = null;
            _frameUpdateHandle = ListenerList<Action>.InvalidHandle;
        }

        private bool hasBody
        {
            get
            {
                if (_hasRigidbody)
                    return true;
                return false;
            }
        }

        protected override void OnEarlySpawn()
        {
            _trs = Transform;
            _knownParent = _trs.Parent;
            _hasLivePose = false;
            InvalidateLatest();
            _resting = false;
            CacheCurrentPose();
            ReCacheIsController();
            ResolvePositionTransform();

            float sendDelta = networkManager.tickModule.tickDelta;
            var p = _trs.Parent;

            var data = GetCurrentTransformData();

            if (syncPosition)
            {
                var currentPos = MakePositionSample(p, data);
                var lerp = interpolatePosition ? _positionLerp : _positionNoLerp;

                if (_position == null)
                    _position = new Interpolated<Vector3WithParent>(lerp, sendDelta, currentPos, _maxBufferSize, _minBufferSize);
                else _position.Reset(lerp, sendDelta, currentPos, _maxBufferSize, _minBufferSize);
            }

            if (syncRotation)
            {
                var currentRot = _syncRotation == SyncMode.World ?
                    new QuaternionWithParent(p, false, _trs.Rotation) :
                    new QuaternionWithParent(p, true, _trs.LocalRotation);
                var lerp = interpolateRotation ? _rotationLerp : _rotationNoLerp;

                if (_rotation == null)
                    _rotation = new Interpolated<QuaternionWithParent>(lerp, sendDelta, currentRot, _maxBufferSize, _minBufferSize);
                else _rotation.Reset(lerp, sendDelta, currentRot, _maxBufferSize, _minBufferSize);
            }

            if (syncScale)
            {
                var currentScale = new ScaleWithParent(p, _trs.LocalScale);
                var lerp = interpolateScale ? _scaleLerp : _scaleNoLerp;

                if (_scale == null)
                    _scale = new Interpolated<ScaleWithParent>(lerp, sendDelta, currentScale, _maxBufferSize, _minBufferSize);
                else _scale.Reset(lerp, sendDelta, currentScale, _maxBufferSize, _minBufferSize);
            }

            _currentData = data;
            _latestData = data;
            _lastReadData = data;
            _lastSentDelta = data;

            ResetUnreliableRecvState();
            BumpSendGen();
            RefreshLatestFrame();
            _currentFrame = _latestFrame;
            _currentParentId = _latestParentId;
            CaptureUnreliableState();
        }

        private Vector3WithParent MakePositionSample(Transform p, NetworkTransformData data)
        {
            if (data.absolutePosition.HasValue)
            {
                if (TryResolvePositionTransform(out var trs))
                    return new Vector3WithParent(this, trs, data.absolutePosition.Value);

                Debug.LogError($"'{Name}' received an absolute-frame position but has no {nameof(INetworkTransformPositionTransform)} " +
                    $"to decode it. Assign one via {nameof(SetPositionTransform)} or {nameof(defaultPositionTransform)}.");
            }
            if (!data.position.HasValue)
            {
                Debug.LogError($"'{Name}' received a {nameof(NetworkTransformData)} with no position in either frame. " +
                    $"Holding the current transform instead of snapping to the parent origin.");
                bool local = _syncPosition == SyncMode.Local;
                return new Vector3WithParent(p, local, local ? _trs.LocalPosition : _trs.Position);
            }

            return new Vector3WithParent(p, _syncPosition == SyncMode.Local, data.position.Value);
        }

        private bool TryResolvePositionTransform(out INetworkTransformPositionTransform transform)
        {
            transform = positionTransform ?? defaultPositionTransform;
            return transform != null;
        }

        protected override void OnOwnerReconnected(PlayerID ownerId)
        {
            OnOwnerChanged(ownerId, ownerId, isServer);
        }

        private bool _cachedIsController;

        protected override void OnOwnerChanged(PlayerID? oldOwner, PlayerID? newOwner, bool asServer)
        {
            _cachedConnectedOwner = hasConnectedOwner;
            ReCacheIsController();
            BumpSendGen();
            ntServerModule?.ControllerChanged(this);

            if (asServer)
                ResetUnreliableRecvState();

            if (!Enabled)
            {
                return;
            }

            if (!_wasOnSpawnedCalled)
                return;

            if (!_ownerAuth)
                return;

            if (asServer)
            {
                var state = currentState;

                if (newOwner.HasValue && TryGetSendTarget(newOwner.Value, false, out var newTarget))
                    SendLatestState(newTarget, state, false, _sendGen);

                if (oldOwner.HasValue && newOwner != oldOwner && TryGetSendTarget(oldOwner.Value, false, out var oldTarget))
                    SendLatestState(oldTarget, state, false, _sendGen);
            }
            else if (newOwner == localPlayer && !isServer)
            {
                RefreshCurrentState();
                SendLatestStateToServer(currentState, _sendGen);
            }
        }

        private void ReCacheIsController()
        {
            var wasController = _cachedIsController;
            _cachedIsController = IsController(_ownerAuth);
            if (wasController != _cachedIsController)
                OnIsControlledChanged(_cachedIsController);
        }

        private bool _wasOnSpawnedCalled;

        protected override void OnSpawned(bool asServer)
        {
            var wasController = _cachedIsController;
            _cachedIsController = IsController(_ownerAuth);
            if (wasController != _cachedIsController)
                OnIsControlledChanged(_cachedIsController);
            _wasOnSpawnedCalled = true;

            if (!networkManager.TryGetModule<NetworkTransformFactory>(asServer, out var factory))
                return;

            if (!factory.TryGetModule(sceneId, out var ntModule))
                return;

            if (!asServer && !isServer && IsController(localPlayerForced, _ownerAuth, false))
            {
                RefreshCurrentState();
                SendLatestStateToServer(currentState, _sendGen);
            }

            ntModule.Register(this);
        }

        protected override void OnDespawned(bool asServer)
        {
            _wasOnSpawnedCalled = false;
            ReleaseUnreliableHistory();

            if (!networkManager.TryGetModule<NetworkTransformFactory>(asServer, out var factory))
            {
                if (!networkManager.TryGetModule<NetworkTransformFactory>(true, out factory))
                    return;
            }

            if (!factory.TryGetModule(sceneId, out var ntModule))
                return;

            ntModule.Unregister(this);
        }

        private int _adaptiveSpacing = 2;

        internal int adaptiveSendSpacing => _adaptiveSpacing;

        protected override void OnSpawned()
        {
            ApplyStrategySettings();
        }

        protected override void OnObserverAdded(PlayerID player)
        {
            InvalidateObserverBaseline(player, true);
        }

        protected override void OnObserversAdded(IReadOnlyList<PlayerID> players, bool isSpawner)
        {
            if (!Enabled || !id.HasValue)
                return;

            var targets = ListPool<PlayerID>.Instantiate();
            for (int i = 0; i < players.Count; i++)
            {
                if (TryGetSendTarget(players[i], _ownerAuth, out var target))
                    targets.Add(target);
            }

            if (targets.Count == 1)
            {
                SendLatestState(targets[0], currentState, true, _sendGen);
            }
            else if (targets.Count > 1)
            {
                if (networkManager.TryGetModule<NetworkTransformFactory>(isServer, out var factory) &&
                    factory.TryGetModule(sceneId, out var ntModule))
                {
                    ntModule.SendInitialState(targets, id.Value, currentState, _sendGen);
                }
                else
                {
                    for (int i = 0; i < targets.Count; i++)
                        SendLatestState(targets[i], currentState, true, _sendGen);
                }
            }

            ListPool<PlayerID>.Destroy(targets);
        }

        protected override void OnObserverRemoved(PlayerID player)
        {
            InvalidateObserverBaseline(player, false);
        }

        private void InvalidateObserverBaseline(PlayerID player, bool enqueue)
        {
            if (networkManager.IsNotValid() || !id.HasValue)
                return;

            var registered = isServer ? ntServerModule : ntClientModule;
            if (registered != null)
            {
                registered.InvalidateSendBaseline(player, this, enqueue);
                return;
            }

            if (GetNTIndex(isServer) < 0)
                return;

            if (networkManager.TryGetModule<NetworkTransformFactory>(isServer, out var factory) &&
                factory.TryGetModule(sceneId, out var ntModule))
                ntModule.InvalidateSendBaseline(player, id.Value, enqueue);
        }

        /// <summary>
        /// Forces the latest NT state to target player, voiding compression and other optimizations
        /// </summary>
        public void ForceSync(PlayerID target)
        {
            if (!TryGetSendTarget(target, false, out var sendTarget))
                return;

            BumpSendGen(target);
            RefreshCurrentState();
            SendLatestState(sendTarget, currentState, true, _sendGen);
        }

        /// <summary>
        /// Forces the latest NT state to everyone, voiding compression and other optimizations
        /// </summary>
        public void ForceSync()
        {
            if (!_cachedIsController)
                return;

            BumpSendGen();
            RefreshCurrentState();
            _lastSentDelta = _currentData;
            var state = currentState;

            if (isServer)
            {
                int obCount = observers.Count;

                for (var i = 0; i < obCount; i++)
                {
                    if (TryGetSendTarget(observers[i], _ownerAuth, out var target))
                        SendLatestState(target, state, true, _sendGen);
                }
            }
            else
            {
                ForceSyncServer(state, _sendGen);
            }
        }

        [ServerRpc]
        private void ForceSyncServer(NetworkTransformState state, byte gen, RPCInfo info = default)
        {
            if (!_ownerAuth || !IsControlling(info.sender, false))
                return;

            if (!ForceAdoptRecvGen(gen))
                return;

            BumpSendGen();
            AdoptState(state);
            _lastSentDelta = state.data;
            TeleportToState(state);
            ApplyLerpedPosition();

            int obCount = observers.Count;

            for (var i = 0; i < obCount; i++)
            {
                if (TryGetSendTarget(observers[i], true, out var target))
                    SendLatestState(target, state, true, _sendGen);
            }
        }

        /// <summary>
        /// Clears interpolation and teleports the transform to the target position, rotation and scale.
        /// Works on both owner and non-owner clients. Also cancels any in-flight seam blending
        /// (e.g. from an ownership handoff) so the snap is not smoothed away.
        /// </summary>
        public void ClearInterpolation(Float3? targetPos, Quaternion? targetRot, Float3? targetScale)
        {
            _resting = false;
            _hasCorrOffset = false;
            _corrPending = false;
            _hasPrevAnchor = false;
            _hasCorrPrevTarget = false;
            _hasLastSample = false;
            _seamOffset = Float3.Zero;

            var p = _trs.Parent;
            if (syncPosition && targetPos.HasValue)
            {
                if (_useAbsoluteFrame)
                    _position.Teleport(new Vector3WithParent(this, positionTransform,
                        positionTransform.ToAbsolute(this, targetPos.Value)));
                else
                    _position.Teleport(new Vector3WithParent(p, _syncPosition == SyncMode.Local, targetPos.Value));
            }
            if (syncRotation && targetRot.HasValue)
                _rotation.Teleport(new QuaternionWithParent(p, _syncRotation == SyncMode.Local, targetRot.Value));
            if (syncScale && targetScale.HasValue)
                _scale.Teleport(new ScaleWithParent(p, targetScale.Value));
        }

        [ServerRpc]
        private void SendLatestStateToServer(NetworkTransformState state, byte gen, RPCInfo info = default)
        {
            if (!_ownerAuth || !IsControlling(info.sender, false))
                return;

            if (!ForceAdoptRecvGen(gen))
                return;

            if (_hasStrategy && !_cachedIsController && _hasLivePose)
            {
                // Teleporting to the new owner's render-delayed pose would bake a rewind into
                // the relayed stream; keep rendering from the current pose instead. The stream
                // stays continuous, so observer baselines stay valid without a gen bump.
                _lastReadData = state.data;
                return;
            }

            BumpSendGen();
            AdoptState(state);
            _lastSentDelta = state.data;
            TeleportToState(state);
            ApplyLerpedPosition();
        }

        [TargetRpc]
        private void SendLatestState(PlayerID player, NetworkTransformState state, bool applyPosition, byte gen)
        {
            TryApplyTargetedState(state, applyPosition, gen);
        }

        internal bool TryApplyTargetedState(in NetworkTransformState state, bool applyPosition, byte gen)
        {
            if (!ForceAdoptRecvGen(gen))
                return false;

            // Adopting on the controller would briefly replace the outgoing capture with a stale pose.
            if (_cachedIsController)
                return true;

            AdoptState(state);
            _hasLivePose = true;

            if (applyPosition)
            {
                TeleportToState(state);
                ApplyLerpedPosition();
            }

            return true;
        }

        private void LateFixedUpdate()
        {
            if (!isSpawned || _cachedIsController)
                return;

            StabilizeObserverRigidbody();
        }

        private void StabilizeObserverRigidbody()
        {
            if (_cachedIsController || !_hasRigidbody || _rb.IsNotValid())
                return;

            if (_resting && _rb.IsSleeping())
                return;

            var targetPosition = syncPosition ? ResolveNetworkPosePosition() : position;
            var targetRotation = syncRotation ? ResolveNetworkPoseRotation() : rotation;

            float positionTolerance = this.positionTolerance;
            ApplyObserverRigidbodyPose(
                _rb, syncPosition, targetPosition, syncRotation, targetRotation,
                positionTolerance * positionTolerance, rotationTolerance);

            if (_resting && !_rb.IsKinematic)
                _rb.Sleep();
        }

        internal static void ApplyObserverRigidbodyPose(
            Rigidbody3D body, bool applyPosition, Float3 targetPosition,
            bool applyRotation, Quaternion targetRotation,
            float positionToleranceSqr = POSE_VECTOR_EPSILON_SQR, float rotationTolerance = 0f)
        {
            if (body.IsNotValid())
                return;

            if (applyPosition)
            {
                if (Float3.LengthSquared((body.Position - targetPosition)) > positionToleranceSqr)
                    body.MovePosition(targetPosition);
            }

            if (applyRotation)
            {
                if (HasRotationChanged(body.Rotation, targetRotation, rotationTolerance))
                    body.MoveRotation(targetRotation);
            }

            if (body.IsKinematic)
                return;

            if (applyPosition)
            {
                NetworkRigidbodyPhysics.SetLinearVelocity(body, Float3.Zero);

                var accumulatedForce = body.GetAccumulatedForce();
                body.AddForce(-accumulatedForce, ForceMode.Force);
                if (body.UseGravity)
                    body.AddForce(-body.ScenePhysics.Gravity, ForceMode.Acceleration);
            }

            if (applyRotation)
            {
                NetworkRigidbodyPhysics.SetAngularVelocity(body, Float3.Zero);

                var accumulatedTorque = body.GetAccumulatedTorque();
                body.AddTorque(-accumulatedTorque, ForceMode.Force);
            }
        }


        private void OnFrameUpdate()
        {
            UpdateNT();

            if (_adaptiveDebugDump && _trs.IsValid())
            {
                var wp = _trs.Position;
                DebugDumpLine($"frame,time={Time.UnscaledTotalTime:F4},controller={_cachedIsController}," +
                              $"pos={wp.X:F4}|{wp.Y:F4}|{wp.Z:F4}");
            }
        }

        private void OnIsControlledChanged(bool isController)
        {
            _resting = false;
            InvalidateLatest();
            WakeAdaptiveRender();

            if (isController)
            {
                _hasLivePose = true;
                // The receive pipeline is inert while controlling; stale anchors and history
                // must not survive into a later return to observer rendering.
                ResetUnreliableRecvState();
            }
            else
            {
                _latestData = GetCurrentTransformData();
                RefreshLatestFrame();
                TeleportToData(_latestData);
                CacheCurrentPose();
            }
        }

        private void CacheCurrentPose()
        {
            if (_trs.IsNotValid())
                return;

            position = _trs.Position;
            rotation = _trs.Rotation;
            localScale = _trs.LocalScale;

            CaptureNetworkPosePosition(position);
            CaptureNetworkPoseRotation(rotation);
        }

        private void CaptureNetworkPosePosition(Float3 worldPosition)
        {
            var nparent = _syncPosition == SyncMode.Local ? _trs.Parent : null;
            _networkPosePositionParent = nparent;
            _networkPosePositionAnchor = nparent.IsValid()
                ? nparent.InverseTransformPoint(worldPosition)
                : worldPosition;
            _hasNetworkPoseAbsolute = false;
        }

        private void CaptureNetworkPosePosition(in Vector3WithParent sample)
        {
            CaptureNetworkPosePosition(sample.position);
            _hasNetworkPoseAbsolute = sample.TryGetAbsolute(out _networkPoseAbsolute);
        }

        private Float3 ResolveNetworkPosePosition()
        {
            if (_hasNetworkPoseAbsolute && TryResolvePositionTransform(out var positionTrs))
                return positionTrs.ToLocal(this, _networkPoseAbsolute);

            var nparent = _networkPosePositionParent;
            return _syncPosition == SyncMode.Local && nparent.IsValid() && _trs.Parent == nparent
                ? nparent.TransformPoint(_networkPosePositionAnchor)
                : position;
        }

        private void CaptureNetworkPoseRotation(Quaternion worldRotation)
        {
            var nparent = _syncRotation == SyncMode.Local ? _trs.Parent : null;
            _networkPoseRotationParent = nparent;
            _networkPoseRotationAnchor = nparent.IsValid()
                ? Quaternion.Inverse(nparent.Rotation) * worldRotation
                : worldRotation;
        }

        private Quaternion ResolveNetworkPoseRotation()
        {
            var nparent = _networkPoseRotationParent;
            return _syncRotation == SyncMode.Local && nparent.IsValid() && _trs.Parent == nparent
                ? nparent.Rotation * _networkPoseRotationAnchor
                : rotation;
        }

        private void UpdateNT()
        {
            if (!isSpawned)
                return;

            bool isLocalController = _cachedIsController;

            if (!isLocalController)
            {
                if (_resting && IsDynamicBody())
                    return;

                if (_resting && IsRawPoseUnchanged())
                    return;

                _resting = false;
                ApplyLerpedPosition();
            }

            RefreshLatestData();

            if (!isLocalController)
                _resting = IsInterpolationSettled();
        }

        private bool IsDynamicBody()
        {
            if (_hasRigidbody && _rb.IsValid() && !_rb.IsKinematic)
                return true;
            return false;
        }

        private bool IsRawPoseUnchanged()
        {
            ReadRawPose(out var pos, out var rot, out var scale);
            return _hasRawPose && pos.Equals(_rawPosition) && rot.Equals(_rawRotation) && scale.Equals(_rawScale);
        }

        private void InvalidateLatest()
        {
            _hasRawPose = false;
            _latestDirty = true;
        }

        private void RefreshLatestData()
        {
            ReadRawPose(out var pos, out var rot, out var scale);

            if (_hasRawPose && !_useAbsoluteFrame && pos.Equals(_rawPosition) && rot.Equals(_rawRotation) &&
                scale.Equals(_rawScale))
                return;

            _rawPosition = pos;
            _rawRotation = rot;
            _rawScale = scale;
            _hasRawPose = true;
            _latestDirty = true;
            _latestData = BuildTransformData(pos, rot, scale);
        }

        private bool IsInterpolationSettled()
        {
            if (TryResolvePositionTransform(out _))
                return false;

            return (!syncPosition || _position.bufferSize == 0) &&
                   (!syncRotation || _rotation.bufferSize == 0) &&
                   (!syncScale || _scale.bufferSize == 0);
        }

        private void ApplyLerpedPosition()
        {
            bool hasRigidbody = _hasRigidbody && _rb.IsValid();

            var worldPos = position;
            var worldRot = rotation;
            float positionTolerance = this.positionTolerance;
            float positionToleranceSqr = positionTolerance * positionTolerance;
            float rotationTolerance = this.rotationTolerance;
            bool applyTransformPosition = false;
            bool applyTransformRotation = false;

            if (syncPosition)
            {
                var positionSample = _position.Advance(Time.UnscaledDeltaTime);
                worldPos = positionSample.position;
                if (hasRigidbody)
                {
                    if (Float3.LengthSquared((_rb.Position - worldPos)) > positionToleranceSqr)
                        _rb.MovePosition(worldPos);
                }
                applyTransformPosition =
                    Float3.LengthSquared((_trs.Position - worldPos)) > positionToleranceSqr;
                position = worldPos;
                CaptureNetworkPosePosition(in positionSample);
            }

            if (syncRotation)
            {
                worldRot = _rotation.Advance(Time.UnscaledDeltaTime).rotation;
                if (hasRigidbody)
                {
                    if (HasRotationChanged(_rb.Rotation, worldRot, rotationTolerance))
                        _rb.MoveRotation(worldRot);
                }
                applyTransformRotation = HasRotationChanged(_trs.Rotation, worldRot, rotationTolerance);
                rotation = worldRot;
                CaptureNetworkPoseRotation(worldRot);
            }

            bool syncController = !hasRigidbody && _characterControllerPatch &&
                                  _controller.IsValid() && _controller.Enabled && _controller.GameObject.EnabledInHierarchy;
            if (syncController && applyTransformPosition)
            {
                // Toggling enabled recreates the controller and its trigger contacts every
                // frame, including while standing still. Move keeps those contacts alive.
                _controller.Move(worldPos - _trs.Position);
                applyTransformPosition =
                    Float3.LengthSquared((_trs.Position - worldPos)) > positionToleranceSqr;
            }

            switch (applyTransformPosition)
            {
                case true when applyTransformRotation:
                    _trs.SetPositionAndRotation(worldPos, worldRot);
                    break;
                case true:
                    _trs.Position = worldPos;
                    break;
                default:
                {
                    if (applyTransformRotation)
                        _trs.Rotation = worldRot;
                    break;
                }
            }

            if (syncScale)
            {
                var worldScale = _scale.Advance(Time.UnscaledDeltaTime).scale;
                var parentTrs = _trs.Parent;
                var ls = parentTrs.IsValid() ? ToLocalScale(worldScale, parentTrs.LossyScale, _trs.LocalScale) : worldScale;
                if (!_trs.LocalScale.Equals(ls))
                    _trs.LocalScale = ls;
                this.localScale = ls;
            }
        }

        // An axis the parent flattens keeps its current scale
        private static Float3 ToLocalScale(Float3 world, Float3 parent, Float3 current) => new(
            parent.X != 0f ? world.X / parent.X : current.X,
            parent.Y != 0f ? world.Y / parent.Y : current.Y,
            parent.Z != 0f ? world.Z / parent.Z : current.Z);

        private static bool HasRotationChanged(Quaternion current, Quaternion target, float tolerance)
        {
            float dot = Maths.Abs(Quaternion.Dot(current, target));
            if (tolerance <= 0f)
                return dot <= 0.999999f;
            float cosHalf = Maths.Cos(tolerance * 0.5f * Maths.Deg2Rad);
            return dot < cosHalf;
        }

        private NetworkTransformData GetCurrentTransformData()
        {
            ReadRawPose(out var pos, out var rot, out var scale);
            return BuildTransformData(pos, rot, scale);
        }

        private void ReadRawPose(out Float3 pos, out Quaternion rot, out Float3 scale)
        {
            if (_syncPosition == _syncRotation)
            {
                switch (_syncPosition)
                {
                    case SyncMode.World:
                        pos = _trs.Position;
                        rot = _trs.Rotation;
                        break;
                    case SyncMode.Local:
                        pos = _trs.LocalPosition;
                        rot = _trs.LocalRotation;
                        break;
                    case SyncMode.No:
                    default:
                        pos = Float3.Zero;
                        rot = Quaternion.Identity;
                        break;
                }
            }
            else
            {
                pos = _syncPosition switch
                {
                    SyncMode.World => _trs.Position,
                    SyncMode.Local => _trs.LocalPosition,
                    _ => Float3.Zero
                };

                rot = _syncRotation switch
                {
                    SyncMode.World => _trs.Rotation,
                    SyncMode.Local => _trs.LocalRotation,
                    _ => Quaternion.Identity
                };
            }

            scale = _syncScale ? _trs.LocalScale : default;
        }

        private NetworkTransformData BuildTransformData(Float3 pos, Quaternion rot, Float3 scale)
        {
            if (_useAbsoluteFrame)
                return new NetworkTransformData(null, positionTransform.ToAbsolute(this, pos), rot, scale);

            return new NetworkTransformData((CompressedVector3)pos, null, rot, scale);
        }

        private Transform _knownParent;

        internal void DetectParentChange()
        {
            var parent = _trs.Parent;
            if (ReferenceEquals(parent, _knownParent))
                return;

            _knownParent = parent;
            OnTransformParentChanged();
        }

        private void OnTransformParentChanged()
        {
            _resting = false;
            InvalidateLatest();

            if (!isSpawned)
                return;

            if (_isIgnoringParentChanges)
                return;

            if (_cachedIsController)
            {
                _latestData = GetCurrentTransformData();
                RefreshLatestFrame();
            }

            if (_syncPosition == SyncMode.Local && positionTransform != null)
            {
                bool wasAbsolute = _useAbsoluteFrame;
                ResolvePositionTransform();
                if (wasAbsolute != _useAbsoluteFrame)
                    ForceSync();
            }

            if (!_syncParent)
                return;

            HandleParentChanged(_trs.Parent);
        }

        private void HandleParentChanged(Transform parent)
        {
            if (networkManager.TryGetModule<HierarchyFactory>(isServer, out var factory) &&
                factory.TryGetHierarchy(sceneId, out var hierarchy))
            {
                hierarchy.OnParentChanged(this, parent);
            }
        }

        private bool _isIgnoringParentChanges;

        public void StartIgnoringParentChanges()
        {
            _isIgnoringParentChanges = true;
        }

        public void StopIgnoringParentChanges()
        {
            DetectParentChange();
            _isIgnoringParentChanges = false;
        }

        private void TeleportToData(NetworkTransformData data)
        {
            _resting = false;
            var p = _trs.Parent;

            if (syncPosition)
                _position.Teleport(MakePositionSample(p, data));

            if (syncRotation)
                _rotation.Teleport(new QuaternionWithParent(p, _syncRotation == SyncMode.Local, data.rotation));

            if (syncScale)
                _scale.Teleport(new ScaleWithParent(p, data.scale));
        }

        private NetworkTransformData _latestData;
        private NetworkTransformData _currentData;
        private NetworkTransformData _lastReadData;
        private NetworkTransformData _lastSentDelta;

        public void GatherState()
        {
            _currentData = _latestData;
            _currentFrame = _latestFrame;
            _currentParentId = _latestParentId;
        }

        public bool HasChanges()
        {
            return !_currentData.Equals(_lastSentDelta);
        }

        public void DeltaSave()
        {
            _lastSentDelta = _currentData;
        }

        private NetworkTransformState _capturedState;
        private bool _hasCapturedState;
        private uint _capturedRevision;
        private byte _sendGen;
        private byte _recvGen;
        private bool _hasRecvGen;
        private bool _hasAuthoritativeRecvGen;
        private long _lastAppliedOrder;
        private bool _hasAppliedSeq;

        internal ref readonly NetworkTransformState capturedState => ref _capturedState;

        internal uint capturedRevision => _capturedRevision;

        internal byte sendGen => _sendGen;

        private uint _sendGenEpoch;

        internal uint sendGenEpoch => _sendGenEpoch;

        internal NTEncodeCache unreliableEncodeCache;

        internal NTRecvHistory unreliableRecvHistory;

        internal int ntIndex = -1;

        internal NetworkID ntNid;

        internal bool ntRegistered;

        // Bumped on every registration so in-flight entries of a previous one are ignored.
        internal uint ntLife;

        internal int ntServerIndex = -1;

        // The modules this transform is registered with, so per-observer callbacks skip the lookups.
        internal NetworkTransformModule ntServerModule;
        internal NetworkTransformModule ntClientModule;

        internal int GetNTIndex(bool asServer) => asServer ? ntServerIndex : ntIndex;

        internal void SetNTIndex(bool asServer, int index)
        {
            if (asServer)
                ntServerIndex = index;
            else
                ntIndex = index;
        }

        internal void PromoteNTRegistrationToServer()
        {
            ntServerIndex = ntIndex;
            ntIndex = -1;
        }

        private void BumpSendGen()
        {
            _sendGen++;
            _sendGenEpoch++;

            if (TryGetNetworkTransformModule(out var ntModule) && id.HasValue)
                ntModule.ClearGenerationOverrides(id.Value);
        }

        private void BumpSendGen(PlayerID target)
        {
            if (TryGetNetworkTransformModule(out var ntModule) && id.HasValue)
                ntModule.PrepareTargetedReset(target, id.Value, _sendGen, _sendGenEpoch);

            _sendGen++;
            _sendGenEpoch++;
        }

        private bool TryGetNetworkTransformModule(out NetworkTransformModule ntModule)
        {
            ntModule = null;

            return networkManager.IsValid() &&
                   networkManager.TryGetModule<NetworkTransformFactory>(isServer, out var factory) &&
                   factory.TryGetModule(sceneId, out ntModule);
        }

        private void ResetUnreliableRecvState()
        {
            _hasRecvGen = false;
            _hasAuthoritativeRecvGen = false;
            _hasAppliedSeq = false;
            _hasLastAppliedState = false;
            ClearAdaptiveAnchors();
        }

        private NetworkTransformState _lastAppliedState;
        private ushort _lastAppliedSenderTick;
        private bool _hasLastAppliedState;

        private bool _hasLivePose;

        private const float CORRECTION_DECAY = 0.65f;
        private const float RENDER_RATE_GAIN = 0.2f;
        private const float RENDER_RATE_MAX_SLOWDOWN = 0.5f;
        private const float RENDER_RATE_MAX_CATCHUP = 1f;
        private const int ADAPTIVE_RENDER_BUFFER_TICKS = 1;

        private float _renderRel;
        private bool _hasRenderTimeline;

        private Float3 _corrPosOffset;
        private Quaternion _corrRotOffset = Quaternion.Identity;
        private Float3 _corrScaleOffset;
        private float _corrWeight;
        private NetworkTransformFrame _corrFrame;
        private NetworkID _corrParentId;
        private bool _hasCorrOffset;
        private bool _corrPending;
        private Double3 _corrPrevTarget;
        private bool _hasCorrPrevTarget;

        private NetworkTransformState _anchorState;
        private NetworkTransformVelocity _anchorVelocity;
        private uint _anchorLocalTick;
        private ushort _anchorSenderTick;
        private bool _hasAdaptiveAnchor;

        private NetworkTransformState _prevAnchorState;
        private NetworkTransformVelocity _prevAnchorVelocity;
        private ushort _prevAnchorSenderTick;
        private bool _hasPrevAnchor;

        private uint _lastAdaptiveTick;

        private bool _adaptiveResting;
        private NetworkTransformState _lastAdaptiveOutput;
        private bool _hasLastAdaptiveOutput;

        internal bool needsAdaptiveRender => _hasStrategy && !_cachedIsController && _hasAdaptiveAnchor && !_adaptiveResting;

        private void WakeAdaptiveRender()
        {
            _adaptiveResting = false;
            _hasLastAdaptiveOutput = false;
        }

        private const int RECV_HISTORY_SIZE = 32;

        [System.NonSerialized] private NetworkTransformState[] _recvStates;
        private ushort[] _recvTicks;
        private int _recvCount;
        private int _recvHead;

        private void PushReceivedSample(ushort senderTick, in NetworkTransformState state)
        {
            if (_recvStates == null)
            {
                _recvStates = ArrayPool<NetworkTransformState>.Shared.Rent(RECV_HISTORY_SIZE);
                _recvTicks = ArrayPool<ushort>.Shared.Rent(RECV_HISTORY_SIZE);
            }

            _recvHead = (_recvHead + 1) % RECV_HISTORY_SIZE;
            _recvStates[_recvHead] = state;
            _recvTicks[_recvHead] = senderTick;
            if (_recvCount < RECV_HISTORY_SIZE)
                _recvCount++;
        }

        private NetworkTransformState SampleReceivedHistory(ushort targetTick)
        {
            NetworkTransformState upperState = default;
            NetworkTransformState lowerState = default;
            ushort upperTick = 0;
            ushort lowerTick = 0;
            bool hasUpper = false;
            bool hasLower = false;

            NetworkTransformState prevState = default;
            ushort prevTick = 0;
            bool hasPrev = false;

            for (int i = 0; i < _recvCount; i++)
            {
                int idx = (_recvHead - i + RECV_HISTORY_SIZE) % RECV_HISTORY_SIZE;
                short diff = (short)(_recvTicks[idx] - targetTick);

                if (diff <= 0)
                {
                    lowerState = _recvStates[idx];
                    lowerTick = _recvTicks[idx];
                    hasLower = true;

                    if (i + 1 < _recvCount)
                    {
                        int prevIdx = (_recvHead - i - 1 + RECV_HISTORY_SIZE) % RECV_HISTORY_SIZE;
                        prevState = _recvStates[prevIdx];
                        prevTick = _recvTicks[prevIdx];
                        hasPrev = true;
                    }

                    break;
                }

                upperState = _recvStates[idx];
                upperTick = _recvTicks[idx];
                hasUpper = true;
            }

            if (!hasLower)
                return hasUpper ? upperState : _anchorState;

            if (!hasUpper || lowerTick == upperTick)
                return lowerState;

            short span = (short)(upperTick - lowerTick);
            if (span <= 0)
                return upperState;

            short into = (short)(targetTick - lowerTick);

            if (span > _adaptiveSpacing)
            {
                if (!hasPrev || prevState.frame != lowerState.frame ||
                    !prevState.parentId.Equals(lowerState.parentId))
                    return lowerState;

                int prevGap = (short)(lowerTick - prevTick);
                if (prevGap < 1)
                    return lowerState;

                var restChord = NetworkTransformVelocity.Derive(prevState, lowerState, prevGap);
                int steps = into < _adaptiveSpacing ? into : _adaptiveSpacing;
                return NetworkTransformVelocity.Predict(lowerState, restChord, steps);
            }

            if (lowerState.frame != upperState.frame || !lowerState.parentId.Equals(upperState.parentId))
            {
                if (!hasPrev || prevState.frame != lowerState.frame ||
                    !prevState.parentId.Equals(lowerState.parentId))
                    return lowerState;

                int prevGap = (short)(lowerTick - prevTick);
                if (prevGap < 1)
                    return lowerState;

                var chord = NetworkTransformVelocity.Derive(prevState, lowerState, prevGap);
                return NetworkTransformVelocity.Predict(lowerState, chord, into);
            }

            float t = into / (float)span;

            if (hasPrev && _activeStrategy != null &&
                _activeStrategy.TryReconstructState(prevState, lowerState, upperState, t, out var shaped))
                return shaped;

            return NetworkTransformVelocity.Lerp(lowerState, upperState, t);
        }

        private bool TryStrategyExtrapolation(int back, ushort targetTick, out NetworkTransformState result)
        {
            result = default;

            if (_recvCount < back + 3)
                return false;

            int i0 = (_recvHead - back + RECV_HISTORY_SIZE) % RECV_HISTORY_SIZE;
            int i1 = (i0 - 1 + RECV_HISTORY_SIZE) % RECV_HISTORY_SIZE;
            int i2 = (i1 - 1 + RECV_HISTORY_SIZE) % RECV_HISTORY_SIZE;

            int span = (short)(_recvTicks[i0] - _recvTicks[i1]);
            if (span < 2)
                return false;

            int rel = (short)(targetTick - _recvTicks[i0]);
            if (rel <= 0)
                return false;

            float t = (span + rel) / (float)span;
            return _activeStrategy.TryReconstructState(_recvStates[i2], _recvStates[i1], _recvStates[i0], t,
                out result);
        }

        private void ClearAdaptiveAnchors()
        {
            WakeAdaptiveRender();
            _hasAdaptiveAnchor = false;
            _hasPrevAnchor = false;
            _recvCount = 0;
            _hasLastSample = false;
            _hasRenderTimeline = false;
            _hasCorrOffset = false;
            _corrPending = false;
            _hasCorrPrevTarget = false;
            _seamOffset = Float3.Zero;
        }

        private void SetAdaptiveAnchor(in NetworkTransformState state, in NetworkTransformVelocity velocity)
        {
            WakeAdaptiveRender();
            var nm = networkManager;
            uint localTick = nm.IsValid() && nm.tickModule != null ? nm.tickModule.localTick : 0u;

            if (_hasAdaptiveAnchor)
            {
                _prevAnchorState = _anchorState;
                _prevAnchorVelocity = _anchorVelocity;
                _prevAnchorSenderTick = _anchorSenderTick;
                _hasPrevAnchor = true;
                _corrPending = true;
            }

            _anchorState = state;
            _anchorVelocity = velocity;
            _anchorLocalTick = localTick;
            _anchorSenderTick = _lastAppliedSenderTick;
            _hasAdaptiveAnchor = true;
        }

        private System.IO.StreamWriter _debugWriter;

        internal bool adaptiveDebugDumpEnabled => _adaptiveDebugDump;

        /// <summary>
        /// Diagnostic: writes a per-tick adaptive sync log for this transform to
        /// <c>&lt;temp&gt;/network_transform_debug/</c> until disabled. Enable at runtime on the
        /// sender's own transform and on the observer's remote transform while reproducing
        /// an issue, then send the files to support. Also available from the component's
        /// context menu.
        /// </summary>
        public void SetAdaptiveDebugDump(bool enabled)
        {
            if (_adaptiveDebugDump == enabled)
                return;

            _adaptiveDebugDump = enabled;

            if (enabled)
            {
                Debug.Log($"[NT DEBUG] dump enabled for '{Name}'");
            }
            else if (_debugWriter != null)
            {
                _debugWriter.Dispose();
                _debugWriter = null;
                Debug.Log($"[NT DEBUG] dump disabled for '{Name}', file closed");
            }
        }

        [Button("Adaptive Debug Dump/Enable")]
        private void EnableAdaptiveDebugDump() => SetAdaptiveDebugDump(true);

        [Button("Adaptive Debug Dump/Disable")]
        private void DisableAdaptiveDebugDump() => SetAdaptiveDebugDump(false);

        internal static string DebugPos(in NetworkTransformState state)
        {
            if (state.data.absolutePosition.HasValue)
            {
                var a = state.data.absolutePosition.Value;
                return $"abs:{a.X:F4}|{a.Y:F4}|{a.Z:F4}";
            }

            var p = state.data.position;
            return p.HasValue ? $"{p.Value.x.value:F4}|{p.Value.y.value:F4}|{p.Value.z.value:F4}" : "na";
        }

        protected override void OnDispose()
        {
            base.OnDispose();

            if (_debugWriter != null)
            {
                _debugWriter.Dispose();
                _debugWriter = null;
            }
        }

        internal void DebugDumpLine(string line)
        {
            if (!_adaptiveDebugDump)
                return;

            if (_debugWriter == null)
            {
                var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "network_transform_debug");
                System.IO.Directory.CreateDirectory(dir);
                string role = isServer ? "server" : "client";
                int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                var path = System.IO.Path.Combine(dir, $"nt_{role}_{Name}_{pid}.log");
                _debugWriter = new System.IO.StreamWriter(path, false) { AutoFlush = true };
                _debugWriter.WriteLine(
                    $"start,time={System.DateTime.Now:HH:mm:ss.fff},level={_adaptiveSynchronization}," +
                    $"tickRate={(networkManager.IsValid() && networkManager.tickModule != null ? networkManager.tickModule.tickRate : 0)}," +
                    $"spacing={_adaptiveSpacing},owner={owner},isServer={isServer},isController={_cachedIsController}");
                Debug.Log($"[NT DEBUG] dumping to {path}");
            }

            _debugWriter.WriteLine(line);
        }

        internal bool TryTickAdaptiveRender(uint localTick, ushort vouchedTick, bool hasVouched,
            out NetworkTransformState state)
        {
            state = default;

            if (!_hasStrategy || _cachedIsController || !_hasAdaptiveAnchor || _adaptiveResting)
                return false;

            if (_lastAdaptiveTick == localTick)
                return false;

            _lastAdaptiveTick = localTick;

            long maxAhead = _adaptiveSpacing;
            float targetRel;

            if (hasVouched)
            {
                targetRel = (short)(vouchedTick - _lastAppliedSenderTick) - ADAPTIVE_RENDER_BUFFER_TICKS;
            }
            else
            {
                long age = (long)localTick - _anchorLocalTick;
                if (age < 0)
                    age = 0;
                targetRel = age - _adaptiveSpacing;
            }

            if (targetRel > maxAhead)
                targetRel = maxAhead;

            if (!_hasRenderTimeline || Maths.Abs(targetRel - _renderRel) > maxAhead + _adaptiveSpacing)
            {
                _renderRel = targetRel;
                _hasRenderTimeline = true;
            }
            else
            {
                float rate = 1f + Maths.Clamp((targetRel - _renderRel) * RENDER_RATE_GAIN,
                    -RENDER_RATE_MAX_SLOWDOWN, RENDER_RATE_MAX_CATCHUP);
                _renderRel += rate;
                if (_renderRel > maxAhead)
                    _renderRel = maxAhead;
            }

            int relFloor = Maths.FloorToInt(_renderRel);
            float frac = _renderRel - relFloor;
            ushort tickA = (ushort)(_lastAppliedSenderTick + relFloor);
            ushort tickB = (ushort)(tickA + 1);

            var target = SampleAdaptiveAt(relFloor, tickA);
            if (frac > 0f)
            {
                var next = SampleAdaptiveAt(relFloor + 1, tickB);
                if (next.frame == target.frame && next.parentId.Equals(target.parentId))
                    target = NetworkTransformVelocity.Lerp(target, next, frac);
            }

            if (_hasPrevAnchor &&
                (_prevAnchorState.frame != _anchorState.frame ||
                 !_prevAnchorState.parentId.Equals(_anchorState.parentId)))
            {
                _hasPrevAnchor = false;
                _corrPending = false;
            }

            if (_corrPending && _hasPrevAnchor &&
                target.frame == _anchorState.frame && target.parentId.Equals(_anchorState.parentId))
            {
                long prevAge = (short)(tickA - _prevAnchorSenderTick);

                if (prevAge > 0)
                {
                    if (prevAge > maxAhead + _adaptiveSpacing)
                        prevAge = maxAhead + _adaptiveSpacing;

                    var old = SampleOldAnchorAt(tickA, (int)prevAge);
                    if (frac > 0f)
                    {
                        var oldNext = SampleOldAnchorAt(tickB, (int)prevAge + 1);
                        if (oldNext.frame == old.frame && oldNext.parentId.Equals(old.parentId))
                            old = NetworkTransformVelocity.Lerp(old, oldNext, frac);
                    }

                    if (old.frame == target.frame && old.parentId.Equals(target.parentId))
                        CaptureCorrectionOffset(old, target);
                }
            }

            _corrPending = false;
            _hasPrevAnchor = false;

            if (_hasCorrOffset && (target.frame != _corrFrame || !target.parentId.Equals(_corrParentId)))
                _hasCorrOffset = false;

            if (_hasCorrOffset)
            {
                float posStep = 0f;
                Double3 curTarget = default;
                bool hasCurTarget = true;

                if (target.data.position.HasValue)
                {
                    var tp = target.data.position.Value;
                    curTarget = new Double3(tp.x.value, tp.y.value, tp.z.value);
                }
                else if (target.data.absolutePosition.HasValue)
                {
                    curTarget = target.data.absolutePosition.Value;
                }
                else
                {
                    hasCurTarget = false;
                }

                if (hasCurTarget)
                {
                    if (_hasCorrPrevTarget)
                        posStep = (float)Double3.Length(curTarget - _corrPrevTarget);
                    _corrPrevTarget = curTarget;
                    _hasCorrPrevTarget = true;
                }

                // Cap the shrink at the target's own speed so a seam slows the render down
                // instead of playing the motion backwards.
                var nmc = networkManager;
                float corrTickDelta = nmc.IsValid() && nmc.tickModule != null ? nmc.tickModule.tickDelta : 1f / 30f;
                float posCap = Maths.Max(posStep, corrTickDelta * 0.25f);
                float posMag = Float3.Length(_corrPosOffset);
                if (posMag > 0f)
                {
                    float shrink = Maths.Min(posMag * (1f - CORRECTION_DECAY), posCap);
                    _corrPosOffset *= (posMag - shrink) / posMag;
                }

                _corrWeight *= CORRECTION_DECAY;
                if (_corrWeight < 0.02f && Float3.LengthSquared(_corrPosOffset) < 1e-8f)
                    _hasCorrOffset = false;
                else
                    ApplyCorrectionOffset(ref target);
            }

            if (_adaptiveDebugDump)
            {
                string vouchRel = hasVouched ? ((short)(vouchedTick - _lastAppliedSenderTick)).ToString(CultureInfo.InvariantCulture) : "na";
                string newestRel = _recvCount > 0
                    ? ((short)(_recvTicks[_recvHead] - _lastAppliedSenderTick)).ToString(CultureInfo.InvariantCulture)
                    : "na";
                DebugDumpLine(
                    $"render,localTick={localTick},anchor={_lastAppliedSenderTick},rel={_renderRel:F2},target={targetRel:F2}," +
                    $"vouchRel={vouchRel},newestRel={newestRel},recvCount={_recvCount},extrap={relFloor >= 0}," +
                    $"corr={(_hasCorrOffset ? _corrWeight : 0f):F3},corrPosMag={Float3.Length(_corrPosOffset):F4}," +
                    $"pos={DebugPos(target)}");
            }

            if (_hasLastAdaptiveOutput && !_hasCorrOffset && _renderRel >= maxAhead &&
                _seamOffset.Equals(Float3.Zero) && target.Equals(_lastAdaptiveOutput))
            {
                _adaptiveResting = true;
                return false;
            }

            _lastAdaptiveOutput = target;
            _hasLastAdaptiveOutput = true;
            state = target;
            return true;
        }

        private void CaptureCorrectionOffset(in NetworkTransformState old, in NetworkTransformState target)
        {
            var posDelta = Float3.Zero;
            if (old.data.position.HasValue && target.data.position.HasValue)
            {
                var op = old.data.position.Value;
                var tp = target.data.position.Value;
                posDelta = new Float3(op.x.value - tp.x.value, op.y.value - tp.y.value, op.z.value - tp.z.value);
            }
            else if (old.data.absolutePosition.HasValue && target.data.absolutePosition.HasValue)
            {
                var d = old.data.absolutePosition.Value - target.data.absolutePosition.Value;
                posDelta = new Float3((float)d.X, (float)d.Y, (float)d.Z);
            }

            var oRot = old.data.rotation;
            var tRot = target.data.rotation;
            var rotDelta = Quaternion.Normalize(new Quaternion(oRot.x, oRot.y, oRot.z, oRot.w)) *
                           Quaternion.Inverse(Quaternion.Normalize(new Quaternion(tRot.x, tRot.y, tRot.z, tRot.w)));

            var oScale = old.data.scale;
            var tScale = target.data.scale;
            var scaleDelta = new Float3(oScale.x.value - tScale.x.value, oScale.y.value - tScale.y.value,
                oScale.z.value - tScale.z.value);

            if (_hasCorrOffset)
            {
                posDelta += _corrPosOffset;
                rotDelta = Quaternion.Slerp(Quaternion.Identity, _corrRotOffset, _corrWeight) * rotDelta;
                scaleDelta += _corrScaleOffset * _corrWeight;
            }

            if (Float3.LengthSquared(posDelta) > MAX_SEAM_DISTANCE * MAX_SEAM_DISTANCE)
            {
                _hasCorrOffset = false;
                _hasCorrPrevTarget = false;
                return;
            }

            _corrPosOffset = posDelta;
            _corrRotOffset = rotDelta;
            _corrScaleOffset = scaleDelta;
            _corrWeight = 1f;
            _corrFrame = target.frame;
            _corrParentId = target.parentId;
            _hasCorrOffset = true;
        }

        // Beyond this seam size the pose is treated as an intentional teleport and snaps instead.
        private const float MAX_SEAM_DISTANCE = 10f;

        private void SeedSeamCorrection(in NetworkTransformState state, Transform p)
        {
            if (!syncPosition)
                return;

            Float3 posOffset;

            if (state.data.absolutePosition.HasValue)
            {
                if (!TryResolvePositionTransform(out var frame))
                    return;

                var d = frame.ToAbsolute(this, position) - state.data.absolutePosition.Value;
                posOffset = new Float3((float)d.X, (float)d.Y, (float)d.Z);
            }
            else if (state.data.position.HasValue)
            {
                bool isLocal = _syncPosition == SyncMode.Local && p.IsValid();
                var renderedPos = isLocal ? p.InverseTransformPoint(position) : position;
                var sp = state.data.position.Value;
                posOffset = renderedPos - new Float3(sp.x.value, sp.y.value, sp.z.value);
            }
            else
            {
                return;
            }

            if (Float3.LengthSquared(posOffset) > MAX_SEAM_DISTANCE * MAX_SEAM_DISTANCE)
                return;

            var renderedRot = _syncRotation == SyncMode.Local && p.IsValid()
                ? Quaternion.Inverse(p.Rotation) * rotation
                : rotation;
            var tr = state.data.rotation;
            var rotOffset = renderedRot *
                            Quaternion.Inverse(Quaternion.Normalize(new Quaternion(tr.x, tr.y, tr.z, tr.w)));

            _corrPosOffset = posOffset;
            _corrRotOffset = rotOffset;
            _corrScaleOffset = Float3.Zero;
            _corrWeight = 1f;
            _corrFrame = state.frame;
            _corrParentId = state.parentId;
            _hasCorrOffset = true;
            _hasCorrPrevTarget = false;
        }

        private void ApplyCorrectionOffset(ref NetworkTransformState target)
        {
            if (target.data.position.HasValue && _corrPosOffset != Float3.Zero)
            {
                var p = target.data.position.Value;
                var pos = new Float3(p.x.value, p.y.value, p.z.value) + _corrPosOffset;
                target.data.position = (CompressedVector3)pos;
            }
            else if (target.data.absolutePosition.HasValue && _corrPosOffset != Float3.Zero)
            {
                var ap = target.data.absolutePosition.Value;
                target.data.absolutePosition = new Double3(
                    ap.X + _corrPosOffset.X, ap.Y + _corrPosOffset.Y, ap.Z + _corrPosOffset.Z);
            }

            if (Maths.Abs(_corrRotOffset.W) < 0.9999999f)
            {
                var r = target.data.rotation;
                var rot = Quaternion.Slerp(Quaternion.Identity, _corrRotOffset, _corrWeight) *
                          new Quaternion(r.x, r.y, r.z, r.w);
                r.x = new NormalizedFloat(rot.X);
                r.y = new NormalizedFloat(rot.Y);
                r.z = new NormalizedFloat(rot.Z);
                r.w = new NormalizedFloat(rot.W);
                target.data.rotation = r;
            }

            if (_corrScaleOffset != Float3.Zero)
            {
                var s = target.data.scale;
                var scale = new Float3(s.x.value, s.y.value, s.z.value) + _corrScaleOffset * _corrWeight;
                target.data.scale = scale;
            }
        }

        private NetworkTransformState SampleAdaptiveAt(int rel, ushort tick)
        {
            if (rel < 0)
                return SampleReceivedHistory(tick);

            return TryStrategyExtrapolation(0, tick, out var shaped)
                ? shaped
                : NetworkTransformVelocity.Predict(_anchorState, _anchorVelocity, rel);
        }

        private NetworkTransformState SampleOldAnchorAt(ushort tick, int prevAge)
        {
            return TryStrategyExtrapolation(1, tick, out var shaped)
                ? shaped
                : NetworkTransformVelocity.Predict(_prevAnchorState, _prevAnchorVelocity, prevAge);
        }

        private const float SEAM_OFFSET_DECAY = 0.8f;

        private NetworkTransformFrame _lastSampleFrame;
        private NetworkID _lastSampleParentId;
        private Float3 _lastSampleWorldPos;
        private Float3 _seamOffset;
        private bool _hasLastSample;

        internal void ApplyAdaptiveSample(in NetworkTransformState state, NetworkIdentity frameParent)
        {
            if (_adaptiveDebugDump)
                DebugDumpLine($"sample,pos={DebugPos(state)},seam={Float3.Length(_seamOffset):F4}");

            var p = state.frame switch
            {
                NetworkTransformFrame.LocalIdentity => frameParent.Transform,
                NetworkTransformFrame.LocalStatic => _trs.Parent,
                _ => null
            };

            if (syncPosition && state.data.position.HasValue)
            {
                var quantized = state.data.position.Value;
                var localPos = new Float3(quantized.x.value, quantized.y.value, quantized.z.value);
                bool isLocal = _syncPosition == SyncMode.Local && p.IsValid();
                var world = isLocal ? p.TransformPoint(localPos) : localPos;

                if (_hasLastSample &&
                    (state.frame != _lastSampleFrame || !state.parentId.Equals(_lastSampleParentId)))
                    _seamOffset += _lastSampleWorldPos - world;

                _lastSampleFrame = state.frame;
                _lastSampleParentId = state.parentId;

                if (Float3.LengthSquared(_seamOffset) > 0.000001f)
                {
                    _seamOffset *= SEAM_OFFSET_DECAY;
                    world += _seamOffset;

                    var adjusted = state;
                    adjusted.data.position = (CompressedVector3)(isLocal ? p.InverseTransformPoint(world) : world);
                    _lastSampleWorldPos = world;
                    _hasLastSample = true;
                    AddStateToBuffers(adjusted, p);
                    return;
                }

                _seamOffset = Float3.Zero;
                _lastSampleWorldPos = world;
                _hasLastSample = true;
            }

            AddStateToBuffers(state, p);
        }

        private void TeleportBuffers(in NetworkTransformState state, Transform p)
        {
            _resting = false;

            if (syncPosition)
                _position.Teleport(MakePositionSample(p, state.data));

            if (syncRotation)
                _rotation.Teleport(new QuaternionWithParent(p, _syncRotation == SyncMode.Local, state.data.rotation));

            if (syncScale)
                _scale.Teleport(new ScaleWithParent(p, state.data.scale));
        }

        private void AddStateToBuffers(in NetworkTransformState state, Transform p)
        {
            _resting = false;

            if (syncPosition)
                _position.Add(MakePositionSample(p, state.data));

            if (syncRotation)
                _rotation.Add(new QuaternionWithParent(p, _syncRotation == SyncMode.Local, state.data.rotation));

            if (syncScale)
                _scale.Add(new ScaleWithParent(p, state.data.scale));
        }

        internal void ResetUnreliableStream()
        {
            BumpSendGen();
            ResetUnreliableRecvState();
        }

        private bool ForceAdoptRecvGen(byte gen)
        {
            bool alreadyAhead = _hasRecvGen && _hasAppliedSeq && gen == _recvGen;

            _recvGen = gen;
            _hasRecvGen = true;
            _hasAuthoritativeRecvGen = true;

            if (!alreadyAhead)
                _hasAppliedSeq = false;

            return !alreadyAhead;
        }

        private Transform _cachedParentTrs;
        private NetworkIdentity _cachedParentIdentity;
        private NetworkTransformFrame _latestFrame;
        private NetworkID _latestParentId;
        private NetworkTransformFrame _currentFrame;
        private NetworkID _currentParentId;

        private void RefreshLatestFrame()
        {
            var p = _trs.Parent;

            if (!ReferenceEquals(p, _cachedParentTrs))
            {
                _cachedParentTrs = p;
                _cachedParentIdentity = p.IsValid() && p.GameObject.TryGetComponent<NetworkIdentity>(out var found) ? found : null;
            }

            var parentIdentity = _cachedParentIdentity;
            NetworkTransformFrame frame;
            NetworkID parentId;

            if (_syncParent && parentIdentity.IsValid() && parentIdentity.isSpawned && parentIdentity.id.HasValue)
            {
                frame = NetworkTransformFrame.LocalIdentity;
                parentId = parentIdentity.id.Value;
            }
            else
            {
                frame = p.IsValid() ? NetworkTransformFrame.LocalStatic : NetworkTransformFrame.World;
                parentId = default;
            }

            if (frame == _latestFrame && parentId.Equals(_latestParentId))
                return;

            _latestFrame = frame;
            _latestParentId = parentId;
            _latestDirty = true;
        }

        private const int CAPTURE_HISTORY_SIZE = 32;

        [System.NonSerialized] private NetworkTransformState[] _historyStates;
        private ushort[] _historyTicks;
        private bool[] _historyUsed;

        internal bool TryGetCapturedAt(ushort tick, out NetworkTransformState state)
        {
            int slot = tick % CAPTURE_HISTORY_SIZE;
            if (_historyUsed != null && _historyUsed[slot] && _historyTicks[slot] == tick)
            {
                state = _historyStates[slot];
                return true;
            }

            state = default;
            return false;
        }

        internal void CaptureUnreliableState()
        {
            var nm = networkManager;
            ushort tick = nm.IsValid() && nm.tickModule != null ? (ushort)nm.tickModule.localTick : (ushort)0;
            CaptureUnreliableState(tick, false);
        }

        internal void CaptureUnreliableState(ushort tick)
        {
            CaptureUnreliableState(tick, true);
        }

        private void CaptureUnreliableState(ushort tick, bool recordHistory)
        {
            var state = currentState;

            if (!syncPosition)
            {
                state.data.position = default(CompressedVector3);
                state.data.absolutePosition = null;
            }

            if (!syncRotation)
                state.data.rotation = Quaternion.Identity;

            if (!syncScale)
                state.data.scale = default;

            if (!usesNetworkFrame)
            {
                state.frame = NetworkTransformFrame.World;
                state.parentId = default;
            }

            if (!_hasCapturedState || !_capturedState.Equals(state))
            {
                _capturedState = state;
                _capturedRevision++;
                _hasCapturedState = true;
            }

            if (recordHistory)
                RecordCapturedHistory(tick);
        }

        internal void GatherAndCapture(ushort tick)
        {
            // A reparent applied by Hierarchy inside the tick only invalidates the pose, so the frame
            // refreshed below would otherwise be paired with a position still expressed in the old frame.
            if (!_hasRawPose)
                RefreshLatestData();

            RefreshLatestFrame();

            if (_hasCapturedState && !_latestDirty)
            {
                RecordCapturedHistory(tick);
                return;
            }

            _latestDirty = false;
            GatherState();
            CaptureUnreliableState(tick, true);
            DeltaSave();
        }

        private void RecordCapturedHistory(ushort tick)
        {
            if (_historyStates == null)
            {
                _historyStates = ArrayPool<NetworkTransformState>.Shared.Rent(CAPTURE_HISTORY_SIZE);
                _historyTicks = ArrayPool<ushort>.Shared.Rent(CAPTURE_HISTORY_SIZE);
                _historyUsed = ArrayPool<bool>.Shared.Rent(CAPTURE_HISTORY_SIZE);
                Array.Clear(_historyUsed, 0, _historyUsed.Length);
            }

            int slot = tick % CAPTURE_HISTORY_SIZE;
            _historyStates[slot] = _capturedState;
            _historyTicks[slot] = tick;
            _historyUsed[slot] = true;
        }

        private void ReleaseUnreliableHistory()
        {
            if (_recvStates != null)
            {
                ArrayPool<NetworkTransformState>.Shared.Return(_recvStates);
                ArrayPool<ushort>.Shared.Return(_recvTicks);
                _recvStates = null;
                _recvTicks = null;
            }

            _recvCount = 0;
            _recvHead = 0;

            if (_historyStates != null)
            {
                ArrayPool<NetworkTransformState>.Shared.Return(_historyStates);
                ArrayPool<ushort>.Shared.Return(_historyTicks);
                ArrayPool<bool>.Shared.Return(_historyUsed);
                _historyStates = null;
                _historyTicks = null;
                _historyUsed = null;
            }
        }

        private bool usesNetworkFrame => _syncPosition == SyncMode.Local ||
                                         _syncRotation == SyncMode.Local ||
                                         _syncScale;

        private NetworkTransformState currentState => new NetworkTransformState
        {
            data = _currentData,
            frame = _currentFrame,
            parentId = _currentParentId
        };

        private void RefreshCurrentState()
        {
            InvalidateLatest();
            _currentData = GetCurrentTransformData();
            _latestData = _currentData;
            RefreshLatestFrame();
            _currentFrame = _latestFrame;
            _currentParentId = _latestParentId;
        }

        private void AdoptState(in NetworkTransformState state)
        {
            InvalidateLatest();
            _hasLastAppliedState = false;
            ClearAdaptiveAnchors();
            _lastReadData = state.data;
            _currentData = state.data;
            _latestData = state.data;
            _latestFrame = state.frame;
            _latestParentId = state.parentId;
            _currentFrame = state.frame;
            _currentParentId = state.parentId;
        }

        private Transform ResolveFrameParent(in NetworkTransformState state)
        {
            switch (state.frame)
            {
                case NetworkTransformFrame.LocalIdentity:
                    if (networkManager.TryGetModule<HierarchyFactory>(isServer, out var factory) &&
                        factory.TryGetIdentity(sceneId, state.parentId, out var identity) && identity.IsValid())
                        return identity.Transform;
                    return _trs.Parent;
                case NetworkTransformFrame.LocalStatic:
                    return _trs.Parent;
                case NetworkTransformFrame.World:
                default:
                    return null;
            }
        }

        private void TeleportToState(in NetworkTransformState state)
        {
            _resting = false;
            var p = ResolveFrameParent(state);

            if (syncPosition)
                _position.Teleport(MakePositionSample(p, state.data));

            if (syncRotation)
                _rotation.Teleport(new QuaternionWithParent(p, _syncRotation == SyncMode.Local, state.data.rotation));

            if (syncScale)
                _scale.Teleport(new ScaleWithParent(p, state.data.scale));
        }

        internal bool CanDeltaAgainst(in NetworkTransformState baseline)
        {
            return baseline.data.absolutePosition.HasValue == _capturedState.data.absolutePosition.HasValue;
        }

        internal void WriteAbsoluteState(BitPacker packer)
        {
            var state = _capturedState;

            if (usesNetworkFrame)
            {
                packer.WriteBits((ulong)state.frame, 2);
                if (state.frame == NetworkTransformFrame.LocalIdentity)
                    Packer<NetworkID>.Write(packer, state.parentId);
            }

            if (syncPosition)
            {
                bool isAbsolute = state.data.absolutePosition.HasValue;
                packer.WriteBits(isAbsolute ? 1UL : 0UL, 1);

                if (isAbsolute)
                    Packer<Double3>.Write(packer, state.data.absolutePosition.Value);
                else
                    Packer<CompressedVector3>.Write(packer, state.data.position.GetValueOrDefault());
            }

            if (syncRotation)
                Packer<PackedQuaternion>.Write(packer, state.data.rotation);

            if (syncScale)
                Packer<CompressedVector3>.Write(packer, state.data.scale);
        }

        internal NetworkTransformState ReadAbsoluteState(BitPacker packer)
        {
            var state = default(NetworkTransformState);

            if (usesNetworkFrame)
            {
                state.frame = (NetworkTransformFrame)packer.ReadBits(2);
                if (state.frame == NetworkTransformFrame.LocalIdentity)
                    Packer<NetworkID>.Read(packer, ref state.parentId);
            }
            else
            {
                state.frame = NetworkTransformFrame.World;
            }

            if (syncPosition)
            {
                bool isAbsolute = packer.ReadBits(1) == 1;
                if (isAbsolute)
                {
                    Double3 pos = default;
                    Packer<Double3>.Read(packer, ref pos);
                    state.data.absolutePosition = pos;
                }
                else
                {
                    CompressedVector3 pos = default;
                    Packer<CompressedVector3>.Read(packer, ref pos);
                    state.data.position = pos;
                }
            }
            else
            {
                state.data.position = default(CompressedVector3);
            }

            if (syncRotation)
                Packer<PackedQuaternion>.Read(packer, ref state.data.rotation);
            else
                state.data.rotation = Quaternion.Identity;

            if (syncScale)
                Packer<CompressedVector3>.Read(packer, ref state.data.scale);

            return state;
        }

        // Prediction residuals are mostly a few hundred millimetres: Exp-Golomb grows one bit per
        // doubling instead of a byte per seven bits.
        private const int RESIDUAL_GOLOMB_K = 5;

        internal static void WriteResidual(BitPacker packer, int residual)
        {
            if (residual == 0)
            {
                packer.WriteBit(false);
                return;
            }

            packer.WriteBit(true);
            long r = residual;
            ulong x = (ulong)((r << 1) ^ (r >> 63)) - 1 + (1UL << RESIDUAL_GOLOMB_K);
            int high = 63 - PackingIntegers.CountLeadingZeroBits(x);
            int q = high - RESIDUAL_GOLOMB_K;
            for (int i = 0; i < q; i++)
                packer.WriteBit(false);
            packer.WriteBit(true);
            packer.WriteBits(x & ((1UL << high) - 1), (byte)high);
        }

        internal static int ReadResidual(BitPacker packer)
        {
            if (!packer.ReadBit())
                return 0;

            int q = 0;
            while (!packer.ReadBit())
            {
                if (++q > 40)
                    throw new System.OverflowException("Position residual too long");
            }

            int high = q + RESIDUAL_GOLOMB_K;
            ulong x = (1UL << high) | packer.ReadBits((byte)high);
            ulong z = x - (1UL << RESIDUAL_GOLOMB_K) + 1;
            long r = (long)(z >> 1) ^ -(long)(z & 1);
            return (int)r;
        }

        private static void WritePositionResidual(BitPacker packer, in CompressedVector3 predicted, in CompressedVector3 value)
        {
            WriteResidual(packer, value.x.rounded - predicted.x.rounded);
            WriteResidual(packer, value.y.rounded - predicted.y.rounded);
            WriteResidual(packer, value.z.rounded - predicted.z.rounded);
        }

        private static CompressedVector3 ReadPositionResidual(BitPacker packer, in CompressedVector3 predicted)
        {
            int x = predicted.x.rounded + ReadResidual(packer);
            int y = predicted.y.rounded + ReadResidual(packer);
            int z = predicted.z.rounded + ReadResidual(packer);
            return new CompressedVector3(new CompressedFloat(x), new CompressedFloat(y), new CompressedFloat(z));
        }

        internal void WriteDeltaState(BitPacker packer, in NetworkTransformState baseline, in NetworkTransformState predicted)
        {
            var state = _capturedState;

            if (usesNetworkFrame)
            {
                bool sameFrame = state.frame == baseline.frame && state.parentId.Equals(baseline.parentId);
                packer.WriteBits(sameFrame ? 1UL : 0UL, 1);
                if (!sameFrame)
                {
                    packer.WriteBits((ulong)state.frame, 2);
                    if (state.frame == NetworkTransformFrame.LocalIdentity)
                        DeltaPacker<NetworkID>.Write(packer, baseline.parentId, state.parentId);
                }
            }

            if (syncPosition)
            {
                if (state.data.absolutePosition.HasValue)
                {
                    var oldPos = baseline.data.absolutePosition.GetValueOrDefault();
                    var newPos = state.data.absolutePosition.GetValueOrDefault();
                    bool changed = !oldPos.Equals(newPos);
                    packer.WriteBits(changed ? 1UL : 0UL, 1);
                    if (changed)
                        DeltaPacker<Double3>.Write(packer, oldPos, newPos);
                }
                else
                {
                    var newPos = state.data.position.GetValueOrDefault();
                    bool changed = !baseline.data.position.GetValueOrDefault().Equals(newPos);
                    packer.WriteBits(changed ? 1UL : 0UL, 1);
                    if (changed)
                        WritePositionResidual(packer, predicted.data.position.GetValueOrDefault(), newPos);
                }
            }

            if (syncRotation)
            {
                bool changed = !state.data.rotation.Equals(baseline.data.rotation);
                packer.WriteBits(changed ? 1UL : 0UL, 1);
                if (changed)
                    DeltaPacker<PackedQuaternion>.Write(packer, predicted.data.rotation, state.data.rotation);
            }

            if (syncScale)
            {
                bool changed = !state.data.scale.Equals(baseline.data.scale);
                packer.WriteBits(changed ? 1UL : 0UL, 1);
                if (changed)
                    DeltaPacker<CompressedVector3>.Write(packer, predicted.data.scale, state.data.scale);
            }
        }

        internal NetworkTransformState ReadDeltaState(BitPacker packer, in NetworkTransformState baseline, in NetworkTransformState predicted)
        {
            var state = default(NetworkTransformState);

            if (usesNetworkFrame)
            {
                bool sameFrame = packer.ReadBits(1) == 1;
                if (sameFrame)
                {
                    state.frame = baseline.frame;
                    state.parentId = baseline.parentId;
                }
                else
                {
                    state.frame = (NetworkTransformFrame)packer.ReadBits(2);
                    if (state.frame == NetworkTransformFrame.LocalIdentity)
                    {
                        state.parentId = baseline.parentId;
                        DeltaPacker<NetworkID>.Read(packer, baseline.parentId, ref state.parentId);
                    }
                }
            }
            else
            {
                state.frame = NetworkTransformFrame.World;
            }

            state.data = baseline.data;

            if (syncPosition && packer.ReadBits(1) == 1)
            {
                if (baseline.data.absolutePosition.HasValue)
                {
                    var oldPos = baseline.data.absolutePosition.Value;
                    var newPos = oldPos;
                    DeltaPacker<Double3>.Read(packer, oldPos, ref newPos);
                    state.data.absolutePosition = newPos;
                }
                else
                {
                    state.data.position = ReadPositionResidual(packer, predicted.data.position.GetValueOrDefault());
                }
            }

            if (syncRotation && packer.ReadBits(1) == 1)
            {
                state.data.rotation = predicted.data.rotation;
                DeltaPacker<PackedQuaternion>.Read(packer, predicted.data.rotation, ref state.data.rotation);
            }

            if (syncScale && packer.ReadBits(1) == 1)
            {
                var refScale = predicted.data.scale;
                var newScale = refScale;
                DeltaPacker<CompressedVector3>.Read(packer, refScale, ref newScale);
                state.data.scale = newScale;
            }

            return state;
        }

        internal bool TryApplyUnreliableState(in NetworkTransformState state, byte gen, long packetOrder,
            ushort senderTick, NetworkIdentity frameParent, bool isAbsolute)
        {
            if (_cachedIsController)
                return true;

            if (_hasRecvGen)
            {
                var genDiff = (sbyte)(gen - _recvGen);

                switch (genDiff)
                {
                    case < 0 when _hasAuthoritativeRecvGen || !isAbsolute || genDiff >= -8:
                        return false;
                    case < 0:
                    case > 0:
                        _recvGen = gen;
                        _hasAppliedSeq = false;
                        break;
                }
            }
            else
            {
                _recvGen = gen;
                _hasRecvGen = true;
                _hasAuthoritativeRecvGen = false;
                _hasAppliedSeq = false;
            }

            if (!NTUnreliable.ShouldApplyOrder(_hasAppliedSeq, _lastAppliedOrder, packetOrder))
                return true;

            if (state.frame == NetworkTransformFrame.LocalIdentity && frameParent.IsNotValid())
                return false;

            var p = state.frame switch
            {
                NetworkTransformFrame.LocalIdentity => frameParent.Transform,
                NetworkTransformFrame.LocalStatic => _trs.Parent,
                _ => null
            };

            int gap = 0;

            if (_hasStrategy && !isAbsolute && _hasLastAppliedState &&
                state.frame == _lastAppliedState.frame && state.parentId.Equals(_lastAppliedState.parentId))
                gap = (short)(senderTick - _lastAppliedSenderTick);

            var previous = _lastAppliedState;

            if (_hasRenderTimeline && _hasLastAppliedState)
                _renderRel -= (short)(senderTick - _lastAppliedSenderTick);

            _lastAppliedOrder = packetOrder;
            _hasAppliedSeq = true;
            _lastReadData = state.data;
            _lastAppliedState = state;
            _lastAppliedSenderTick = senderTick;
            _hasLastAppliedState = true;
            bool hadLivePose = _hasLivePose;
            _hasLivePose = true;

            if (_hasStrategy)
            {
                if (isAbsolute)
                {
                    // Mid-stream absolutes (ownership change, stream reset, baseline recovery)
                    // blend instead of teleporting.
                    bool smooth = hadLivePose;

                    if (!smooth)
                    {
                        ClearAdaptiveAnchors();
                        SetAdaptiveAnchor(state, default);
                        TeleportBuffers(state, p);
                    }
                    else if (_hasAdaptiveAnchor)
                    {
                        SetAdaptiveAnchor(state, default);
                    }
                    else
                    {
                        SeedSeamCorrection(state, p);
                        SetAdaptiveAnchor(state, default);
                        _corrPending = false;
                        _hasPrevAnchor = false;
                        _hasRenderTimeline = false;
                    }

                    if (_adaptiveDebugDump)
                        DebugDumpLine($"apply,senderTick={senderTick},abs=True,order={packetOrder}," +
                                      $"smooth={smooth},pos={DebugPos(state)}");
                }
                else
                {
                    int velocityGap = gap >= 1 && gap <= NTUnreliable.ADAPTIVE_MAX_BACKFILL ? gap : 0;
                    var velocity = velocityGap >= 1
                        ? NetworkTransformVelocity.Derive(previous, state, velocityGap)
                        : default;
                    SetAdaptiveAnchor(state, velocity);

                    if (_adaptiveDebugDump)
                        DebugDumpLine($"apply,senderTick={senderTick},abs=False,order={packetOrder},gap={gap}," +
                                      $"velY={velocity.posY},pos={DebugPos(state)}");
                }

                PushReceivedSample(senderTick, state);
                return true;
            }

            AddStateToBuffers(state, p);

            return true;
        }

        private bool _cachedConnectedOwner;

        internal bool HasRemoteController => _ownerAuth && _cachedConnectedOwner;

        protected override void OnOwnerDisconnected(PlayerID ownerId)
        {
            _cachedConnectedOwner = false;
            BumpSendGen();
            ntServerModule?.ControllerChanged(this);
            if (isServer)
                ResetUnreliableRecvState();
            var wasController = _cachedIsController;
            _cachedIsController = IsController(_ownerAuth);
            if (wasController != _cachedIsController)
                OnIsControlledChanged(_cachedIsController);
        }

        public bool IsControlling(PlayerID player, bool asServer)
        {
            if (!_ownerAuth || !_cachedConnectedOwner)
                return asServer;

            if (player == owner)
                return true;

            return asServer;
        }
    }
}
