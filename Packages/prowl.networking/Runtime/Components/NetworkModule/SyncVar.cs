using Prowl.Networking.Modules;
using System;
using System.Runtime.CompilerServices;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;

using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [Serializable]
    public partial class SyncVar<T> : NetworkModule, ISerializationCallbackReceiver, ITickListener
    {
        [SerializeField] private T _value;

        private bool _isDirty;

        [SerializeField, Space(-5), Header("Sync Settings")]
        private bool _ownerAuth;

        [SerializeField] private bool _ownerOnly;

        [SerializeField] private float _sendIntervalInSeconds;

        public bool ownerAuth => _ownerAuth;

        public override bool ownerOnly => _ownerOnly;

        public float sendIntervalInSeconds
        {
            get => _sendIntervalInSeconds;
            set => _sendIntervalInSeconds = value;
        }

        public event Action<T> onChanged;

        public delegate void ActionWithOld(T oldValue, T newValue);
        public event ActionWithOld onChangedWithOld;

        public bool isControllingSyncVar { get; private set; }

        private bool _ignoreServerUpdates;

        public T value
        {
            get => _value;
            set
            {
                ulong? hash = null;

                if (_hashValue)
                {
                    _valueHash ??= HashValue(_value);
                    hash = HashValue(value);
                }

                if (hash == _valueHash && NetworkEquality<T>.Default.Equals(value, _value))
                    return;

                if (isSpawned && !isControllingSyncVar)
                {
                    InvalidateIsController(); // Re-check controller status in case it changed since last check.
                    if (!isControllingSyncVar)
                    {
                        Debug.LogError($"Invalid permissions when setting `<b>SyncVar<{typeof(T).Name}> {name}</b>` on `{parent.Name}`." +
                            $"\n{GetPermissionErrorDetails(_ownerAuth, this)}");
                        return;
                    }
                }

                var oldValue = _value;
                _value = value;
                _valueHash = hash;
                RecordedChanged();
                _ignoreServerUpdates = true;

                SetDirty();
                TriggerEvents(oldValue);
            }
        }

        public override void OnPoolReset()
        {
            UnsubscribeFromTickManager();
            onChanged = null;
            onChangedWithOld = null;
            isControllingSyncVar = false;
            _isDirty = false;
            _wasLastDirty = false;
            _sentLastTick = false;
            _id = 0;
            _ignoreServerUpdates = false;
            _value = _initialValue;
            _valueHash = null;
        }

        public override void OnOwnerDisconnected(PlayerID ownerId)
        {
            InvalidateIsController();
        }

        public override void OnOwnerReconnected(PlayerID ownerId)
        {
            InvalidateIsController();

            if (_ownerAuth && isServer)
                SendLatestState(ownerId, _id, _value);
        }

        public override void OnOwnerChanged(PlayerID? oldOwner, PlayerID? newOwner, bool isSpawnEvent, bool asServer)
        {
            InvalidateIsController();

            if (isSpawnEvent)
                return;

            if (_ownerAuth)
            {
                if (asServer || !isOwner)
                    _id = 0;

                if (isOwner)
                    SetDirty();
            }
        }

        private TickManager _subscribedTicker;
        private int _tickHandle;

        private void SubscribeToTickManager()
        {
            if (_subscribedTicker != null)
                return;

            _subscribedTicker = networkManager.tickModule;
            _tickHandle = _subscribedTicker.AddModuleTick(this);
        }

        private void UnsubscribeFromTickManager()
        {
            if (_subscribedTicker == null)
                return;

            _subscribedTicker.RemoveModuleTick(_tickHandle, this);
            _subscribedTicker = null;
        }

        public override void OnInitializeModules()
        {
            InvalidateIsController();
            if (isControllingSyncVar)
                UpdateValueHash();
        }

        public override void OnEarlySpawn()
        {
            InvalidateIsController();
        }

        public override void OnSpawn()
        {
            InvalidateIsController();
        }

        public override void OnSpawnSent()
        {
            if (isServer || !isControllingSyncVar)
                return;

            if (_isDirty || !NetworkEquality<T>.Default.Equals(_value, _initialValue))
                FlushImmediately();
        }

        public override void OnObserverAdded(PlayerID player, bool isSpawner)
        {
            if (isSpawner && ownerAuth && owner == player)
                return;

            SendLatestState(player, _id, _value);
        }

        private void InvalidateIsController()
        {
            bool old = isControllingSyncVar;
            bool @new = parent.IsValid() && parent.IsController(_ownerAuth);

            isControllingSyncVar = @new;

            if (old != @new)
            {
                if (!@new)
                    _ignoreServerUpdates = false;
                else if (_hashValue && _valueHash == null)
                    UpdateValueHash();
            }
        }

        public override void OnDespawned()
        {
            InvalidateIsController();

            try
            {
                if (isControllingSyncVar && parent.IsValid() && (_isDirty || _wasLastDirty))
                {
                    ForceSendReliable();
                    _lastSendTime = Time.TimeSinceStartup;
                }
            }
            finally
            {
                _wasLastDirty = false;
                _sentLastTick = false;
                _isDirty = false;
                UnsubscribeFromTickManager();
            }
        }

        public void SetDirty()
        {
            if (!isControllingSyncVar)
                return;

            _isDirty = true;
            SubscribeToTickManager();
        }

        private float _lastSendTime;

        private void ForceSendUnreliable()
        {
            if (isServer)
                SendToAll(++_id, _value);
            else SendToServer(++_id, _value);
        }

        private void ForceSendReliable()
        {
            if (isServer)
                SendToAllReliably(++_id, _value);
            else SendToServerReliably(++_id, _value);
        }

        public void FlushImmediately()
        {
            ForceSendReliable();
            _lastSendTime = Time.TimeSinceStartup;
            _wasLastDirty = false;
            _sentLastTick = false;
            _isDirty = false;
            UnsubscribeFromTickManager();
        }

        public void OnTick()
        {
            if (!isControllingSyncVar || parent.IsNotValid())
            {
                UnsubscribeFromTickManager();
                return;
            }

            if (!parent.isFullySpawned)
                return;

            // The connection can stop while the identity is still spawned (despawning is deferred to
            // the network tick). Nothing can be sent then, and the SendToServer branch would log
            // "RPCModule is missing for client". Drop the pending update and stop ticking.
            if (!isServer && !isClient)
            {
                _isDirty = false;
                _wasLastDirty = false;
                _sentLastTick = false;
                UnsubscribeFromTickManager();
                return;
            }

            if (_isDirty)
            {
                float time = Time.TimeSinceStartup;

                if (time - _lastSendTime < _sendIntervalInSeconds)
                {
                    _sentLastTick = false;
                    return;
                }

                if (_sentLastTick)
                {
                    ForceSendUnreliable();
                    _wasLastDirty = true;
                }
                else
                {
                    ForceSendReliable();
                    _wasLastDirty = false;
                }

                _lastSendTime = time;
                _sentLastTick = true;
                _isDirty = false;
            }
            else
            {
                _sentLastTick = false;

                if (_wasLastDirty)
                {
                    ForceSendReliable();
                    _wasLastDirty = false;
                }

                UnsubscribeFromTickManager();
            }
        }

        private ulong _id;

        private bool _wasLastDirty;

        private bool _sentLastTick;

        private T _initialValue;

        private static readonly bool _hashValue =
            RuntimeHelpers.IsReferenceOrContainsReferences<T>() &&
            typeof(T) != typeof(string) &&
            !typeof(EngineObject).IsAssignableFrom(typeof(T));

        private ulong? _valueHash;

        private static ulong HashValue(T value)
        {
            using var packer = BitPackerPool.Get();
            Packer<T>.Write(packer, value);
            return packer.GetDeterministicHash64();
        }

        private void UpdateValueHash()
        {
            if (_hashValue)
                _valueHash = HashValue(_value);
        }

        public SyncVar(T initialValue = default, float sendIntervalInSeconds = 0f, bool ownerAuth = false, bool ownerOnly = false)
        {
            _initialValue = initialValue;
            _value = initialValue;
            _sendIntervalInSeconds = sendIntervalInSeconds;
            _ownerAuth = ownerAuth;
            _ownerOnly = ownerOnly;
        }

        [TargetRpc]
        private void SendLatestState(PlayerID player, PackedULong packetId, T newValue)
        {
            if (isServer)
                return;

            if (packetId.value < _id)
                return;

            if (_ignoreServerUpdates)
            {
                if (packetId.value > _id)
                    _id = packetId.value;
                return;
            }

            _id = packetId.value;

            var oldValue = _value;

            if (!Packer.Transform(ref _value, newValue))
                return;

            RecordedChanged();
            if (isControllingSyncVar)
                UpdateValueHash();
            else
                _valueHash = null;
            TriggerEvents(oldValue);
        }

        [ServerRpc(Channel.Unreliable, requireOwnership: true)]
        private void SendToServer(PackedULong packetId, T newValue)
        {
            if (!_ownerAuth)
                return;

            OnReceivedValue(packetId, newValue);
            SendToOthers(packetId, newValue);
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendToServerReliably(PackedULong packetId, T newValue)
        {
            if (!_ownerAuth)
                return;

            OnReceivedValue(packetId, newValue);
            SendToOthersReliably(packetId, newValue);
        }

        [ObserversRpc(Channel.Unreliable, excludeOwner: true)]
        private void SendToOthers(PackedULong packetId, T newValue)
        {
            if (!isServer)
                OnReceivedValue(packetId, newValue);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true)]
        private void SendToOthersReliably(PackedULong packetId, T newValue)
        {
            if (!isHost)
                OnReceivedValue(packetId, newValue);
        }

        [ObserversRpc(Channel.Unreliable)]
        private void SendToAll(PackedULong packetId, T newValue)
        {
            if (!isHost)
                OnReceivedValue(packetId, newValue);
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendToAllReliably(PackedULong packetId, T newValue)
        {
            if (!isHost)
                OnReceivedValue(packetId, newValue);
        }

        private void OnReceivedValue(PackedULong packetId, T newValue)
        {
            if (isControllingSyncVar)
                return;

            if (packetId.value <= _id)
                return;

            _id = packetId.value;
            var oldValue = _value;

            if (!Packer.Transform(ref _value, newValue))
                return;

            RecordedChanged();
            if (isControllingSyncVar)
                UpdateValueHash();
            else
                _valueHash = null;
            TriggerEvents(oldValue);
        }

        private void TriggerEvents(T oldValue)
        {
            try
            {
                onChanged?.Invoke(value);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }

            try
            {
                onChangedWithOld?.Invoke(oldValue, value);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        public static implicit operator T(SyncVar<T> syncVar)
        {
            return syncVar._value;
        }

        public override string ToString()
        {
            return value.ToString();
        }

        public void OnBeforeSerialize()
        {
        }

        public void OnAfterDeserialize()
        {
            _initialValue = _value;
        }
    }
}
