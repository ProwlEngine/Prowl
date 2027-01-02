using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;
using Prowl.Runtime;
using Prowl.Vector;
using Channel = Prowl.Networking.Transports.Channel;


namespace Prowl.Networking.Modules
{
    public struct RpcRequest
    {
        [UsedByIL] public uint id;
        public PlayerID? target;

        public float timeSent;
        public float timeout;

        internal IRpcRequestCompleter completer;
    }

    internal interface IRpcRequestCompleter
    {
        void Respond(BitPacker stream);
        void Fail(Exception exception);
    }

    internal sealed class TaskRequestCompleter : IRpcRequestCompleter
    {
        private readonly TaskCompletionSource<bool> _tcs = new TaskCompletionSource<bool>();
        public Task task => _tcs.Task;
        public void Respond(BitPacker stream) => _tcs.SetResult(true);
        public void Fail(Exception exception) => _tcs.SetException(exception);
    }

    internal sealed class TaskRequestCompleter<T> : IRpcRequestCompleter
    {
        private readonly TaskCompletionSource<T> _tcs = new TaskCompletionSource<T>();
        public Task<T> task => _tcs.Task;

        public void Respond(BitPacker stream)
        {
            T response = default;
            Packer<T>.Read(stream, ref response);
            _tcs.SetResult(response);
        }

        public void Fail(Exception exception) => _tcs.SetException(exception);
    }

    public struct RpcResponse
    {
        public PlayerID? sender;
        public PlayerID? forward;
        public Channel? channel;
        public PackedUInt id;
        public ByteData data;
    }

    public struct RpcRejection
    {
        public PlayerID? sender;
        public PlayerID? forward;
        public Channel? channel;
        public PackedUInt id;
        public RpcError error;
    }

    /// <summary>
    /// Envelope for responses to immediate RPCs; registered as an immediate broadcast
    /// type so the response dispatches on arrival instead of waiting for the tick.
    /// </summary>
    public struct ImmediateRpcResponse
    {
        public RpcResponse response;
    }

    /// <inheritdoc cref="ImmediateRpcResponse"/>
    public struct ImmediateRpcRejection
    {
        public RpcRejection rejection;
    }

    [PackerDependencies]
    public class RpcRequestResponseModule : INetworkModule, IFixedUpdate, IConnectionStateListener, IPromoteToServerModule
    {
        private readonly NetworkManager _manager;
        private readonly PlayersManager _playersManager;
        private readonly List<RpcRequest> _requests = new List<RpcRequest>();

        private uint _nextId;
        private bool _asServer;

        public RpcRequestResponseModule(NetworkManager manager, PlayersManager playersManager, bool asServer)
        {
            _asServer = asServer;
            _playersManager = playersManager;
            _manager = manager;
        }

        public void PromoteToServerModule()
        {
            _asServer = true;
        }

        public void PostPromoteToServerModule() { }

        public void Enable(bool asServer)
        {
            _playersManager.Subscribe<RpcResponse>(OnRpcResponse);
            _playersManager.Subscribe<RpcRejection>(OnRpcRejection);
            _playersManager.RegisterImmediateType<ImmediateRpcResponse>();
            _playersManager.Subscribe<ImmediateRpcResponse>(OnImmediateRpcResponse);
            _playersManager.RegisterImmediateType<ImmediateRpcRejection>();
            _playersManager.Subscribe<ImmediateRpcRejection>(OnImmediateRpcRejection);
            _playersManager.onPlayerLeft += OnPlayerLeft;
        }

        public void Disable(bool asServer)
        {
            _playersManager.Unsubscribe<RpcResponse>(OnRpcResponse);
            _playersManager.Unsubscribe<RpcRejection>(OnRpcRejection);
            _playersManager.Unsubscribe<ImmediateRpcResponse>(OnImmediateRpcResponse);
            _playersManager.UnregisterImmediateType<ImmediateRpcResponse>();
            _playersManager.Unsubscribe<ImmediateRpcRejection>(OnImmediateRpcRejection);
            _playersManager.UnregisterImmediateType<ImmediateRpcRejection>();
            _playersManager.onPlayerLeft -= OnPlayerLeft;
            FailAllRequests();
        }

        public void OnConnectionState(ConnectionState state, bool asServer)
        {
            if (state == ConnectionState.Disconnected) FailAllRequests();
        }

        private void FailAllRequests()
        {
            RpcRequest[] waiting = _requests.ToArray();
            _requests.Clear();
            foreach (RpcRequest request in waiting)
            {
                try
                {
                    request.completer.Fail(new RpcNetworkStoppedException(
                        $"Async RPC with request id of '{request.id}' failed because the network stopped."));
                }
                catch (Exception e)
                {
                    Debug.LogError($"Error while failing RPC request after the network stopped: {e}");
                }
            }
        }

        private void OnPlayerLeft(PlayerID player, bool asServer)
        {
            for (int i = 0; i < _requests.Count; i++)
            {
                var request = _requests[i];
                if (!request.target.HasValue || request.target.Value.isServer || request.target.Value != player)
                    continue;

                _requests.RemoveAt(i);
                i--;

                try
                {
                    request.completer.Fail(new RpcTargetDisconnectedException(player,
                        $"Async RPC with request id of '{request.id}' failed because target player '{player}' disconnected."));
                }
                catch (Exception e)
                {
                    Debug.LogError($"Error while failing RPC request after target disconnect: {e}");
                }
            }
        }

        private void OnRpcResponse(PlayerID conn, RpcResponse data, bool asServer)
            => HandleRpcResponse(conn, data, asServer, false);

        private void OnImmediateRpcResponse(PlayerID conn, ImmediateRpcResponse data, bool asServer)
            => HandleRpcResponse(conn, data.response, asServer, true);

        private void HandleRpcResponse(PlayerID conn, RpcResponse data, bool asServer, bool immediate)
        {
            var localPlayer = _manager.localPlayer;

            switch (asServer)
            {
                case true when data.forward.HasValue && data.forward != localPlayer:
                    data.sender = conn;
                    var relayChannel = data.channel ?? Channel.ReliableOrdered;
                    if (immediate)
                        SendImmediateResponse(data.forward.Value, data, relayChannel, null);
                    else
                        _playersManager.Send(data.forward.Value, data, relayChannel);
                    return;
                case true:
                    data.sender = null;
                    break;
            }

            var actualSender = data.sender ?? conn;

            for (int i = 0; i < _requests.Count; i++)
            {
                var request = _requests[i];
                if (request.id == data.id && (!request.target.HasValue || request.target == actualSender ||
                                              !data.sender.HasValue && request.target.Value.isServer))
                {
                    _requests.RemoveAt(i);

                    try
                    {
                        using var stream = RPCModule.AllocStream(false);
                        stream.WriteBytes(data.data);
                        stream.ResetPositionAndMode(true);

                        request.completer.Respond(stream);
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"Error while processing RPC response: {e}");
                        request.completer.Fail(e);
                    }

                    break;
                }
            }
        }

        private void OnRpcRejection(PlayerID conn, RpcRejection data, bool asServer)
            => HandleRpcRejection(conn, data, asServer, false);

        private void OnImmediateRpcRejection(PlayerID conn, ImmediateRpcRejection data, bool asServer)
            => HandleRpcRejection(conn, data.rejection, asServer, true);

        private void HandleRpcRejection(PlayerID conn, RpcRejection data, bool asServer, bool immediate)
        {
            var localPlayer = _manager.localPlayer;

            switch (asServer)
            {
                case true when data.forward.HasValue && data.forward != localPlayer:
                    data.sender = conn;
                    var relayChannel = data.channel ?? Channel.ReliableOrdered;
                    if (immediate)
                        SendImmediateRejection(data.forward.Value, data, relayChannel);
                    else
                        _playersManager.Send(data.forward.Value, data, relayChannel);
                    return;
                case true:
                    data.sender = null;
                    break;
            }

            var actualSender = data.sender ?? conn;

            for (int i = 0; i < _requests.Count; i++)
            {
                var request = _requests[i];
                if (request.id == data.id && (!request.target.HasValue || request.target == actualSender ||
                                              !data.sender.HasValue && request.target.Value.isServer))
                {
                    _requests.RemoveAt(i);

                    try
                    {
                        request.completer.Fail(new RpcRejectedException(data.error));
                    }
                    catch (Exception e)
                    {
                        Debug.LogError($"Error while processing RPC rejection: {e}");
                    }

                    break;
                }
            }
        }

        public void SendRejection(PlayerID originalSender, uint requestId, RpcError error, Channel channel,
            bool immediate = false)
        {
            var rejection = new RpcRejection
            {
                id = requestId,
                error = error,
                channel = channel
            };

            if (_asServer)
            {
                if (originalSender.isServer || _manager.isHost && originalSender == _manager.localPlayer)
                {
                    OnRpcRejection(_manager.localPlayer, rejection, true);
                    return;
                }

                if (immediate)
                    SendImmediateRejection(originalSender, rejection, channel);
                else
                    _playersManager.Send(originalSender, rejection, channel);
                return;
            }

            rejection.forward = originalSender;

            if (immediate)
                SendImmediateRejection(null, rejection, channel);
            else
                _playersManager.SendToServer(rejection, channel);
        }

        private void SendImmediateRejection(PlayerID? target, RpcRejection rejection, Channel channel)
        {
            var wrapped = new ImmediateRpcRejection { rejection = rejection };

            if (target.HasValue)
                _playersManager.Send(target.Value, wrapped, channel);
            else
                _playersManager.SendToServer(wrapped, channel);

            if (_manager.TryGetModule<RPCModule>(_asServer, out var rpcModule))
                rpcModule.MarkImmediateContentPending();
        }

        [UsedByIL]
        public static Task GetNextIdStatic(PlayerID? target, RPCType rpcType, float timeout, out RpcRequest request)
        {
            var networkManager = NetworkManager.main;
            request = default;

            if (networkManager.IsNotValid())
            {
                return Task.FromException(new InvalidOperationException(
                    "NetworkManager is not initialized. Make sure you have a NetworkManager active."));
            }

            bool asServer = rpcType switch
            {
                RPCType.ServerRPC => !networkManager.isClient,
                RPCType.TargetRPC => networkManager.isServer,
                RPCType.ObserversRPC => networkManager.isServer,
                _ => throw new ArgumentOutOfRangeException(nameof(rpcType), rpcType, null)
            };

            if (!networkManager.TryGetModule(out RpcRequestResponseModule rpcModule, asServer))
            {
                return Task.FromException(new InvalidOperationException(
                    "RpcRequestResponseModule is not initialized.."));
            }

            return rpcModule.GetNextId(rpcType == RPCType.ServerRPC ? PlayerID.Server : target, timeout, out request);
        }

        [UsedByIL]
        public static Task<T> GetNextIdStatic<T>(PlayerID? target, RPCType rpcType, float timeout,
            out RpcRequest request)
        {
            var networkManager = NetworkManager.main;
            request = default;

            if (networkManager.IsNotValid())
            {
                return Task.FromException<T>(new InvalidOperationException(
                    "NetworkManager is not initialized. Make sure you have a NetworkManager active."));
            }

            bool asServer = rpcType switch
            {
                RPCType.ServerRPC => !networkManager.isClient,
                RPCType.TargetRPC => networkManager.isServer,
                RPCType.ObserversRPC => networkManager.isServer,
                _ => throw new ArgumentOutOfRangeException(nameof(rpcType), rpcType, null)
            };

            if (!networkManager.TryGetModule(out RpcRequestResponseModule rpcModule, asServer))
            {
                return Task.FromException<T>(new InvalidOperationException(
                    "RpcRequestResponseModule is not initialized.."));
            }

            return rpcModule.GetNextId<T>(rpcType == RPCType.ServerRPC ? PlayerID.Server : target, timeout, out request);
        }
        public Task GetNextId(PlayerID? target, float timeout, out RpcRequest request)
        {
            var completer = new TaskRequestCompleter();
            request = NewRequest(target, timeout, completer);
            _requests.Add(request);
            return completer.task;
        }
        public Task<T> GetNextId<T>(PlayerID? target, float timeout, out RpcRequest request)
        {
            var completer = new TaskRequestCompleter<T>();
            request = NewRequest(target, timeout, completer);
            _requests.Add(request);
            return completer.task;
        }

        private RpcRequest NewRequest(PlayerID? target, float timeout, IRpcRequestCompleter completer)
        {
            return new RpcRequest
            {
                id = _nextId++,
                target = target,
                timeSent = Time.UnscaledTotalTime,
                timeout = timeout,
                completer = completer
            };
        }

        public void FixedUpdate()
        {
            for (int i = 0; i < _requests.Count; i++)
            {
                var request = _requests[i];
                if (Time.UnscaledTotalTime - request.timeSent > request.timeout)
                {
                    _requests.RemoveAt(i);
                    i--;
                    request.completer.Fail(new TimeoutException(
                        $"Async RPC with request id of '{request.id}' timed out after {request.timeout} seconds."));
                }
            }
        }

        private void SendResponseToSender(RpcResponse responsePacket, RPCInfo info, Channel channel)
        {
            // Server responding to its own RPC - direct loopback since
            // BroadcastModule.SendToServer is a no-op on the server side
            if (info.asServer && info.sender.isServer)
            {
                OnRpcResponse(info.sender, responsePacket, true);
                return;
            }

            var mtuOverride = info.compileTimeSignature.mtuExceeded.AsOverride();

            if (info.compileTimeSignature.immediate)
            {
                SendImmediateResponse(info.asServer ? info.sender : (PlayerID?)null, responsePacket, channel, mtuOverride);
                return;
            }

            if (info.asServer)
                _playersManager.Send(info.sender, responsePacket, channel, mtuOverride);
            else
                _playersManager.SendToServer(responsePacket, channel, mtuOverride);
        }

        private void SendImmediateResponse(PlayerID? target, RpcResponse responsePacket, Channel channel,
            MTUExceededBehaviour? mtuOverride)
        {
            var wrapped = new ImmediateRpcResponse { response = responsePacket };

            if (target.HasValue)
                _playersManager.Send(target.Value, wrapped, channel, mtuOverride);
            else
                _playersManager.SendToServer(wrapped, channel, mtuOverride);

            // the response bypasses the immediate RPC batch, so poke the module
            // to still force a transport send this frame
            if (_manager.TryGetModule<RPCModule>(_asServer, out var rpcModule))
                rpcModule.MarkImmediateContentPending();
        }

        private static void SendEmptyResponse(RPCInfo info, uint reqId, NetworkManager manager)
        {
            try
            {
                if (!manager.TryGetModule<RpcRequestResponseModule>(info.asServer, out var rpcModule))
                    return;

                var isForwarded = info is { asServer: false, sender: { isServer: false } };

                var responsePacket = new RpcResponse
                {
                    id = reqId,
                    data = ByteData.empty,
                    forward = isForwarded ? info.sender : null,
                    channel = isForwarded ? info.compileTimeSignature.channel : null
                };

                var channel = info.compileTimeSignature.channel;
                rpcModule.SendResponseToSender(responsePacket, info, channel);
            }
            catch (Exception e)
            {
                Debug.LogError($"Failed to send empty RPC response: {e}");
            }
        }

        [UsedByIL]
        public static async void CompleteRequestWithEmptyResponse(Task response, RPCInfo info, uint reqId,
            NetworkManager manager)
        {
            try
            {
                await response;
                SendEmptyResponse(info, reqId, manager);
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error while processing RPC response: {ex}");
                SendEmptyResponse(info, reqId, manager);
            }
        }

        private static Type GetTaskResultType(object maybeTask)
        {
            var type = maybeTask?.GetType();
            return type is { IsGenericType: true } ? type.GetGenericArguments()[0] : null;
        }

        static async Task<object> AwaitAnyTaskAsync(object maybeTask)
        {
            if (maybeTask is not Task task)
                return null;

            await task;
            return task.GetType().IsGenericType ? task.GetType().GetProperty("Result")?.GetValue(task) : null;
        }

        [UsedByIL]
        public static void CompleteRequestWithResponseObject(object task, RPCInfo info, uint reqId, NetworkManager manager)
        {
            CompleteRequestWithResponse(task, info, reqId, manager);
        }

        [UsedByIL]
        public static async void CompleteRequestWithResponse(object task, RPCInfo info, uint reqId, NetworkManager manager)
        {
            try
            {
                var taskResultType = GetTaskResultType(task);
                object result = await AwaitAnyTaskAsync(task);

                if (manager.TryGetModule<RpcRequestResponseModule>(info.asServer, out var rpcModule))
                {
                    var isForwarded = info is { asServer: false, sender: { isServer: false } };

                    using var tmpStream = RPCModule.AllocStream(false);

                    Packer.Write(tmpStream, taskResultType, result);

                    var responsePacket = new RpcResponse
                    {
                        id = reqId,
                        data = tmpStream.ToByteData(),
                        forward = isForwarded ? info.sender : null,
                        channel = isForwarded ? info.compileTimeSignature.channel : null
                    };

                    var channel = info.compileTimeSignature.channel;
                    rpcModule.SendResponseToSender(responsePacket, info, channel);
                }
                else
                {
                    Debug.LogError("Failed to get module, response won't be sent and receiver will timeout.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error while processing RPC response: {ex}");
            }
        }

        [UsedByIL]
        public static void CompleteRequestWithResponseObject<T>(object task, RPCInfo info, uint reqId,
            NetworkManager manager)
        {
            if (task is not Task<T> response)
            {
                Debug.LogError("Task is not Task<T>, response won't be sent and receiver will timeout.");
                return;
            }

            CompleteRequestWithResponse(response, info, reqId, manager);
        }

        [UsedByIL]
        public static async void CompleteRequestWithResponse<T>(Task<T> response, RPCInfo info, uint reqId,
            NetworkManager manager)
        {
            try
            {
                var result = await response;

                if (manager.TryGetModule<RpcRequestResponseModule>(info.asServer, out var rpcModule))
                {
                    var isForwarded = info is { asServer: false, sender: { isServer: false } };
                    using var tmpStream = RPCModule.AllocStream(false);

                    Packer<T>.Write(tmpStream, result);

                    var responsePacket = new RpcResponse
                    {
                        id = reqId,
                        data = tmpStream.ToByteData(),
                        forward = isForwarded ? info.sender : null,
                        channel = isForwarded ? info.compileTimeSignature.channel : null
                    };

                    var channel = info.compileTimeSignature.channel;
                    rpcModule.SendResponseToSender(responsePacket, info, channel);
                }
                else
                {
                    Debug.LogError("Failed to get module, response won't be sent and receiver will timeout.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Error while processing RPC response: {ex}");
            }
        }

    }
}
