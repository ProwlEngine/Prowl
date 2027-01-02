using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using System;
using System.Collections;
using System.Collections.Generic;
using Prowl.Networking.Transports;

using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public enum SyncArrayOperation
    {
        Set,
        Cleared,
        Resized
    }

    public readonly struct SyncArrayChange<T>
    {
        public readonly SyncArrayOperation operation;
        public readonly T value;
        public readonly T oldValue;
        public readonly int index;

        private SyncArrayChange(SyncArrayOperation operation, T value, T oldValue, int index)
        {
            this.operation = operation;
            this.value = value;
            this.oldValue = oldValue;
            this.index = index;
        }

        public static SyncArrayChange<T> Set(T newValue, T oldValue, int index)
        {
            return new SyncArrayChange<T>(SyncArrayOperation.Set, newValue, oldValue, index);
        }

        public static SyncArrayChange<T> SetDirty(T value, int index)
        {
            return new SyncArrayChange<T>(SyncArrayOperation.Set, value, value, index);
        }

        public static SyncArrayChange<T> Cleared()
        {
            return new SyncArrayChange<T>(SyncArrayOperation.Cleared, default(T), default(T), -1);
        }

        public static SyncArrayChange<T> Resized()
        {
            return new SyncArrayChange<T>(SyncArrayOperation.Resized, default(T), default(T), -1);
        }

        public override string ToString()
        {
            string valueStr = $"Value: {value} | OldValue: {oldValue} | Operation: {operation} | Index: {index}";
            return valueStr;
        }
    }

    [Serializable]
    public partial class SyncArray<T> : NetworkModule, IList<T>, ISerializationCallbackReceiver, ITickListener
    {
        [SerializeField] private bool _ownerAuth;

        [SerializeField] private bool _ownerOnly;
        [SerializeField] private List<T> _serializedItems;
        [SerializeField] private int _length;
        [SerializeField] private float _sendIntervalInSeconds;

        private T[] _array;
        private T[] _initialArray;

        public delegate void SyncArrayChanged<TYPE>(SyncArrayChange<TYPE> change);

        public event SyncArrayChanged<T> onChanged;

        public bool ownerAuth => _ownerAuth;

        public override bool ownerOnly => _ownerOnly;

        public float sendIntervalInSeconds
        {
            get => _sendIntervalInSeconds;
            set => _sendIntervalInSeconds = value;
        }

        public int Length
        {
            get => _length;
            set
            {
                if (!ValidateAuthority())
                    return;

                if (_length == value)
                    return;

                Array.Resize(ref _array, value);
                _length = value;

                var change = SyncArrayChange<T>.Resized();
                InvokeChange(change);

                if (isSpawned)
                {
                    if (_isDirty)
                        FlushPendingChanges();

                    if (isServer)
                        SendResizeToAll(value);
                    else
                        SendResizeToServer(value);
                }
            }
        }

        public int Count => _length;
        public bool IsReadOnly => false;
        private List<SyncArrayChange<T>> _pendingChanges = new();
        private float _lastSendTime;
        private bool _isDirty;

        public SyncArray(int length = 0, bool ownerAuth = false, bool ownerOnly = false)
        {
            _ownerAuth = ownerAuth;
            _ownerOnly = ownerOnly;
            _length = length;
            _array = new T[length];
            _initialArray = new T[length];
            _serializedItems = new List<T>(length);
            for (int i = 0; i < length; i++)
                _serializedItems.Add(default);
        }

        public void OnBeforeSerialize()
        {
            _serializedItems ??= new List<T>();
            _array ??= new T[_length];

            _serializedItems.Clear();
            for (int i = 0; i < _length && i < _array.Length; i++)
            {
                _serializedItems.Add(_array[i]);
            }
        }

        public void OnAfterDeserialize()
        {
            _serializedItems ??= new List<T>();
            _array = new T[_length];

            for (int i = 0; i < _serializedItems.Count && i < _length; i++)
                _array[i] = _serializedItems[i];

            _initialArray = (T[])_array.Clone();
        }

        public T this[int index]
        {
            get
            {
                if (index < 0 || index >= _length)
                    throw new IndexOutOfRangeException();

                return _array[index];
            }
            set
            {
                if (!ValidateAuthority())
                    return;

                if (index < 0 || index >= _length)
                    throw new IndexOutOfRangeException();

                if (NetworkEquality<T>.Equals(_array[index], value))
                    return;

                var oldValue = _array[index];
                _array[index] = value;

                var change = SyncArrayChange<T>.Set(value, oldValue, index);
                InvokeChange(change);

                if (isSpawned)
                {
                    if (_isDirty)
                        FlushPendingChanges();

                    if (isServer)
                        SendSetToAll(index, value);
                    else
                        SendSetToServer(index, value);
                }
            }
        }

        private TickManager _subscribedTicker;
        private int _tickHandle;

        private void SubscribeToTickManager()
        {
            if (_subscribedTicker != null || parent.IsNotValid())
                return;

            var ticker = networkManager.IsValid() ? networkManager.tickModule : null;
            if (ticker == null)
                return;

            _subscribedTicker = ticker;
            _tickHandle = ticker.AddModuleTick(this);
        }

        private void UnsubscribeFromTickManager()
        {
            if (_subscribedTicker == null)
                return;

            _subscribedTicker.RemoveModuleTick(_tickHandle, this);
            _subscribedTicker = null;
        }

        public override void OnSpawn()
        {
            if (_isDirty)
                SubscribeToTickManager();
        }

        public override void OnDespawned()
        {
            UnsubscribeFromTickManager();
        }

        public override void OnInitializeModules()
        {
            base.OnInitializeModules();
            if (!IsController(_ownerAuth)) return;

            if (isServer)
                SendInitialArrayToAll(_array);
            else
                SendInitialArrayToServer(_array);
        }

        public override void OnObserverAdded(PlayerID player, bool isSpawner)
        {
            if (isSpawner && ownerAuth && owner == player)
                return;

            if (_isDirty && IsController(_ownerAuth))
                FlushPendingChanges();

            SendInitialArrayToTarget(player, _array);
        }

        private void QueueChange(SyncArrayChange<T> change)
        {
            _pendingChanges.Add(change);
            _isDirty = true;
            if (isSpawned)
                SubscribeToTickManager();
        }

        [TargetRpc(Channel.ReliableOrdered)]
        private void SendInitialArrayToTarget(PlayerID player, T[] items)
        {
            HandleInitialArray(items);
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendInitialArrayToAll(T[] items)
        {
            if (!isHost)
                HandleInitialArray(items);
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendInitialArrayToServer(T[] items)
        {
            if (!_ownerAuth) return;
            SendInitialArrayToOthers(items);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendInitialArrayToOthers(T[] items)
        {
            HandleInitialArray(items);
        }

        private void HandleInitialArray(T[] items)
        {
            int newLength = items != null ? items.Length : 0;
            if (_length != newLength)
            {
                Array.Resize(ref _array, newLength);
                _length = newLength;
                InvokeChange(SyncArrayChange<T>.Resized());
                InvokeChange(SyncArrayChange<T>.Cleared());
            }

            for (int i = 0; i < newLength; i++)
            {
                var oldValue = _array[i];
                var newValue = items[i];
                _array[i] = newValue;
                InvokeChange(SyncArrayChange<T>.Set(newValue, oldValue, i));
            }
        }

        public void Clear()
        {
            if (!ValidateAuthority())
                return;

            Array.Clear(_array, 0, _length);

            var change = SyncArrayChange<T>.Cleared();
            QueueChange(change);
            InvokeChange(change);
        }

        public int IndexOf(T item)
        {
            for (int i = 0; i < _length; i++)
            {
                if (EqualityComparer<T>.Default.Equals(_array[i], item))
                    return i;
            }
            return -1;
        }

        public void Insert(int index, T item)
        {
            throw new NotSupportedException("SyncArray does not support insertion. Use Resize and Set operations instead.");
        }

        public void RemoveAt(int index)
        {
            throw new NotSupportedException("SyncArray does not support removal. Use Resize and Set operations instead.");
        }

        public void Add(T item)
        {
            throw new NotSupportedException("SyncArray does not support Add. Use Resize and Set operations instead.");
        }

        public bool Remove(T item)
        {
            throw new NotSupportedException("SyncArray does not support Remove. Use Resize and Set operations instead.");
        }

        public bool Contains(T item)
        {
            return IndexOf(item) != -1;
        }

        public void CopyTo(T[] array, int arrayIndex)
        {
            if (array == null)
                throw new ArgumentNullException(nameof(array));

            if (arrayIndex < 0)
                throw new ArgumentOutOfRangeException(nameof(arrayIndex));

            if (array.Length - arrayIndex < _length)
                throw new ArgumentException("Destination array is not long enough");

            Array.Copy(_array, 0, array, arrayIndex, _length);
        }

        public T[] ToArray()
        {
            T[] result = new T[_length];
            Array.Copy(_array, result, _length);
            return result;
        }

        public struct Enumerator : IEnumerator<T>
        {
            private readonly T[] _array;
            private readonly int _length;
            private int _index;

            internal Enumerator(T[] array, int length)
            {
                _array = array;
                _length = length;
                _index = -1;
            }

            public T Current => _array[_index];
            object IEnumerator.Current => _array[_index];
            public bool MoveNext() => ++_index < _length;
            public void Reset() => _index = -1;
            public void Dispose() { }
        }

        public Enumerator GetEnumerator() => new Enumerator(_array, _length);
        IEnumerator<T> IEnumerable<T>.GetEnumerator() => new Enumerator(_array, _length);
        IEnumerator IEnumerable.GetEnumerator() => new Enumerator(_array, _length);

        public void SetDirty(int index)
        {
            if (!isSpawned) return;

            if (!ValidateAuthority())
                return;

            if (index < 0 || index >= _length)
            {
                Debug.LogError($"Invalid index {index} for SetDirty in SyncArray. Array length: {_length}");
                return;
            }

            var value = _array[index];
            var change = SyncArrayChange<T>.SetDirty(value, index);
            QueueChange(change);
            InvokeChange(change);
        }

        private bool ValidateAuthority()
        {
            if (!isSpawned)
                return true;

            bool controlling = parent.IsController(_ownerAuth);
            if (!controlling)
            {
                Debug.LogError($"Invalid permissions when modifying `<b>SyncArray<{typeof(T).Name}> {name}</b>` on `{parent.Name}`." +
                    $"\n{GetPermissionErrorDetails(_ownerAuth, this)}");
                return false;
            }
            return true;
        }

        private void InvokeChange(SyncArrayChange<T> change)
        {
            RecordedChanged();
            try
            {
                onChanged?.Invoke(change);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        public override void OnPoolReset()
        {
            UnsubscribeFromTickManager();
            onChanged = null;
            _pendingChanges.Clear();
            _array = (T[])_initialArray.Clone();
            _length = _array.Length;
            _lastSendTime = default;
            _isDirty = default;
        }

        private void FlushPendingChanges()
        {
            for (int i = 0; i < _pendingChanges.Count; i++)
            {
                var change = _pendingChanges[i];
                switch (change.operation)
                {
                    case SyncArrayOperation.Set:
                        if (isServer) SendSetToAll(change.index, change.value);
                        else SendSetToServer(change.index, change.value);
                        break;
                    case SyncArrayOperation.Resized:
                        if (isServer) SendResizeToAll(_length);
                        else SendResizeToServer(_length);
                        break;
                    case SyncArrayOperation.Cleared:
                        if (isServer) SendClearToAll();
                        else SendClearToServer();
                        break;
                }
            }

            _pendingChanges.Clear();
            _lastSendTime = Time.TimeSinceStartup;
            _isDirty = false;
            UnsubscribeFromTickManager();
        }

        public void OnTick()
        {
            if (!_isDirty || parent.IsNotValid() || !IsController(_ownerAuth) || (!isServer && !isClient))
            {
                UnsubscribeFromTickManager();
                return;
            }

            if (!parent.isFullySpawned)
                return;

            float timeSinceLastSend = Time.TimeSinceStartup - _lastSendTime;

            if (timeSinceLastSend < _sendIntervalInSeconds)
                return;

            FlushPendingChanges();
        }

        #region RPCs

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendSetToServer(int index, T value)
        {
            if (!_ownerAuth) return;
            SendSetToOthers(index, value);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendSetToOthers(int index, T value)
        {
            if (index >= 0 && index < _length)
            {
                var oldValue = _array[index];
                _array[index] = value;
                var change = SyncArrayChange<T>.Set(value, oldValue, index);
                InvokeChange(change);
            }
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendSetToAll(int index, T value)
        {
            if (!isHost)
            {
                if (index >= 0 && index < _length)
                {
                    var oldValue = _array[index];
                    _array[index] = value;
                    var change = SyncArrayChange<T>.Set(value, oldValue, index);
                    InvokeChange(change);
                }
            }
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendClearToServer()
        {
            if (!_ownerAuth) return;
            SendClearToOthers();
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendClearToOthers()
        {
            Array.Clear(_array, 0, _length);
            var change = SyncArrayChange<T>.Cleared();
            InvokeChange(change);
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendClearToAll()
        {
            if (!isHost)
            {
                Array.Clear(_array, 0, _length);
                var change = SyncArrayChange<T>.Cleared();
                InvokeChange(change);
            }
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendResizeToServer(int newLength)
        {
            if (!_ownerAuth) return;
            DeserializationLimits.ValidateCollectionLength<T>(newLength);
            SendResizeToOthers(newLength);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendResizeToOthers(int newLength)
        {
            if (_length != newLength)
            {
                Array.Resize(ref _array, newLength);
                _length = newLength;
                var change = SyncArrayChange<T>.Resized();
                InvokeChange(change);
            }
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendResizeToAll(int newLength)
        {
            if (!isHost)
            {
                if (_length != newLength)
                {
                    Array.Resize(ref _array, newLength);
                    _length = newLength;
                    var change = SyncArrayChange<T>.Resized();
                    InvokeChange(change);
                }
            }
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendSetDirtyToServer(int index, T value)
        {
            if (!_ownerAuth) return;
            SendSetDirtyToOthers(index, value);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendSetDirtyToOthers(int index, T value)
        {
            if (index >= 0 && index < _length)
            {
                _array[index] = value;
                var change = SyncArrayChange<T>.SetDirty(value, index);
                InvokeChange(change);
            }
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendSetDirtyToAll(int index, T value)
        {
            if (!isHost)
            {
                if (index >= 0 && index < _length)
                {
                    _array[index] = value;
                    var change = SyncArrayChange<T>.SetDirty(value, index);
                    InvokeChange(change);
                }
            }
        }

        [ServerRpc(Channel.ReliableOrdered)]
        private void ForceSendReliable()
        {
            if (!_ownerAuth) return;
            ForceSendReliable_Internal();
        }

        private void ForceSendReliable_Internal()
        {
            SendInitialArrayToAll(_array);
        }

        #endregion
    }
}
