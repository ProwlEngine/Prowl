using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using K4os.Compression.LZ4;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Profiler;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;
using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    [PackerDependencies]
    public class RPCModule : INetworkModule, IBatch, IFlushBatchedRPCs, IFlushImmediateRPCs, IPromoteToServerModule, ITransferToNewServer
    {
        public delegate void RPCPreProcessDelegate(RPCSignature signature, ref BitPacker packer);

        public delegate void RPCPostProcessDelegate(RPCInfo info, ref BitData packer);

        public static event RPCPreProcessDelegate onPreProcessRpc;

        public static event RPCPostProcessDelegate onPostProcessRpc;

        readonly HierarchyFactory _hierarchyModule;
        readonly PlayersManager _playersManager;
        readonly ScenesModule _scenes;
        readonly GlobalOwnershipModule _ownership;
        readonly NetworkManager _manager;

        private RPCBatch _unionBatch;
        private RPCBatch _immediateBatch;
        private bool _immediateContentFlushed;

        public RPCModule(NetworkManager manager, PlayersManager playersManager, HierarchyFactory hierarchyModule,
            GlobalOwnershipModule ownerships, ScenesModule scenes)
        {
            _manager = manager;
            _playersManager = playersManager;
            _hierarchyModule = hierarchyModule;
            _scenes = scenes;
            _ownership = ownerships;
        }

        private void ReceivedUnionBatchedRPC(PlayerID sender, UnionRPCHeader header, BitData content, bool asServer)
        {
            try
            {
                if (header.moduleRpc.HasValue)
                {
                    ReceiveChildRPC(sender, new ChildRPCPacket
                    {
                        header = header.ToModuleHeader(),
                        data = content
                    }, asServer);
                }
                else if (header.identityRpc.HasValue)
                {
                    ReceiveRPC(sender, new RPCPacket
                    {
                        header = header.ToIdentityHeader(),
                        data = content
                    }, asServer);
                }
                else
                {
                    ReceiveStaticRPC(sender, new StaticRPCPacket
                    {
                        header = header.ToStaticHeader(),
                        data = content
                    }, asServer);
                }
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        public void PromoteToServerModule()
        {
            _unionBatch.Clear();
            _immediateBatch.Clear();
            _immediateContentFlushed = false;
            RouteHostClientBatchesLocally();
        }

        public void PostPromoteToServerModule() { }

        public void TransferToNewServer()
        {
            _unionBatch.Clear();
            _immediateBatch.Clear();
            _immediateContentFlushed = false;
        }

        public void Enable(bool asServer)
        {
            _playersManager.Subscribe<RPCPacket>(ReceiveRPC);
            _playersManager.Subscribe<StaticRPCPacket>(ReceiveStaticRPC);
            _playersManager.Subscribe<ChildRPCPacket>(ReceiveChildRPC);

            _playersManager.onPlayerJoined += OnPlayerJoined;
            _scenes.onSceneUnloaded += OnSceneUnloaded;

            _hierarchyModule.onSentSpawnPacket += OnObserverAdded;
            _hierarchyModule.onIdentityRemoved += OnIdentityRemoved;

            _unionBatch = new RPCBatch(_playersManager, ReceivedUnionBatchedRPC);
            _immediateBatch = new RPCBatch(_playersManager, ReceivedUnionBatchedRPC, subscribeToReceives: false,
                sendAsImmediate: true);
            _immediateBatch.onImmediateAutoFlush = MarkImmediateContentPending;

            if (asServer)
                RouteHostClientBatchesLocally();

            _playersManager.RegisterImmediateType<ImmediateRPCBatchPacket>();
            _playersManager.Subscribe<ImmediateRPCBatchPacket>(OnImmediateBatchReceived);
        }

        private void RouteHostClientBatchesLocally()
        {
            _unionBatch.isLocalClient = IsHostClient;
            _unionBatch.deliverLocally = DeliverToHostClient;
            _immediateBatch.isLocalClient = IsHostClient;
            _immediateBatch.deliverLocally = DeliverToHostClient;
        }

        private bool IsHostClient(PlayerID player) => _manager.isHost && _manager.localPlayer == player;

        // Server side of a host: the host's client shares the server's identities, so its RPCs are
        // handed over at flush time, in the order they were queued, like a remote client's stream.
        // Through the transport they would land after anything the server despawned meanwhile.
        private void DeliverToHostClient(Size count, BitData payload, bool immediate)
        {
            if (!_manager.TryGetRpcModule(false, out var hostClient) || hostClient == this)
                return;

            if (immediate)
                hostClient.OnImmediateBatchReceived(PlayerID.Server, new ImmediateRPCBatchPacket { count = count, data = payload }, false);
            else hostClient._unionBatch.ProcessReceivedBatch(PlayerID.Server, count, payload, false);
        }

        private bool _receivingImmediateLane;

        private void OnImmediateBatchReceived(PlayerID player, ImmediateRPCBatchPacket packet, bool asServer)
        {
            _receivingImmediateLane = true;

            try
            {
                _immediateBatch.ProcessReceivedBatch(player, packet.count, packet.data, asServer);
            }
            finally
            {
                _receivingImmediateLane = false;
            }
        }

        public void Disable(bool asServer)
        {
            _playersManager.Unsubscribe<RPCPacket>(ReceiveRPC);
            _playersManager.Unsubscribe<StaticRPCPacket>(ReceiveStaticRPC);
            _playersManager.Unsubscribe<ChildRPCPacket>(ReceiveChildRPC);
            _playersManager.Unsubscribe<ImmediateRPCBatchPacket>(OnImmediateBatchReceived);
            _playersManager.UnregisterImmediateType<ImmediateRPCBatchPacket>();

            _playersManager.onPlayerJoined -= OnPlayerJoined;
            _scenes.onSceneUnloaded -= OnSceneUnloaded;

            _hierarchyModule.onSentSpawnPacket -= OnObserverAdded;
            _hierarchyModule.onIdentityRemoved -= OnIdentityRemoved;

            _unionBatch.Dispose();
            _immediateBatch.Dispose();
            _immediateContentFlushed = false;
        }

        private void OnObserverAdded(PlayerID player, SceneID scene, NetworkID id)
        {
            if (_bufferedRpcsDatas.Count == 0 && _bufferedChildRpcsDatas.Count == 0)
                return;

            if (!_hierarchyModule.TryGetIdentity(scene, id, out var identity))
                return;

            SendAnyInstanceRPCs(player, identity);
            SendAnyChildRPCs(player, identity);
        }

        // Clean up buffered RPCs when an identity is removed
        private void OnIdentityRemoved(NetworkIdentity identity)
        {
            if (!identity.id.HasValue)
                return;

            var key = (identity.sceneId, identity.id.Value);
            ClearBufferedRPCs(_bufferedRpcsKeys, _bufferedRpcsDatas, key);
            ClearBufferedRPCs(_bufferedChildRpcsKeys, _bufferedChildRpcsDatas, key);
        }

        // Clean up buffered RPCs when a scene is unloaded
        private void OnSceneUnloaded(SceneID scene, bool asServer)
        {
            ClearBufferedRPCs(_bufferedRpcsKeys, _bufferedRpcsDatas, scene);
            ClearBufferedRPCs(_bufferedChildRpcsKeys, _bufferedChildRpcsDatas, scene);
        }

        private static void ClearBufferedRPCs<T>(
            Dictionary<RPC_ID, RPC_DATA_BASE<T>> keys,
            Dictionary<(SceneID scene, NetworkID id), List<RPC_DATA_BASE<T>>> datas,
            (SceneID scene, NetworkID id) identity)
        {
            if (!datas.Remove(identity, out var bucket))
                return;

            for (int i = 0; i < bucket.Count; i++)
            {
                var data = bucket[i];
                data.stream.Dispose();
                keys.Remove(data.rpcid);
            }
        }

        private static void ClearBufferedRPCs<T>(
            Dictionary<RPC_ID, RPC_DATA_BASE<T>> keys,
            Dictionary<(SceneID scene, NetworkID id), List<RPC_DATA_BASE<T>>> datas,
            SceneID scene)
        {
            var identities = ListPool<(SceneID scene, NetworkID id)>.Instantiate();

            foreach (var identity in datas.Keys)
            {
                if (identity.scene == scene)
                    identities.Add(identity);
            }

            for (int i = 0; i < identities.Count; i++)
                ClearBufferedRPCs(keys, datas, identities[i]);

            ListPool<(SceneID scene, NetworkID id)>.Destroy(identities);
        }

        private void OnPlayerJoined(PlayerID player, bool isReconnect, bool asServer)
        {
            SendAnyStaticRPCs(player);
        }

        [UsedByIL]
        public static PlayerID GetLocalPlayer()
        {
            var nm = NetworkManager.main;
            return nm.IsValid() ? nm.localPlayer : default;
        }

        public static PlayerID GetLocalPlayer(NetworkManager nm)
        {
            return nm.IsValid() ? nm.localPlayer : default;
        }

        [UsedByIL]
        public static bool ArePlayersEqual(PlayerID player1, PlayerID player2)
        {
            return player1.Equals(player2);
        }

        [UsedByIL]
        public static void SendStaticRPC(StaticRPCPacket packet, RPCSignature signature)
        {
            NetworkAssetResolver.serializationSceneHint = null;

            var nm = NetworkManager.main;

            if (nm.IsNotValid())
            {
                Debug.LogError($"Can't send static RPC '{signature.rpcName}'. NetworkManager not found.");
                return;
            }

            if (!nm.TryGetModule<RPCModule>(nm.isServer, out var module))
            {
                Debug.LogError("Failed to get RPC module while sending static RPC.");
                return;
            }

            if (nm.isServer)
                nm.BeforeServerRpc();

            var rules = nm.networkRules;
            bool shouldIgnore = rules.IsValid() && rules.ShouldIgnoreRequireServer();

            if (!shouldIgnore && signature.requireServer && !nm.isServer)
            {
                Debug.LogError($"Trying to send static RPC '{signature.rpcName}' of type {signature.type} without server.");
                return;
            }

            if (signature.bufferLast)
                module.AppendToBufferedRPCs(packet, signature);

            switch (signature.type)
            {
                case RPCType.ServerRPC:
                {
                    if (nm.isServerOnly)
                        break;

                    if (signature.runLocally && nm.isServer)
                        break;

                    var serverRpcModule = module;

                    if (nm.isServer && !nm.TryGetModule<RPCModule>(false, out serverRpcModule))
                    {
                        Debug.LogError("Failed to get client-side RPC module while sending ServerRPC from host.");
                        break;
                    }

                    serverRpcModule.BatchToServer(packet, signature.channel, signature.mtuExceeded, signature.immediate);
                    break;
                }
                case RPCType.ObserversRPC:
                {
                    if (nm.isServer)
                    {
                        if (signature.targetPlayer != null)
                        {
                            module.BatchToTarget(signature.targetPlayer.Value, packet, signature.channel, signature.mtuExceeded, signature.immediate);
                        }
                        else if (signature.targetPlayerList is IReadOnlyList<PlayerID> groupTargets)
                        {
                            module.BatchToTargets(groupTargets, packet, signature.channel, default, signature.mtuExceeded, signature.immediate);
                        }
                        else
                        {
                            var all = module._playersManager.players;

                            if (all.Count == 0)
                                break;

                            bool skipLocal = signature.runLocally || signature.excludeSender;
                            var filter = new ObserverFilter(
                                nm.localPlayer, skipLocal,
                                default, false
                            );


                            module.BatchToTargets(all, packet, signature.channel, filter, signature.mtuExceeded, signature.immediate);
                        }
                    }
                    else
                    {
                        module.BatchToServer(packet, signature.channel, signature.mtuExceeded, signature.immediate);
                    }
                    break;
                }
                case RPCType.TargetRPC:
                {
                    if (nm.isServer)
                    {
                        if (nm.isHost && signature.targetPlayer == PlayerID.Server &&
                            nm.TryGetModule<RPCModule>(false, out var hostClientModule))
                        {
                            packet.targetPlayerId = PlayerID.Server;
                            hostClientModule.BatchToServer(packet, signature.channel, signature.mtuExceeded, signature.immediate);
                            break;
                        }

                        using var targets = signature.GetTargets();
                        module.BatchToTargets(targets, packet, signature.channel, signature.mtuExceeded, signature.immediate);
                    }
                    else
                    {
                        using var targets = signature.GetTargets();
                        for (int i = 0; i < targets.Count; i++)
                        {
                            packet.targetPlayerId = targets[i];
                            module.BatchToServer(packet, signature.channel, signature.mtuExceeded, signature.immediate);
                        }
                    }
                    break;
                }
                default: throw new ArgumentOutOfRangeException();
            }
        }

        [UsedByIL]
        public static bool ValidateReceivingStaticRPC<T>(RPCInfo info, RPCSignature signature, T data, bool asServer, uint requestId, bool isAwaitable) where T : struct, IRpc
        {
            if (info.receivedImmediate && !signature.immediate)
            {
                Debug.LogError($"Rejected static RPC '{signature.rpcName}': it arrived on the immediate lane but is not marked immediate.");
                return false;
            }

            var networkManager = NetworkManager.main;

            if (networkManager.IsNotValid())
            {
                Debug.LogError($"Aborted RPC '{signature.rpcName}'. NetworkManager not found.");
                TrySendRejection(networkManager, info, signature, requestId, isAwaitable, asServer, RpcError.Unknown);
                return false;
            }

            var rules = networkManager.networkRules;

            if (!networkManager.TryGetModule<RPCModule>(networkManager.isServer, out var module))
            {
                TrySendRejection(networkManager, info, signature, requestId, isAwaitable, asServer, RpcError.Unknown);
                return false;
            }

            if (signature.type == RPCType.ServerRPC)
            {
                if (!asServer)
                {
                    Debug.LogError($"Trying to receive static server RPC '{signature.rpcName}' on client. Aborting RPC call.");
                    return false;
                }
                return true;
            }

            if (!asServer)
            {
                return true;
            }

            bool shouldIgnore = rules.IsValid() && rules.ShouldIgnoreRequireServer();

            if (!shouldIgnore && signature.requireServer)
            {
                if (!isAwaitable)
                    Debug.LogError($"Trying to receive static client RPC '{signature.rpcName}' on server. " +
                        "If you want automatic forwarding use 'requireServer: false'.");
                TrySendRejection(networkManager, info, signature, requestId, isAwaitable, true, RpcError.ServerRequired);
                return false;
            }

            switch (signature.type)
            {
                case RPCType.ServerRPC: throw new InvalidOperationException("ServerRPC should be handled by server.");

                case RPCType.ObserversRPC:
                {
                    var playersManager = networkManager.GetModule<PlayersManager>(true);
                    var finalList = DisposableList<PlayerID>.Create(playersManager.players.Count);

                    for (var i = 0; i < networkManager.players.Count; ++i)
                    {
                        var observer = networkManager.players[i];

                        bool ignoreSender = observer == info.sender && (signature.excludeSender || signature.runLocally);

                        if (ignoreSender)
                            continue;

                        finalList.Add(observer);
                    }

                    if (signature.immediate && data is StaticRPCPacket immediateStatic)
                        module.BatchToTargets(finalList, immediateStatic, signature.channel, signature.mtuExceeded, true);
                    else
                        playersManager.Send(finalList, data, signature.channel, signature.mtuExceeded.AsOverride());
                    finalList.Dispose();

                    if (data is StaticRPCPacket staticRpc)
                        module.AppendToBufferedRPCs(staticRpc, signature);
                    return !networkManager.isClient;
                }
                case RPCType.TargetRPC:
                {
                    var playersManager = networkManager.GetModule<PlayersManager>(true);

                    bool isTargetingServer = data.targetPlayerId == PlayerID.Server;
                    bool canTargetServer = rules.CanTargetServerWithTargetRpc();
                    bool shouldExecute = isTargetingServer && canTargetServer;

                    if (isTargetingServer && !canTargetServer)
                    {
                        if (!isAwaitable)
                            Debug.LogError($"Trying to send TargetRPC '{signature.rpcName}' to server but `NetworkRules` don't allow for this.");
                        TrySendRejection(networkManager, info, signature, requestId, isAwaitable, true, RpcError.TargetServerNotAllowed);
                    }
                    else if (!isTargetingServer)
                    {
                        if (signature.immediate && data is StaticRPCPacket immediateStatic)
                            module.BatchToTarget(data.targetPlayerId, immediateStatic, signature.channel, signature.mtuExceeded, true);
                        else
                            playersManager.Send(data.targetPlayerId, data, signature.channel, signature.mtuExceeded.AsOverride());
                    }

                    if (data is StaticRPCPacket staticRpc)
                        module.AppendToBufferedRPCs(staticRpc, signature);
                    return shouldExecute;
                }
                default: throw new ArgumentOutOfRangeException(nameof(signature.type));
            }
        }

        internal static void TrySendRejection(NetworkManager networkManager, RPCInfo info, RPCSignature signature, uint requestId, bool isAwaitable, bool asServer, RpcError error)
        {
            if (!isAwaitable || !asServer || networkManager.IsNotValid())
                return;

            if (!networkManager.TryGetModule<RpcRequestResponseModule>(true, out var rpcModule))
                return;

            rpcModule.SendRejection(info.sender, requestId, error, signature.channel, signature.immediate);
        }

        static readonly Dictionary<StaticGenericKey, MethodInfo> _staticGenericHandlers =
            new Dictionary<StaticGenericKey, MethodInfo>();

        [UsedByIL]
        public static object CallStaticGeneric(RuntimeTypeHandle type, string methodName, GenericRPCHeader rpcHeader)
        {
            var targetType = Type.GetTypeFromHandle(type);
            var key = new StaticGenericKey(type.Value, methodName, rpcHeader.types);

            if (!_staticGenericHandlers.TryGetValue(key, out var gmethod))
            {
                var method = targetType.GetMethod(methodName,
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                gmethod = method?.MakeGenericMethod(rpcHeader.types);

                _staticGenericHandlers[key.CloneForStorage()] = gmethod;
            }

            if (gmethod == null)
            {
                Debug.LogError($"Calling generic static RPC failed. Method '{methodName}' not found.");
                return null;
            }

            try
            {
                var res = gmethod.Invoke(null, rpcHeader.values);
                PreciseArrayPool<Type>.Return(rpcHeader.types);
                PreciseArrayPool<object>.Return(rpcHeader.values);
                return res;
            }
            catch (TargetInvocationException e)
            {
                var actualException = e.InnerException;

                if (actualException != null)
                {
                    Debug.LogException(actualException);
                    throw BypassLoggingException.instance;
                }

                throw;
            }
        }

        private void SendAnyChildRPCs(PlayerID player, NetworkIdentity identity)
        {
            if (!identity.id.HasValue ||
                !_bufferedChildRpcsDatas.TryGetValue((identity.sceneId, identity.id.Value), out var bucket))
                return;

            for (int i = 0; i < bucket.Count; i++)
            {
                var data = bucket[i];

                if (data.sig.excludeOwner && _ownership.TryGetOwner(identity, out var owner) && owner == player)
                    continue;

                if (identity.TryGetModule((int)data.header.childId.value, out var module) && module is { ownerOnly: true } &&
                    (!_ownership.TryGetOwner(identity, out var moduleOwner) || moduleOwner != player))
                {
                    continue;
                }

                switch (data.sig.type)
                {
                    case RPCType.ObserversRPC:
                    {
                        _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }

                    case RPCType.TargetRPC:
                    {
                        if (data.sig.targetPlayer == player)
                            _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }
                    case RPCType.ServerRPC:
                        break;
                    default:
                        Debug.LogError($"Unexpected RPC type {data.sig.type} in SendAnyChildRPCs (rpcId={data.rpcid}, name={data.sig.rpcName}).");
                        break;
                }
            }
        }

        private void SendAnyInstanceRPCs(PlayerID player, NetworkIdentity identity)
        {
            if (!identity.id.HasValue ||
                !_bufferedRpcsDatas.TryGetValue((identity.sceneId, identity.id.Value), out var bucket))
                return;

            for (int i = 0; i < bucket.Count; i++)
            {
                var data = bucket[i];

                if (data.sig.excludeOwner && _ownership.TryGetOwner(identity, out var owner) && owner == player)
                    continue;

                switch (data.sig.type)
                {
                    case RPCType.ObserversRPC:
                    {
                        _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }

                    case RPCType.TargetRPC:
                    {
                        if (data.sig.targetPlayer == player)
                            _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }
                    case RPCType.ServerRPC:
                        break;
                    default:
                        Debug.LogError($"Unexpected RPC type {data.sig.type} in SendAnyInstanceRPCs (rpcId={data.rpcid}, name={data.sig.rpcName}).");
                        break;
                }
            }
        }

        private void SendAnyStaticRPCs(PlayerID player)
        {
            for (int i = 0; i < _bufferedStaticRpcsDatas.Count; i++)
            {
                var data = _bufferedStaticRpcsDatas[i];

                switch (data.sig.type)
                {
                    case RPCType.ObserversRPC:
                    {
                        _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }

                    case RPCType.TargetRPC:
                    {
                        if (data.sig.targetPlayer == player)
                            _unionBatch.Queue(player, new UnionRPCHeader(data.header), new BitData(data.stream), Channel.ReliableOrdered);
                        break;
                    }
                    case RPCType.ServerRPC:
                        break;
                    default:
                        Debug.LogError($"Unexpected RPC type {data.sig.type} in SendAnyStaticRPCs (rpcId={data.rpcid}, name={data.sig.rpcName}).");
                        break;
                }
            }
        }

        [UsedByIL]
        public static BitPacker AllocStream(bool reading) => BitPackerPool.Get(reading);

        [UsedByIL]
        public static void FreeStream(BitPacker stream) => stream.Dispose();

        readonly Dictionary<RPC_ID, RPC_DATA_BASE<NetworkIdentityRPCHeader>> _bufferedRpcsKeys = new ();
        readonly Dictionary<RPC_ID, RPC_DATA_BASE<StaticRPCHeader>> _bufferedStaticRpcsKeys = new ();
        readonly Dictionary<RPC_ID, RPC_DATA_BASE<NetworkModuleRPCHeader>> _bufferedChildRpcsKeys = new ();

        readonly Dictionary<(SceneID scene, NetworkID id), List<RPC_DATA_BASE<NetworkIdentityRPCHeader>>> _bufferedRpcsDatas = new ();
        readonly List<RPC_DATA_BASE<StaticRPCHeader>> _bufferedStaticRpcsDatas = new ();
        readonly Dictionary<(SceneID scene, NetworkID id), List<RPC_DATA_BASE<NetworkModuleRPCHeader>>> _bufferedChildRpcsDatas = new ();


        private static bool IsMultiTargetTargetRpc(in RPCSignature signature)
        {
            return signature.type == RPCType.TargetRPC && !signature.targetPlayer.HasValue
                && (signature.targetPlayerList != null || signature.targetPlayerEnumerable != null);
        }

        private static RPCSignature WithSingleTarget(RPCSignature signature, PlayerID target)
        {
            signature.targetPlayer = target;
            signature.targetPlayerList = null;
            signature.targetPlayerEnumerable = null;
            return signature;
        }

        private void AppendToBufferedRPCs(StaticRPCPacket packet, RPCSignature signature)
        {
            // Spawns deferred to the tick's batch replay buffered RPCs when sent; send them first.
            if (_manager.IsValid() && _manager.isServer)
                _manager.BeforeServerRpc();

            if (!signature.bufferLast) return;

            if (IsMultiTargetTargetRpc(signature))
            {
                using var targets = signature.GetTargets();
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    AppendToBufferedRPCs(_bufferedStaticRpcsKeys,
                        _bufferedStaticRpcsDatas,
                        packet.header,
                        new RPC_ID(packet, target),
                        packet.data,
                        WithSingleTarget(signature, target));
                }
            }
            else
            {
                var target = signature.type == RPCType.TargetRPC && signature.targetPlayer.HasValue
                    ? signature.targetPlayer.Value : default;
                AppendToBufferedRPCs(_bufferedStaticRpcsKeys,
                    _bufferedStaticRpcsDatas,
                    packet.header,
                    new RPC_ID(packet, target),
                    packet.data,
                    signature);
            }

        }

        public void AppendToBufferedRPCs(ChildRPCPacket packet, RPCSignature signature)
        {
            // Spawns deferred to the tick's batch replay buffered RPCs when sent; send them first.
            if (_manager.IsValid() && _manager.isServer)
                _manager.BeforeServerRpc();

            if (!signature.bufferLast) return;

            if (IsMultiTargetTargetRpc(signature))
            {
                using var targets = signature.GetTargets();
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    AppendToBufferedRPCs(_bufferedChildRpcsKeys,
                        GetBufferedRPCs(_bufferedChildRpcsDatas, packet.header.sceneId, packet.header.networkId),
                        packet.header,
                        new RPC_ID(packet, target),
                        packet.data,
                        WithSingleTarget(signature, target));
                }
            }
            else
            {
                var target = signature.type == RPCType.TargetRPC && signature.targetPlayer.HasValue
                    ? signature.targetPlayer.Value : default;
                AppendToBufferedRPCs(_bufferedChildRpcsKeys,
                    GetBufferedRPCs(_bufferedChildRpcsDatas, packet.header.sceneId, packet.header.networkId),
                    packet.header,
                    new RPC_ID(packet, target),
                    packet.data,
                    signature);
            }

        }

        public void AppendToBufferedRPCs(RPCPacket packet, RPCSignature signature)
        {
            // Spawns deferred to the tick's batch replay buffered RPCs when sent; send them first.
            if (_manager.IsValid() && _manager.isServer)
                _manager.BeforeServerRpc();

            if (!signature.bufferLast) return;

            if (IsMultiTargetTargetRpc(signature))
            {
                using var targets = signature.GetTargets();
                for (int i = 0; i < targets.Count; i++)
                {
                    var target = targets[i];
                    AppendToBufferedRPCs(_bufferedRpcsKeys,
                        GetBufferedRPCs(_bufferedRpcsDatas, packet.header.sceneId, packet.header.networkId),
                        packet.header,
                        new RPC_ID(packet, target),
                        packet.data,
                        WithSingleTarget(signature, target));
                }
            }
            else
            {
                var target = signature.type == RPCType.TargetRPC && signature.targetPlayer.HasValue
                    ? signature.targetPlayer.Value : default;
                AppendToBufferedRPCs(_bufferedRpcsKeys,
                    GetBufferedRPCs(_bufferedRpcsDatas, packet.header.sceneId, packet.header.networkId),
                    packet.header,
                    new RPC_ID(packet, target),
                    packet.data,
                    signature);
            }

        }

        private static List<RPC_DATA_BASE<T>> GetBufferedRPCs<T>(
            Dictionary<(SceneID scene, NetworkID id), List<RPC_DATA_BASE<T>>> datas,
            SceneID scene,
            NetworkID id)
        {
            if (!datas.TryGetValue((scene, id), out var bucket))
                datas.Add((scene, id), bucket = new List<RPC_DATA_BASE<T>>());
            return bucket;
        }

        private static void AppendToBufferedRPCs<T>(
            Dictionary<RPC_ID, RPC_DATA_BASE<T>> keys,
            List<RPC_DATA_BASE<T>> datas,
            T header,
            RPC_ID rpcid,
            BitData bitData,
            in RPCSignature signature)
        {
            if (!signature.bufferLast) return;

            if (keys.TryGetValue(rpcid, out var data))
            {
                data.header = header;
                data.sig = signature;
                data.stream.ResetPosition();
                data.stream.WriteBitDataWithoutConsumingIt(bitData);
            }
            else
            {
                var newStream = AllocStream(false);
                newStream.WriteBitDataWithoutConsumingIt(bitData);

                var newdata = new RPC_DATA_BASE<T>
                {
                    rpcid = rpcid,
                    header = header,
                    sig = signature,
                    stream = newStream
                };

                keys.Add(rpcid, newdata);
                datas.Add(newdata);
            }
        }

        [UsedByIL]
        public static RPCPacket BuildRawRPC(NetworkID? networkId, SceneID id, int rpcId, BitPacker data)
        {
            NetworkAssetResolver.serializationSceneHint = id;

            var rpc = new RPCPacket
            {
                header = new NetworkIdentityRPCHeader
                {
                    networkId = networkId ?? default,
                    rpcId = rpcId,
                    sceneId = id,
                    senderId = GetLocalPlayer()
                },
                data = new BitData(data)
            };

            return rpc;
        }

        [UsedByIL]
        public static StaticRPCPacket BuildStaticRawRPC<T>(uint rpcId, BitPacker data)
        {
            NetworkAssetResolver.serializationSceneHint = null;

            var hash = Hasher.GetStableHashU32<T>();

            var rpc = new StaticRPCPacket
            {
                header = new StaticRPCHeader {
                    rpcId = rpcId,
                    typeHash = hash,
                    senderId = GetLocalPlayer()
                },
                data = new BitData(data)
            };

            return rpc;
        }

        static readonly Dictionary<RPCKey, StaticRPCHandler> _rpcHandlers = new ();

        delegate void StaticRPCHandler(StaticRPCPacket packet, RPCInfo info, bool asServer);

        static StaticRPCHandler GetStaticRPCHandler(Type type, Size rpcId)
        {
            var rpcKey = new RPCKey(type, rpcId);

            if (_rpcHandlers.TryGetValue(rpcKey, out var handler))
                return handler;

            string methodName = $"HandleRPCGenerated_{rpcId}";
            var method = type.GetMethod(methodName,
                BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

            if (method != null)
            {
                var d = Delegate.CreateDelegate(typeof(StaticRPCHandler), method);
                if (d is StaticRPCHandler staticDel)
                {
                    _rpcHandlers[rpcKey] = staticDel;
                    return staticDel;
                }
            }

            _rpcHandlers[rpcKey] = null;
            return null;
        }


        void ReceiveStaticRPC(PlayerID player, StaticRPCPacket data, bool asServer)
        {
            if (asServer)
                data.header.senderId = player; // prevent client forged senderId

            if (!Hasher.TryGetType(data.header.typeHash, out var type))
            {
                Hasher.PrintHashError(data.header.typeHash);
                return;
            }

            var rpcHandlerPtr = GetStaticRPCHandler(type, data.header.rpcId);
            var info = new RPCInfo
            {
                manager = _manager,
                sender = asServer ? player : data.header.senderId,
                asServer = asServer,
                receivedImmediate = _receivingImmediateLane
            };

            if (rpcHandlerPtr != null)
            {
                using (data.data.AutoScope())
                using (BeginPostProcessScope())
                {
                    try
                    {
                        rpcHandlerPtr(data, info, asServer);
                    }
                    catch (BypassLoggingException)
                    {
                        // ignore
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(Manifest.TryGet(type, data.header.rpcId, out var entry)
                                ? new RpcDispatchException(entry, e)
                                : new RpcDispatchException(type, data.header.rpcId, e));
                    }
                }
            }
            else Debug.LogError($"Can't find RPC handler for id {data.header.rpcId} on '{type.Name}'.");
        }

        void ReceiveChildRPC(PlayerID player, ChildRPCPacket packet, bool asServer)
        {
            if (asServer)
                packet.header.senderId = player; // prevent client forged senderId

            var info = new RPCInfo
            {
                manager = _manager,
                sender = asServer ? player : packet.header.senderId,
                asServer = asServer,
                receivedImmediate = _receivingImmediateLane
            };

            if (_hierarchyModule.TryGetIdentity(packet.header.sceneId, packet.header.networkId, out var identity) && identity.IsValid())
            {
                if (!identity.Enabled && !identity.ShouldPlayRPCsWhenDisabled())
                    return;

                if (!identity.TryGetModule(packet.header.childId, out var networkClass))
                {
                    Debug.LogError($"Dropped RPC (rpcId={packet.header.rpcId}) sent by {info.sender}. " +
                        identity.DescribeMissingModule(packet.header.childId, asServer));
                }
                else
                {
                    using (packet.data.AutoScope())
                    using (BeginPostProcessScope())
                    {
                        try
                        {
                            networkClass.OnReceivedRpc(packet.header.rpcId, packet, info, asServer);
                        }
                        catch (BypassLoggingException)
                        {
                            // ignore
                        }
                        catch (Exception e)
                        {
                            var moduleType = networkClass.GetType();
                            Debug.LogException(Manifest.TryGet(moduleType, packet.header.rpcId, out var entry)
                                    ? new RpcDispatchException(entry, e)
                                    : new RpcDispatchException(moduleType, packet.header.rpcId, e));
                        }
                    }
                }
            }
        }

        [UsedByIL]
        public static DisposableList<PlayerID> GetObservers(RPCSignature signature)
        {
            var nm = NetworkManager.main;

            if (nm.IsNotValid())
            {
                Debug.LogError($"Can't send static RPC '{signature.rpcName}'. NetworkManager not found.");
                return DisposableList<PlayerID>.Create();
            }

            if (!nm.TryGetModule<RPCModule>(nm.isServer, out var module))
            {
                Debug.LogError("Failed to get RPC module while sending static RPC.");
                return DisposableList<PlayerID>.Create();
            }

            var all = module._playersManager.players;

            var players = DisposableList<PlayerID>.Create(all.Count);

            if (signature.targetPlayer != null)
            {
                players.Add(signature.targetPlayer.Value);
                return players;
            }

            for (var i = 0; i < all.Count; i++)
            {
                var player = all[i];
                bool isLocalPlayer = player == nm.localPlayer;

                if (isLocalPlayer && (signature.runLocally || signature.excludeSender))
                {
                    if (nm.isServer && nm.keepsHostView)
                        players.Add(PlayerID.hostView);
                    continue;
                }

                players.Add(player);
            }
            return players;
        }

        [UsedByIL]
        public static void ModifyManyToGroup(ref RPCSignature signature, DeltaFanoutGrouper grouper, int group)
        {
            var members = grouper.GetMembers(group);

            signature.targetPlayerEnumerable = null;

            if (members.Count == 1)
            {
                signature.targetPlayer = members[0];
                signature.targetPlayerList = null;
            }
            else
            {
                signature.targetPlayer = null;
                signature.targetPlayerList = members;
            }
        }

        [UsedByIL]
        public static void ModifyManyToOne(ref RPCSignature signature, PlayerID target)
        {
            if (signature.type != RPCType.TargetRPC)
            {
                signature.targetPlayer = target;
            }
            else
            {
                signature.targetPlayer = target;
                signature.targetPlayerEnumerable = null;
                signature.targetPlayerList = null;
            }
        }

        void ReceiveRPC(PlayerID player, RPCPacket packet, bool asServer)
        {
            if (asServer)
                packet.header.senderId = player; // prevent client forged senderId

            var info = new RPCInfo
            {
                manager = _manager,
                sender = asServer ? player : packet.header.senderId,
                asServer = asServer,
                receivedImmediate = _receivingImmediateLane
            };

            if (_hierarchyModule.TryGetIdentity(packet.header.sceneId, packet.header.networkId, out var identity) && identity.IsValid())
            {
                if (!identity.Enabled && !identity.ShouldPlayRPCsWhenDisabled())
                {
                    return;
                }

                using (packet.data.AutoScope())
                using (BeginPostProcessScope())
                {
                    try
                    {
                        identity.OnReceivedRpc((int)packet.header.rpcId.value, packet, info, asServer);
                    }
                    catch (BypassLoggingException)
                    {
                        // ignore
                    }
                    catch (Exception e)
                    {
                        var identityType = identity.GetType();
                        Debug.LogException(Manifest.TryGet(identityType, packet.header.rpcId, out var entry)
                                ? new RpcDispatchException(entry, e)
                                : new RpcDispatchException(identityType, packet.header.rpcId, e));
                    }
                }
            }
        }

        [UsedByIL]
        public static void PreProcessRpc(RPCSignature signature, ref BitPacker packer, ref BitData rpcData)
        {
            bool hasCompression = signature.compressionLevel != CompressionLevel.None;
            bool hasCustomPostProcessor = onPreProcessRpc != null;

            if (hasCompression || hasCustomPostProcessor)
            {
                if (hasCompression)
                {
                    var level = signature.compressionLevel switch
                    {
                        CompressionLevel.None => default,
                        CompressionLevel.Fast => LZ4Level.L00_FAST,
                        CompressionLevel.Balanced => LZ4Level.L06_HC,
                        CompressionLevel.Best => LZ4Level.L12_MAX,
                        _ => throw new ArgumentOutOfRangeException()
                    };

                    var newPacker = packer.Pickle(level);
                    packer.Dispose();
                    packer = newPacker;
                }

                if (hasCustomPostProcessor)
                    onPreProcessRpc?.Invoke(signature, ref packer);
            }

            rpcData = new BitData(packer);
        }

        [UsedByIL]
        public static void PostProcessRpc(RPCInfo info, ref BitData data)
        {
            bool hasCompression = info.compileTimeSignature.compressionLevel != CompressionLevel.None;
            bool hasCustomPostProcessor = onPostProcessRpc != null;

            if (hasCustomPostProcessor || hasCompression)
            {
                // We copy and leave the original data intact, so that the user can modify it freely.
                var dataCopy = RentPostProcessPacker();
                dataCopy.WriteBitDataWithoutConsumingIt(data);
                data = new BitData(dataCopy);

                if (hasCompression)
                {
                    var newPacker = RentPostProcessPacker();
                    newPacker.UnpickleFrom(dataCopy);
                    newPacker.ResetPositionAndMode(true);
                    data = new BitData(newPacker);
                }

                if (hasCustomPostProcessor)
                    onPostProcessRpc.Invoke(info, ref data);
            }
        }

        [ThreadStatic] private static List<BitPacker> _postProcessPackers;
        [ThreadStatic] private static int _postProcessScopeDepth;

        // The packet owns its original stream. Post-processing owns only its rentals,
        // which must survive argument decoding and the callback, including nested RPCs.
        internal static PostProcessScope BeginPostProcessScope()
            => new PostProcessScope(_postProcessPackers?.Count ?? 0);

        private static BitPacker RentPostProcessPacker()
        {
            var packer = BitPackerPool.Get();
            if (_postProcessScopeDepth > 0)
                (_postProcessPackers ??= new List<BitPacker>(4)).Add(packer);
            return packer;
        }

        internal readonly struct PostProcessScope : IDisposable
        {
            private readonly int _first;
            private readonly bool _active;

            internal PostProcessScope(int first)
            {
                _first = first;
                _active = true;
                _postProcessScopeDepth++;
            }

            public void Dispose()
            {
                if (!_active) return;
                if (_postProcessPackers != null)
                {
                    for (int i = _postProcessPackers.Count - 1; i >= _first; i--)
                    {
                        var packer = _postProcessPackers[i];
                        _postProcessPackers.RemoveAt(i);
                        packer.Dispose();
                    }
                }
                _postProcessScopeDepth--;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private RPCBatch SelectBatch(Channel signatureChannel, bool immediate)
        {
            return immediate && signatureChannel == Channel.Unreliable ? _immediateBatch : _unionBatch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToServer(RPCPacket normalRpc, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(PlayerID.Server, new UnionRPCHeader(normalRpc.header), normalRpc.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToServer(ChildRPCPacket childRpc, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(PlayerID.Server, new UnionRPCHeader(childRpc.header), childRpc.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToServer(StaticRPCPacket staticRpc, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(PlayerID.Server, new UnionRPCHeader(staticRpc.header), staticRpc.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(DisposableList<PlayerID> players, RPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTarget(PlayerID player, RPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(player, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTarget(PlayerID player, ChildRPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(player, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(DisposableList<PlayerID> players, ChildRPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(DisposableList<PlayerID> players, StaticRPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTarget(PlayerID player, StaticRPCPacket packet, Channel signatureChannel,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(player, new UnionRPCHeader(packet.header), packet.data, signatureChannel, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(IReadOnlyList<PlayerID> players, StaticRPCPacket packet, Channel signatureChannel, ObserverFilter filter = default,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, filter, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(IReadOnlyList<PlayerID> players, RPCPacket packet, Channel signatureChannel, ObserverFilter filter = default,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, filter, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchToTargets(IReadOnlyList<PlayerID> players, ChildRPCPacket packet, Channel signatureChannel, ObserverFilter filter = default,
            MTUBehaviour mtuBehaviour = MTUBehaviour.NetworkManager, bool immediate = false)
        {
            SelectBatch(signatureChannel, immediate).Queue(players, new UnionRPCHeader(packet.header), packet.data, signatureChannel, filter, mtuBehaviour);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void BatchNetworkMessages()
        {
            _unionBatch.Flush();

            if (_immediateBatch.hasPending)
            {
                _immediateContentFlushed = true;
                _immediateBatch.Flush();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FlushBatchedRPCs()
        {
            BatchNetworkMessages();
        }

        internal bool hasPendingBatchedRPCs =>
            (_unionBatch != null && _unionBatch.hasPending) || (_immediateBatch != null && _immediateBatch.hasPending);

        /// <summary>
        /// Signals that immediate content was handed to the transport outside the
        /// immediate batch, so the next <see cref="FlushImmediateRPCs"/> still forces a send.
        /// </summary>
        internal void MarkImmediateContentPending()
        {
            _immediateContentFlushed = true;
        }

        public bool FlushImmediateRPCs()
        {
            bool flushed = _immediateContentFlushed;
            _immediateContentFlushed = false;

            if (_immediateBatch != null && _immediateBatch.hasPending)
            {
                _immediateBatch.Flush();
                flushed = true;
            }

            return flushed;
        }
    }
}
