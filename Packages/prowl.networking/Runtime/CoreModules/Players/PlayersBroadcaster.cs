using System;
using System.Collections.Generic;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;

using Prowl.Runtime;
namespace Prowl.Networking
{
    public delegate void PlayerBroadcastDelegate<in T>(PlayerID player, T data, bool asServer);

    internal interface IPlayerBroadcastCallback
    {
        bool IsSame(object callback);

        void TriggerCallback(PlayerID playerId, BitPacker data, bool asServer);
    }

    internal readonly partial struct PlayerBroadcastCallback<T> : IPlayerBroadcastCallback
    {
        readonly PlayerBroadcastDelegate<T> callback;

        public PlayerBroadcastCallback(PlayerBroadcastDelegate<T> callback)
        {
            this.callback = callback;
        }

        public bool IsSame(object callbackToCmp)
        {
            return callbackToCmp is PlayerBroadcastDelegate<T> action && action == callback;
        }

        public void TriggerCallback(PlayerID playerId, BitPacker data, bool asServer)
        {
            var result = default(T);
            Packer<T>.Read(data, ref result);
            RecordReceived(playerId, in result);
            callback?.Invoke(playerId, result, asServer);
        }

        partial void RecordReceived(PlayerID playerId, in T data);
    }

    [PackerDependencies]
    public class PlayersBroadcaster : INetworkModule, IPlayerBroadcaster, IPromoteToServerModule
    {
        private readonly BroadcastModule _broadcastModule;
        private readonly PlayersManager _playersManager;

        private readonly Dictionary<uint, List<IPlayerBroadcastCallback>> _actions =
            new Dictionary<uint, List<IPlayerBroadcastCallback>>();

        private readonly List<Connection> _connections = new List<Connection>();

        private bool _asServer;

        public PlayersBroadcaster(BroadcastModule broadcastModule, PlayersManager playersManager)
        {
            _broadcastModule = broadcastModule;
            _playersManager = playersManager;
        }

        public void PromoteToServerModule()
        {
            _asServer = true;
        }

        public void PostPromoteToServerModule()
        {

        }

        public void Enable(bool asServer)
        {
            _asServer = asServer;
            _broadcastModule.onRawDataReceived += OnRawDataReceived;
        }

        private void OnRawDataReceived(Connection conn, uint hash, BitPacker data)
        {
            var player = PlayerID.Server;
            if (_asServer && !_playersManager.TryGetAuthenticatedPlayer(conn, out player))
                return;

            var bitpos = data.positionInBits;
            if (_actions.TryGetValue(hash, out var actions))
            {
                for (int i = 0; i < actions.Count; i++)
                {
                    actions[i].TriggerCallback(player, data, _asServer);
                    data.SetBitPosition(bitpos);
                }
            }
        }

        public void Disable(bool asServer)
        {
            _broadcastModule.onRawDataReceived -= OnRawDataReceived;
        }

        public void Subscribe<T>(PlayerBroadcastDelegate<T> callback) where T : new()
        {
            var hash = Hasher.GetStableHashU32(typeof(T));

            if (_actions.TryGetValue(hash, out var actions))
            {
                actions.Add(new PlayerBroadcastCallback<T>(callback));
                return;
            }

            _actions.Add(hash, new List<IPlayerBroadcastCallback>
            {
                new PlayerBroadcastCallback<T>(callback)
            });
        }

        public void Unsubscribe<T>(PlayerBroadcastDelegate<T> callback) where T : new()
        {
            var hash = Hasher.GetStableHashU32(typeof(T));
            if (!_actions.TryGetValue(hash, out var actions))
                return;

            object boxed = callback;

            for (int i = 0; i < actions.Count; i++)
            {
                if (actions[i].IsSame(boxed))
                {
                    // Copied so a handler can unsubscribe while the handlers are being called
                    var remaining = new List<IPlayerBroadcastCallback>(actions);
                    remaining.RemoveAt(i);
                    _actions[hash] = remaining;
                    return;
                }
            }
        }

        /// <summary>
        /// Raised before a reliable-ordered message to players goes out, so queued data that
        /// must precede it on the same channel (deferred spawns) can be flushed first.
        /// </summary>
        internal event Action onBeforeReliableOrderedSend;

        private bool _inBeforeSend;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void BeforeSend(Channel method)
        {
            if (method != Channel.ReliableOrdered || onBeforeReliableOrderedSend == null || _inBeforeSend)
                return;

            _inBeforeSend = true;
            try
            {
                onBeforeReliableOrderedSend();
            }
            finally
            {
                _inBeforeSend = false;
            }
        }

        public void Send<T>(PlayerID player, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            if (player != PlayerID.Server)
                BeforeSend(method);

            if (player == PlayerID.Server)
            {
                SendToServer(data, method, mtuOverride);
                return;
            }

            if (player.isBot)
                return;

            if (player == PlayerID.hostView)
            {
                _broadcastModule.SendToHostView(data, method, _playersManager);
                return;
            }

            if (_playersManager.TryGetConnection(player, out var conn))
                _broadcastModule.Send(conn, data, method, mtuOverride);
        }

        internal bool keepsHostView => _broadcastModule.keepsHostView;

        internal void SendToHostView<T>(T data, Channel method = Channel.ReliableOrdered)
        {
            if (!_broadcastModule.keepsHostView || !_playersManager.TryGetHostViewConnection(out var conn))
                return;

            BeforeSend(method);
            _broadcastModule.SendToHostView(conn, data, method);
        }

        public void Send<T>(IEnumerable<PlayerID> players, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            BeforeSend(method);
            _connections.Clear();

            bool toHostView = false;

            foreach (var player in players)
            {
                if (player.isBot)
                    continue;

                if (player == PlayerID.hostView)
                    toHostView = true;
                else if (_playersManager.TryGetConnection(player, out var conn))
                    _connections.Add(conn);
            }

            _broadcastModule.Send(_connections, data, method, mtuOverride);

            if (toHostView)
                _broadcastModule.SendToHostView(data, method, _playersManager);
        }

        public void Send<T>(IReadOnlyList<PlayerID> players, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            BeforeSend(method);
            _connections.Clear();

            bool toHostView = false;

            for (var index = 0; index < players.Count; index++)
            {
                var player = players[index];
                if (player.isBot)
                    continue;

                if (player == PlayerID.hostView)
                    toHostView = true;
                else if (_playersManager.TryGetConnection(player, out var conn))
                    _connections.Add(conn);
            }

            _broadcastModule.Send(_connections, data, method, mtuOverride);

            if (toHostView)
                _broadcastModule.SendToHostView(data, method, _playersManager);
        }

        public void Send<T>(IList<PlayerID> players, T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            BeforeSend(method);
            _connections.Clear();

            bool toHostView = false;

            for (var index = 0; index < players.Count; index++)
            {
                var player = players[index];
                if (player.isBot)
                    continue;

                if (player == PlayerID.hostView)
                    toHostView = true;
                else if (_playersManager.TryGetConnection(player, out var conn))
                    _connections.Add(conn);
            }

            _broadcastModule.Send(_connections, data, method, mtuOverride);

            if (toHostView)
                _broadcastModule.SendToHostView(data, method, _playersManager);
        }

        public void SendToAll<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            BeforeSend(method);
            _broadcastModule.SendToAll(data, method, mtuOverride);
        }

        public void SendToServer<T>(T data, Channel method = Channel.ReliableOrdered,
            MTUExceededBehaviour? mtuOverride = null)
        {
            _broadcastModule.SendToServer(data, method, mtuOverride);
        }
    }
}
