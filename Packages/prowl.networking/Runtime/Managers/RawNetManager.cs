using System;
using System.Collections;
using System.Collections.Generic;
using Prowl.Networking.Modules;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
using System.Threading;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Raw Net Manager")]
    public class RawNetManager : Component, IRegisterModules, INetworkManager
    {
        [Header("Auto Start Settings")]
        [Tooltip("The flags to determine when the server should automatically start.")]
        [SerializeField]
        private StartFlags _startServerFlags = StartFlags.ServerBuild | StartFlags.Editor;

        [Tooltip("The flags to determine when the client should automatically start.")]
        [SerializeField]
        private StartFlags _startClientFlags = StartFlags.ClientBuild | StartFlags.Editor;

        [Header("Network Settings")]
        [SerializeField] private GenericTransport _transport;

        [Tooltip("Number of target ticks per second.")]
        [Range(1, 128)]
        [SerializeField]
        private int _tickRate = 20;

        [Tooltip("What to do when a packet exceeds the MTU on an unreliable channel.")]
        [SerializeField]
        private MTUExceededBehaviour _mtuExceededBehaviour = MTUExceededBehaviour.Fragment;

        private ModulesCollection _serverModules;
        private ModulesCollection _clientModules;

        /// <summary>
        /// The start flags of the server.
        /// This is used to determine when the server should automatically start.
        /// </summary>
        public StartFlags startServerFlags
        {
            get => _startServerFlags;
            set => _startServerFlags = value;
        }

        /// <summary>
        /// The start flags of the client.
        /// This is used to determine when the client should automatically start.
        /// </summary>
        public StartFlags startClientFlags
        {
            get => _startClientFlags;
            set => _startClientFlags = value;
        }

        /// <summary>
        /// Whether the server should automatically start.
        /// </summary>
        public bool shouldAutoStartServer => _transport.IsValid() && NetworkManager.ShouldStart(_startServerFlags);

        /// <summary>
        /// Whether the client should automatically start.
        /// </summary>
        public bool shouldAutoStartClient => _transport.IsValid() && NetworkManager.ShouldStart(_startClientFlags);

        private bool _isCleaningClient;
        private bool _isCleaningServer;

        private ITransport _transportLayer;

        public ITransport rawTransport
        {
            get
            {
                EnsureTransportLayer();
                return _transportLayer;
            }
        }

        private void EnsureTransportLayer()
        {
            if (_transportLayer == null && _transport.IsValid())
            {
                _transportLayer = _transport.transport;
                if (_transportLayer == null)
                    throw new InvalidOperationException("Transport is not set (null).");
            }
        }

        /// <summary>
        /// What to do when a packet exceeds the MTU on an unreliable channel.
        /// </summary>
        public MTUExceededBehaviour mtuExceededBehaviour
        {
            get => _mtuExceededBehaviour;
            set => _mtuExceededBehaviour = value;
        }

        /// <summary>
        /// The state of the server connection.
        /// This is based on the transport listener state.
        /// </summary>
        public ConnectionState serverState
        {
            get
            {
                var state = _transportLayer == null ? ConnectionState.Disconnected : _transportLayer.listenerState;
                return state == ConnectionState.Disconnected && _isCleaningServer
                    ? ConnectionState.Disconnecting
                    : state;
            }
        }

        /// <summary>
        /// The state of the client connection.
        /// This is based on the transport client state.
        /// </summary>
        public ConnectionState clientState
        {
            get
            {
                var state = _transportLayer == null ? ConnectionState.Disconnected : _transportLayer.clientState;
                return state == ConnectionState.Disconnected && _isCleaningClient
                    ? ConnectionState.Disconnecting
                    : state;
            }
        }

        public bool isOffline => !isServer && !isClient;
        public bool isServer => _transportLayer != null && _transportLayer.listenerState == ConnectionState.Connected;
        public bool isClient => _transportLayer != null && _transportLayer.clientState == ConnectionState.Connected;
        public NetworkRules networkRules => null;
        public TickManager tickModule => _serverTickManager ?? _clientTickManager;

        private readonly Dictionary<uint, List<IBroadcastCallback>> _serverActions =
            new Dictionary<uint, List<IBroadcastCallback>>();

        private readonly Dictionary<uint, List<IBroadcastCallback>> _clientActions =
            new Dictionary<uint, List<IBroadcastCallback>>();

        /// <summary>
        /// This event is triggered before the tick.
        /// It may be triggered multiple times if you are both a server and a client.
        /// The parameter is true if the network manager is a server.
        /// </summary>
        public event OnTickDelegate onPreTick;

        /// <summary>
        /// This event is triggered on tick.
        /// It may be triggered multiple times if you are both a server and a client.
        /// The parameter is true if the network manager is a server.
        /// </summary>
        public event OnTickDelegate onTick;

        /// <summary>
        /// This event is triggered after the tick.
        /// It may be triggered multiple times if you are both a server and a client.
        /// The parameter is true if the network manager is a server.
        /// </summary>
        public event OnTickDelegate onPostTick;

        private TickManager _clientTickManager;
        private TickManager _serverTickManager;

        private BroadcastModule _clientBroadcastModule;
        private BroadcastModule _serverBroadcastModule;

        /// <summary>
        /// The players broadcaster of the network manager.
        /// Defaults to the server players broadcaster if the server is active.
        /// Otherwise it defaults to the client players broadcaster.
        /// </summary>
        public BroadcastModule broadcastModule => _serverBroadcastModule ?? _clientBroadcastModule;

        private bool _isServerTicking;

        public override void OnAddedToScene()
        {
            _serverModules = new ModulesCollection(this, true);
            _clientModules = new ModulesCollection(this, false);
            EnsureTransportLayer();
        }

        protected override void OnDispose()
        {
            _clientStart?.Cancel();
            _transportLayer = null;
            base.OnDispose();
        }

        public override void Start()
        {
            if (shouldAutoStartServer)
            {
                Debug.Log("Auto-Starting server...");
                if (!Application.IsEditor && Application.IsHeadless)
                {
                    Application.VSync = VSyncMode.Off;
                    Application.TargetFrameRate = _tickRate;
                }
                StartServer();
            }

            if (shouldAutoStartClient)
            {
                Debug.Log("Auto-Starting client...");
                StartClient();
            }
        }

        public void Subscribe<T>(BroadcastDelegate<T> callback) where T : new()
        {
            Subscribe(callback, true);
            Subscribe(callback, false);
        }

        public void Subscribe<T>(BroadcastDelegate<T> callback, bool asServer)
        {
            var pendingDict = asServer ? _serverActions : _clientActions;
            var type = Hasher.GetStableHashU32<T>();

            if (!pendingDict.TryGetValue(type, out var subscriptions))
            {
                subscriptions = new List<IBroadcastCallback>();
                pendingDict[type] = subscriptions;
            }

            subscriptions.Add(new BroadcastCallback<T>(callback));

            if (TryGetModule(out BroadcastModule broadcaster, asServer))
                broadcaster.Subscribe(callback);
        }

        public void Unsubscribe<T>(BroadcastDelegate<T> callback)
        {
            Unsubscribe(callback, true);
            Unsubscribe(callback, false);
        }

        public void Unsubscribe<T>(BroadcastDelegate<T> callback, bool asServer)
        {
            var pendingDict = asServer ? _serverActions : _clientActions;
            var type = Hasher.GetStableHashU32<T>();

            if (pendingDict.TryGetValue(type, out var actions))
            {
                object boxed = callback;
                for (int i = 0; i < actions.Count; i++)
                {
                    if (actions[i].IsSame(boxed))
                    {
                        actions.RemoveAt(i);
                        break;
                    }
                }
            }

            if (TryGetModule(out BroadcastModule broadcaster, asServer))
                broadcaster.Unsubscribe(callback);
        }

        /// <summary>
        /// Starts the server.
        /// This will start the transport server.
        /// </summary>
        public void StartServer()
        {
            if (_transport.IsNotValid())
                throw new InvalidOperationException("Transport is not set (null).");
            _transport.StartServer(this);
        }

        private CancellationTokenSource _clientStart;

        /// <summary>
        /// Starts the client.
        /// This will start the transport client.
        /// </summary>
        public void StartClient()
        {
            if (_transport.IsNotValid())
                throw new InvalidOperationException("Transport is not set (null).");

            _clientStart?.Cancel();
            _clientStart = new CancellationTokenSource();
            StartClientAsync(_clientStart.Token);
        }

        async void StartClientAsync(CancellationToken cancel)
        {
            while (!cancel.IsCancellationRequested && serverState is ConnectionState.Disconnecting or ConnectionState.Connecting)
                await NetworkLoop.Yield();

            if (cancel.IsCancellationRequested || IsDisposed)
                return;

            _transport.StartClient(this);
        }

        /// <summary>
        /// Starts as both a server and a client.
        /// isServer and isClient will both be true after connection is established.
        /// </summary>
        public void StartHost()
        {
            StartServer();
            StartClient();
        }

        /// <summary>
        /// Stops the server.
        /// This will stop the transport server.
        /// </summary>
        public void StopServer()
        {
            _transport.StopServer(this);
        }

        /// <summary>
        /// Stops the client.
        /// This will stop the transport client.
        /// </summary>
        public void StopClient()
        {
            _clientStart?.Cancel();
            _clientStart = null;

            _transport.StopClient(this);
        }

        public void InternalRegisterClientModules()
        {
            _clientModules.RegisterModules();
        }

        public void InternalRegisterServerModules()
        {
            _isServerTicking = false;
            _serverModules.RegisterModules();
        }

        public void InternalUnregisterClientModules()
        {
        }

        public void InternalUnregisterServerModules()
        {

        }

        /// <summary>
        /// Tries to get the module of the given type.
        /// </summary>
        /// <param name="module">The module if found, otherwise the default value of the type.</param>
        /// <param name="asServer">Whether to get the server module or the client module.</param>
        public bool TryGetModule<T>(out T module, bool asServer) where T : INetworkModule
        {
            return asServer ? _serverModules.TryGetModule(out module) : _clientModules.TryGetModule(out module);
        }

        public bool HasModule<T>(bool asServer) where T : INetworkModule
        {
            return TryGetModule<T>(out _, asServer);
        }

        public override void Update()
        {
            _serverModules.TriggerOnUpdate();
            _clientModules.TriggerOnUpdate();

            if (_sendFlushRequested)
            {
                _sendFlushRequested = false;
                SendMessagesNow();
            }

            // No Update-phase transport poll here: RawNetManager has no receive deferral
            // layer, so polling per frame would dispatch transport events outside the tick.
        }

        public void RegisterModules(ModulesCollection modules, bool asServer)
        {
            var broadcasting = new BroadcastModule(this, asServer);
            var tickManager = new TickManager(_tickRate, this, broadcasting, asServer);

            if (asServer)
            {
                if (_serverTickManager != null)
                {
                    _serverTickManager.onPreTick -= OnServerPreTick;
                    _serverTickManager.onTick -= OnServerTick;
                    _serverTickManager.onPostTick -= OnServerPostTick;
                }

                _serverTickManager = tickManager;
                _isServerTicking = true;

                _serverTickManager.onPreTick += OnServerPreTick;
                _serverTickManager.onTick += OnServerTick;
                _serverTickManager.onPostTick += OnServerPostTick;
            }
            else
            {
                if (_clientTickManager != null)
                {
                    _clientTickManager.onPreTick -= OnClientPreTick;
                    _clientTickManager.onTick -= OnClientTick;
                    _clientTickManager.onPostTick -= OnClientPostTick;
                }

                _clientTickManager = tickManager;
                _clientTickManager.onPreTick += OnClientPreTick;
                _clientTickManager.onTick += OnClientTick;
                _clientTickManager.onPostTick += OnClientPostTick;
            }

            if (asServer)
                 _serverBroadcastModule = broadcasting;
            else _clientBroadcastModule = broadcasting;

            modules.AddModule(tickManager);
            modules.AddModule(broadcasting);

            RenewSubscriptions(asServer);
        }

        public bool isPromotingToServer => false;

        public bool isTranferingToNewServer => false;

        public ITransport currentTransport => _transport.IsValid() ? _transport.transport : null;

        private void RenewSubscriptions(bool asServer)
        {
            if (!TryGetModule(out BroadcastModule broadcaster, asServer))
                return;

            var pendingDict = asServer ? _serverActions : _clientActions;

            foreach (var subscriptionList in pendingDict.Values)
            {
                for (var i = 0; i < subscriptionList.Count; i++)
                    subscriptionList[i].Subscribe(broadcaster);
            }
        }

        private double _lastSendTime;

        private void SendMessagesNow()
        {
            if (_transportLayer == null)
                return;

            var now = Time.UnscaledTotalTimeDouble;
            var sendDelta = _lastSendTime > 0 ? (float)(now - _lastSendTime) : tickModule.tickDelta;
            _lastSendTime = now;
            _transportLayer.SendMessages(sendDelta);
        }

        private bool _sendFlushRequested;

        public void RequestSendFlushThisFrame() => _sendFlushRequested = true;

        private void OnTick()
        {
            bool serverConnected = serverState == ConnectionState.Connected;
            bool clientConnected = clientState == ConnectionState.Connected;

            if (serverConnected)
                _serverModules.TriggerOnPreFixedUpdate();

            if (clientConnected)
                _clientModules.TriggerOnPreFixedUpdate();

            if (_transportLayer != null)
                _transportLayer.ReceiveMessages(tickModule.tickDelta);

            if (serverConnected)
                _serverModules.TriggerOnFixedUpdate();

            if (clientConnected)
                _clientModules.TriggerOnFixedUpdate();

            if (serverConnected)
                _serverModules.TriggerOnPostFixedUpdate();

            if (clientConnected)
                _clientModules.TriggerOnPostFixedUpdate();

            SendMessagesNow();

            if (_isCleaningClient && _clientModules.Cleanup())
            {
                _clientModules.UnregisterModules();
                _isCleaningClient = false;
            }

            if (_isCleaningServer && _serverModules.Cleanup())
            {
                _isServerTicking = false;
                _serverModules.UnregisterModules();
                _isCleaningServer = false;
            }
        }

        public override void DrawGizmos()
        {
            bool serverConnected = serverState == ConnectionState.Connected;
            bool clientConnected = clientState == ConnectionState.Connected;

            if (serverConnected)
                _serverModules.TriggerOnDrawGizmos();

            if (clientConnected)
                _clientModules.TriggerOnDrawGizmos();
        }

        private void OnServerPreTick() => onPreTick?.Invoke(true);

        private void OnServerPostTick() => onPostTick?.Invoke(true);

        private void OnClientPreTick() => onPreTick?.Invoke(false);

        private void OnServerTick()
        {
            OnTick();
            onTick?.Invoke(true);
        }

        private void OnClientTick()
        {
            if (!_isServerTicking)
                OnTick();
            onTick?.Invoke(false);
        }

        private void OnClientPostTick() => onPostTick?.Invoke(false);
    }
}
