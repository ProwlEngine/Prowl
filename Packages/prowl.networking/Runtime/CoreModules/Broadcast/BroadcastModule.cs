using System;
using System.Collections.Generic;
using Prowl.Networking.Packing;
using Prowl.Networking.Profiler;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    [PackerDependencies]
    public partial class BroadcastModule : INetworkModule, IDataListener, IConnectionListener, IFixedUpdate,
        IPromoteToServerModule
    {
        public const int MAX_HEADER_SIZE = 5;
        const int FRAGMENT_FRAME_PREFIX = 5; // 4-byte type marker + original channel
        const int FRAGMENT_TIMEOUT_MS = 5000;
        const int FRAGMENT_CLEANUP_INTERVAL_MS = 500;

        sealed class UnreliableFragmentFrameMarker
        {
        }

        static class BroadcastType<T>
        {
            public static readonly uint id = ResolveBroadcastTypeId<T>();
        }

        static readonly uint _fragmentFrameTypeId = Hasher<UnreliableFragmentFrameMarker>.stableHash;
        static readonly FragmentationLayer.FragmentCallback<FragmentSendState> _sendFragment = SendFragment;

        private readonly ITransport _transport;
        private readonly INetworkManager _networkManager;
        private readonly FragmentationLayer _fragmentation = new FragmentationLayer();

        private readonly Dictionary<uint, List<IBroadcastCallback>> _actions =
            new Dictionary<uint, List<IBroadcastCallback>>();

        private readonly HashSet<uint> _immediateTypeIds = new HashSet<uint>();
        private readonly List<DeferredMessage> _deferredMessages = new List<DeferredMessage>();
        private bool _deferNonImmediate;
        private bool _draining;

        private bool _asServer;

        readonly struct DeferredMessage
        {
            public readonly Connection conn;
            public readonly BitPacker data;

            public DeferredMessage(Connection conn, BitPacker data)
            {
                this.conn = conn;
                this.data = data;
            }
        }

        readonly struct FragmentSendState
        {
            public readonly BroadcastModule module;
            public readonly Connection connection;
            public readonly Channel channel;

            public FragmentSendState(BroadcastModule module, Connection connection, Channel channel)
            {
                this.module = module;
                this.connection = connection;
                this.channel = channel;
            }
        }

        internal event Action<Connection, uint, BitPacker> onRawDataReceived;

        public BroadcastModule(INetworkManager manager, bool asServer)
        {
            _transport = manager.rawTransport;
            _networkManager = manager;
            _asServer = asServer;
            _fragmentation.onMessageDropped = OnFragmentedMessageDropped;
        }

        static void OnFragmentedMessageDropped(FragmentDropInfo info)
        {
        }

        public void Enable(bool asServer)
        {
        }

        public void Disable(bool asServer)
        {
            DrainDeferred();
            DisposeDeferred();
            _fragmentation.Reset();
            _deferNonImmediate = false;
        }

        /// <summary>
        /// Marks a broadcast type as immediate in both directions: incoming messages of this
        /// type dispatch on arrival instead of waiting for the next fixed receive phase, and
        /// sending one requests a transport flush this frame instead of waiting for the tick.
        /// </summary>
        public void RegisterImmediateType<T>()
        {
            _immediateTypeIds.Add(BroadcastType<T>.id);
        }

        private void OnSent<T>()
        {
            if (_immediateTypeIds.Contains(BroadcastType<T>.id))
                _networkManager.RequestSendFlushThisFrame();
        }

        private void OnSent<T>(Connection conn)
        {
            if (_immediateTypeIds.Contains(BroadcastType<T>.id))
                _networkManager.RequestSendFlushThisFrame(conn, _asServer);
        }

        public void UnregisterImmediateType<T>()
        {
            _immediateTypeIds.Remove(BroadcastType<T>.id);
        }

        internal void SetDeferNonImmediate(bool defer)
        {
            _deferNonImmediate = defer;
        }

        internal void DrainDeferred()
        {
            if (_draining || _deferredMessages.Count == 0)
                return;

            _draining = true;

            try
            {
                for (int i = 0; i < _deferredMessages.Count; i++)
                {
                    var message = _deferredMessages[i];

                    try
                    {
                        ProcessDeferredPacker(message.conn, message.data);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                    finally
                    {
                        message.data.Dispose();
                    }
                }

                _deferredMessages.Clear();
            }
            finally
            {
                _draining = false;
            }
        }

        /// <summary>
        /// Drains only the given connection's deferred packets (preserving their order),
        /// leaving other connections' traffic queued for the tick receive phase.
        /// </summary>
        internal void DrainDeferred(Connection conn)
        {
            if (_draining || _deferredMessages.Count == 0)
                return;

            _draining = true;

            try
            {
                int writeIdx = 0;
                for (int i = 0; i < _deferredMessages.Count; i++)
                {
                    var message = _deferredMessages[i];

                    if (message.conn != conn)
                    {
                        if (writeIdx != i)
                            _deferredMessages[writeIdx] = message;
                        writeIdx++;
                        continue;
                    }

                    try
                    {
                        ProcessDeferredPacker(message.conn, message.data);
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                    finally
                    {
                        message.data.Dispose();
                    }
                }

                if (writeIdx < _deferredMessages.Count)
                    _deferredMessages.RemoveRange(writeIdx, _deferredMessages.Count - writeIdx);
            }
            finally
            {
                _draining = false;
            }
        }

        private void ProcessDeferredPacker(Connection conn, BitPacker deferred)
        {
            var byteData = deferred.ToByteData();
            if (byteData.length < sizeof(uint))
                return;

            // Wrap in a pooled wrapper (isWrapper == true) so downstream BitData consumers
            // such as SpawnPacket.Dispose() never treat this buffer as owned and return
            // `deferred` to BitPackerPool before DrainDeferred's finally block disposes it.
            using var stream = BitPackerPool.Get(byteData);
            uint typeId = (uint)stream.ReadBits(32);


            TriggerCallback(conn, typeId, stream);

        }

        private void DisposeDeferred()
        {
            for (int i = 0; i < _deferredMessages.Count; i++)
                _deferredMessages[i].data.Dispose();
            _deferredMessages.Clear();
        }

        void AssertIsServer(string message)
        {
            if (!_asServer)
                throw new InvalidOperationException(message);
        }

        private static BitPacker PackBroadcast<T>(T data)
        {
            var stream = BitPackerPool.Get();
            uint typeId = BroadcastType<T>.id;

            Packer<uint>.WriteFunc(stream, typeId);
            Packer<T>.WriteFunc(stream, data);

            return stream;
        }

        static uint ResolveBroadcastTypeId<T>()
        {
            uint typeId = Hasher.GetStableHashU32<T>();
            if (typeId == _fragmentFrameTypeId)
                throw new InvalidOperationException($"Broadcast type `{typeof(T)}` collides with the reserved fragmentation frame id.");
            return typeId;
        }

        static bool ShouldTrackType(Type type)
        {
            return type != typeof(RPCPacket) && type != typeof(ChildRPCPacket) && type != typeof(StaticRPCPacket)
                   && type != typeof(RPCBatchPacket) && type != typeof(ImmediateRPCBatchPacket);
        }

        private static bool IsUnreliable(Channel channel)
        {
            return channel is Channel.Unreliable or Channel.UnreliableSequenced;
        }

        private bool HandleMTUExceeded<T>(Connection conn, ByteData byteData, ref Channel method,
            MTUExceededBehaviour? mtuOverride)
        {
            if (!IsUnreliable(method))
                return true;

            // sequencing is a channel-wide property; per-message overrides only apply to Unreliable
            var behaviour = mtuOverride.HasValue && method != Channel.UnreliableSequenced
                ? mtuOverride.Value
                : _networkManager.mtuExceededBehaviour;
            var mtu = _transport.GetMTU(conn, method, _asServer);
            bool sequenceThroughFragmentation = method == Channel.UnreliableSequenced &&
                                                behaviour == MTUExceededBehaviour.Fragment;

            if (sequenceThroughFragmentation)
            {
                SendFragmented<T>(conn, byteData, method, mtu, true);
                return false;
            }

            if (byteData.length <= mtu)
                return true;

            switch (behaviour)
            {
                case MTUExceededBehaviour.UpgradeToReliable:
                    Debug.LogWarning($"MTU exceeded by `{typeof(T)}` ({byteData.length} bytes, MTU {mtu}). " +
                        $"Upgrading {method} to {Channel.ReliableOrdered}.");
                    method = Channel.ReliableOrdered;
                    return true;
                case MTUExceededBehaviour.Drop:
                    Debug.LogError($"MTU exceeded by `{typeof(T)}` ({byteData.length} bytes, MTU {mtu}). " +
                        $"Dropping {method} packet.");
                    return false;
                case MTUExceededBehaviour.Fragment:
                    SendFragmented<T>(conn, byteData, method, mtu, false);
                    return false;
                default:
                    return true;
            }
        }

        void SendFragmented<T>(Connection conn, ByteData byteData, Channel method, int mtu, bool sequenced)
        {
            int maxMessageSize = sequenced
                ? FragmentationLayer.GetMaxSequencedMessageSize(mtu, FRAGMENT_FRAME_PREFIX)
                : FragmentationLayer.GetMaxMessageSize(mtu, FRAGMENT_FRAME_PREFIX);
            if (byteData.length > maxMessageSize)
            {
                Debug.LogError($"Cannot fragment `{typeof(T)}` ({byteData.length} bytes, MTU {mtu}). " +
                    $"Maximum unreliable message size is {maxMessageSize} bytes. Dropping packet.");
                return;
            }

            try
            {
                var state = new FragmentSendState(this, conn, method);
                if (sequenced)
                    _fragmentation.SendSequenced(byteData, mtu, FRAGMENT_FRAME_PREFIX, state, _sendFragment);
                else
                    _fragmentation.Send(byteData, mtu, FRAGMENT_FRAME_PREFIX, state, _sendFragment);
            }
            catch (ArgumentException e)
            {
                Debug.LogError($"Cannot fragment `{typeof(T)}` ({byteData.length} bytes, MTU {mtu}): {e.Message}");
            }
        }

        static void SendFragment(ByteData fragment, FragmentSendState state)
        {
            byte[] data = fragment.data;
            int offset = fragment.offset;
            uint marker = _fragmentFrameTypeId;
            data[offset] = (byte)marker;
            data[offset + 1] = (byte)(marker >> 8);
            data[offset + 2] = (byte)(marker >> 16);
            data[offset + 3] = (byte)(marker >> 24);
            data[offset + 4] = (byte)state.channel;

            // Sequenced fragments must not ride the drop-anything-older transport channel: a
            // reordered fragment would be discarded there and the message could never complete.
            // The layer's own message ids already sequence the stream, so plain Unreliable is safe.
            var wireChannel = state.channel == Channel.UnreliableSequenced ? Channel.Unreliable : state.channel;

            if (state.module._asServer)
                state.module._transport.SendToClient(state.connection, fragment, wireChannel);
            else
                state.module._transport.SendToServer(fragment, wireChannel);
        }

        public void SendToAll<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            AssertIsServer("Cannot send data to all clients from client.");

            RecordSent(default, in data, true);
            using var stream = PackBroadcast(data);
            var byteData = stream.ToByteData();
            int connCount = _transport.connections.Count;
            for (int i = 0; i < connCount; i++)
            {
                var conn = _transport.connections[i];
                var connMethod = method;
                if (!HandleMTUExceeded<T>(conn, byteData, ref connMethod, mtuOverride))
                    continue;
                _transport.SendToClient(conn, byteData, connMethod);
            }

            OnSent<T>();
        }

        public void Send<T>(Connection conn, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            AssertIsServer("Cannot send data to player from client.");

            RecordSent(conn, in data, false);
            using var stream = PackBroadcast(data);
            var byteData = stream.ToByteData();
            if (!HandleMTUExceeded<T>(conn, byteData, ref method, mtuOverride))
                return;
            _transport.SendToClient(conn, byteData, method);
            OnSent<T>(conn);
        }

        public void Send<T>(IReadOnlyList<Connection> conn, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            AssertIsServer("Cannot send data to player from client.");

            RecordSent(conn, in data);
            using var stream = PackBroadcast(data);
            var byteData = stream.ToByteData();

            for (var i = 0; i < conn.Count; i++)
            {
                var connection = conn[i];
                var connMethod = method;
                if (!HandleMTUExceeded<T>(connection, byteData, ref connMethod, mtuOverride))
                    continue;
                _transport.SendToClient(connection, byteData, connMethod);
            }

            if (_immediateTypeIds.Contains(BroadcastType<T>.id))
            {
                for (var i = 0; i < conn.Count; i++)
                    _networkManager.RequestSendFlushThisFrame(conn[i], _asServer);
            }
        }

        internal bool keepsHostView => false;

        internal void SendToHostView<T>(T data, Channel method, PlayersManager players)
        {
            if (keepsHostView && players.TryGetHostViewConnection(out var conn))
                SendToHostView(conn, data, method);
        }

        internal void SendToHostView<T>(Connection conn, T data, Channel method = Channel.ReliableOrdered)
        {
        }

        public void SendToServer<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            if (_asServer)
                return;

            using var stream = PackBroadcast(data);
            var byteData = stream.ToByteData();
            if (!HandleMTUExceeded<T>(default, byteData, ref method, mtuOverride))
                return;
            _transport.SendToServer(byteData, method);
            OnSent<T>(default);
        }

        public void OnDataReceived(Connection conn, ByteData data, bool asServer)
        {
            try
            {
                if (_asServer != asServer)
                    return;

                ProcessData(conn, data);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        void ProcessData(Connection conn, ByteData data)
        {
            if (data.length < sizeof(uint))
                return;

            uint typeId = ReadUInt32(data.data, data.offset);
            if (typeId == _fragmentFrameTypeId)
            {
                ProcessFragment(conn, data);
                return;
            }

            if (_deferNonImmediate && !_draining && !_immediateTypeIds.Contains(typeId))
            {
                var copy = BitPackerPool.Get();
                copy.WriteBytes(data);
                _deferredMessages.Add(new DeferredMessage(conn, copy));
                return;
            }

            using (var stream = BitPackerPool.Get(data))
            {
                stream.SkipBits(sizeof(uint) * 8);


                TriggerCallback(conn, typeId, stream);

            }
        }

        static uint ReadUInt32(byte[] data, int offset)
        {
            return data[offset] |
                   ((uint)data[offset + 1] << 8) |
                   ((uint)data[offset + 2] << 16) |
                   ((uint)data[offset + 3] << 24);
        }

        void ProcessFragment(Connection conn, ByteData data)
        {
            if (data.length <= FRAGMENT_FRAME_PREFIX)
                return;

            var channel = (Channel)data.data[data.offset + 4];
            if (!IsUnreliable(channel))
                return;

            var fragment = new ByteData(data.data, data.offset + FRAGMENT_FRAME_PREFIX,
                data.length - FRAGMENT_FRAME_PREFIX);
            bool sequenced = channel == Channel.UnreliableSequenced;
            if (!_fragmentation.Receive(conn.connectionId, (byte)channel, sequenced, fragment, out var assembled))
                return;

            if (assembled.length >= sizeof(uint) && ReadUInt32(assembled.data, assembled.offset) == _fragmentFrameTypeId)
                return;

            ProcessData(conn, assembled);
        }

        public void FixedUpdate()
        {
            _fragmentation.CleanupStaleIfDue(FRAGMENT_TIMEOUT_MS, FRAGMENT_CLEANUP_INTERVAL_MS);
        }

        public void OnConnected(Connection conn, bool asServer)
        {
            if (_asServer == asServer)
                _fragmentation.RemoveSender(conn.connectionId);
        }

        public void OnDisconnected(Connection conn, bool asServer)
        {
            if (_asServer == asServer)
                _fragmentation.RemoveSender(conn.connectionId);
        }

        public void Subscribe<T>(BroadcastDelegate<T> callback)
        {
            uint hash = BroadcastType<T>.id;

            if (_actions.TryGetValue(hash, out var actions))
            {
                actions.Add(new BroadcastCallback<T>(callback));
                return;
            }

            _actions.Add(hash, new List<IBroadcastCallback>
            {
                new BroadcastCallback<T>(callback)
            });
        }

        public void Unsubscribe<T>(BroadcastDelegate<T> callback)
        {
            uint hash = BroadcastType<T>.id;
            if (!_actions.TryGetValue(hash, out var actions))
                return;

            object boxed = callback;

            for (int i = 0; i < actions.Count; i++)
            {
                if (actions[i].IsSame(boxed))
                {
                    // Copied so a handler can unsubscribe while the handlers are being called
                    var remaining = new List<IBroadcastCallback>(actions);
                    remaining.RemoveAt(i);
                    _actions[hash] = remaining;
                    return;
                }
            }
        }

        private void TriggerCallback(Connection conn, uint hash, BitPacker packer)
        {
            var startPos = packer.positionInBits;

            RecordReceiving(true);

            if (_actions.TryGetValue(hash, out var actions))
            {
                int count = actions.Count;
                bool hasRaw = onRawDataReceived != null;
                for (int i = 0; i < count; i++)
                {
                    actions[i].TriggerCallback(conn, packer, _asServer);
                    if (hasRaw || i + 1 < count)
                        packer.SetBitPosition(startPos);
                }
            }

            onRawDataReceived?.Invoke(conn, hash, packer);
            RecordReceiving(false);
        }

        partial void RecordSent<T>(Connection conn, in T data, bool toAll);

        partial void RecordSent<T>(IReadOnlyList<Connection> conn, in T data);

        partial void RecordReceiving(bool begin);

        public void PromoteToServerModule()
        {
            _fragmentation.Reset();
            DisposeDeferred();
            _asServer = true;
        }

        public void PostPromoteToServerModule() { }
    }
}
