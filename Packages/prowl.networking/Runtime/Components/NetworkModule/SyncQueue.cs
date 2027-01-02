using System;
using System.Collections;
using System.Collections.Generic;
using Prowl.Networking.Transports;

using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [Serializable]
    public partial class SyncQueue<T> : NetworkModule, IReadOnlyCollection<T>, ISerializationCallbackReceiver
    {
        [SerializeField] private bool _ownerAuth;

        [SerializeField] private bool _ownerOnly;
        [SerializeField] private SerializableQueue<T> _serializedQueue = new SerializableQueue<T>();
        private Queue<T> _queue = new Queue<T>();
        private readonly List<T> _initialQueue = new List<T>();
        private bool _changed;

        public delegate void SyncQueueChanged<TYPE>(SyncQueueChange<TYPE> change);

        public event SyncQueueChanged<T> onChanged;

        public bool ownerAuth => _ownerAuth;

        public override bool ownerOnly => _ownerOnly;
        public int Count => _queue.Count;

        public override void OnPoolReset()
        {
            onChanged = null;
            _queue.Clear();
            foreach (var item in _initialQueue)
                _queue.Enqueue(item);
        }

        public SyncQueue(bool ownerAuth = false, bool ownerOnly = false)
        {
            _ownerAuth = ownerAuth;
            _ownerOnly = ownerOnly;

        }

        public void OnBeforeSerialize()
        {
            // Unchanged contents are left alone, since the inspector edits the serialized queue directly.
            if (!_changed) return;
            _serializedQueue ??= new SerializableQueue<T>();
            _serializedQueue.FromQueue(_queue);
            _changed = false;
        }

        public void OnAfterDeserialize()
        {
            _serializedQueue ??= new SerializableQueue<T>();
            _queue = _serializedQueue.ToQueue();
            _initialQueue.Clear();
            _initialQueue.AddRange(_queue);
            _changed = false;
        }


        public override void OnSpawn()
        {
            if (!IsController(_ownerAuth)) return;

            if (isServer)
                SendInitialStateToAll(_queue);
            else
                SendInitialStateToServer(_queue);
        }

        public override void OnObserverAdded(PlayerID player, bool isSpawner)
        {
            if (isSpawner && ownerAuth && owner == player)
                return;

            SendInitialToTarget(player, _queue);
        }

        public T Peek()
        {
            if (_queue.Count == 0)
                throw new InvalidOperationException("Queue is empty");

            return _queue.Peek();
        }

        public bool TryPeek(out T result)
        {
            if (_queue.Count == 0)
            {
                result = default;
                return false;
            }

            result = _queue.Peek();
            return true;
        }

        public void Enqueue(T item)
        {
            if (!ValidateAuthority())
                return;

            _queue.Enqueue(item);
            var change = new SyncQueueChange<T>(SyncQueueOperation.Enqueued, item);
            InvokeChange(change);

            if (isSpawned)
            {
                if (isServer)
                    SendEnqueueToAll(item);
                else
                    SendEnqueueToServer(item);
            }
        }

        public T Dequeue()
        {
            if (!ValidateAuthority())
                return default;

            if (_queue.Count == 0)
                throw new InvalidOperationException("Queue is empty");

            T item = _queue.Dequeue();
            var change = new SyncQueueChange<T>(SyncQueueOperation.Dequeued, item);
            InvokeChange(change);

            if (isSpawned)
            {
                if (isServer)
                    SendDequeueToAll();
                else
                    SendDequeueToServer();
            }

            return item;
        }

        public bool TryDequeue(out T result)
        {
            if (!IsController(_ownerAuth) || _queue.Count == 0)
            {
                result = default;
                return false;
            }

            result = Dequeue();
            return true;
        }

        public void Clear()
        {
            if (!ValidateAuthority())
                return;

            _queue.Clear();
            var change = new SyncQueueChange<T>(SyncQueueOperation.Cleared);
            InvokeChange(change);

            if (isSpawned)
            {
                if (isServer)
                    SendClearToAll();
                else
                    SendClearToServer();
            }
        }

        public bool Contains(T item) => _queue.Contains(item);

        public void CopyTo(T[] array, int arrayIndex) => _queue.CopyTo(array, arrayIndex);

        public IEnumerator<T> GetEnumerator() => _queue.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        private bool ValidateAuthority()
        {
            if (!isSpawned)
                return true;

            bool controlling = parent.IsController(_ownerAuth);
            if (!controlling)
            {
                Debug.LogError($"Invalid permissions when modifying `<b>SyncQueue<{typeof(T).Name}> {name}</b>` on `{parent.Name}`." +
                    $"\n{GetPermissionErrorDetails(_ownerAuth, this)}");
                return false;
            }

            return true;
        }

        private void InvokeChange(SyncQueueChange<T> change)
        {
            _changed = true;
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

        #region Initial State Handling

        [TargetRpc(Channel.ReliableOrdered)]
        private void SendInitialToTarget(PlayerID player, Queue<T> items)
        {
            HandleInitialState(items);
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendInitialStateToAll(Queue<T> items)
        {
            HandleInitialState(items);
        }

        private void HandleInitialState(Queue<T> items)
        {
            if (!isHost)
            {
                if (items == null)
                    return;

                _queue.Clear();
                foreach (var item in items)
                {
                    _queue.Enqueue(item);
                }

                InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Cleared));
                foreach (var item in items)
                {
                    InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Enqueued, item));
                }
            }
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendInitialStateToServer(Queue<T> items)
        {
            if (!_ownerAuth) return;
            SendInitialStateToOthers(items);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendInitialStateToOthers(Queue<T> items)
        {
            _queue.Clear();
            foreach (var item in items)
            {
                _queue.Enqueue(item);
            }

            InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Cleared));
            foreach (var item in items)
            {
                InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Enqueued, item));
            }
        }

        #endregion

        #region RPCs

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendEnqueueToServer(T item)
        {
            if (!_ownerAuth) return;
            SendEnqueueToOthers(item);
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendEnqueueToOthers(T item)
        {
            _queue.Enqueue(item);
            InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Enqueued, item));
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendEnqueueToAll(T item)
        {
            if (!isHost)
            {
                _queue.Enqueue(item);
                InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Enqueued, item));
            }
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendDequeueToServer()
        {
            if (!_ownerAuth) return;
            SendDequeueToOthers();
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true, runLocally: true)]
        private void SendDequeueToOthers()
        {
            if (_queue.Count > 0)
            {
                T item = _queue.Dequeue();
                InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Dequeued, item));
            }
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendDequeueToAll()
        {
            if (!isHost)
            {
                if (_queue.Count > 0)
                {
                    T item = _queue.Dequeue();
                    InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Dequeued, item));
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
            _queue.Clear();
            InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Cleared));
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendClearToAll()
        {
            if (!isHost)
            {
                _queue.Clear();
                InvokeChange(new SyncQueueChange<T>(SyncQueueOperation.Cleared));
            }
        }

        #endregion
    }

    public enum SyncQueueOperation
    {
        Enqueued,
        Dequeued,
        Cleared
    }

    public struct SyncQueueChange<T>
    {
        public SyncQueueOperation operation;
        public T value;

        public SyncQueueChange(SyncQueueOperation operation, T value = default)
        {
            this.operation = operation;
            this.value = value;
        }

        public override string ToString()
        {
            return $"Value: {value} | Operation: {operation}";
        }
    }

    [Serializable]
    public class SerializableQueue<T>
    {
        [SerializeField] private List<T> _values = new List<T>();
        [SerializeField] private List<string> _stringValues = new List<string>();

        private static readonly bool _isValueSerializable =
            typeof(T).IsSerializable || typeof(EngineObject).IsAssignableFrom(typeof(T));

        private void EnsureLists()
        {
            _values ??= new List<T>();
            _stringValues ??= new List<string>();
        }

        public Queue<T> ToQueue()
        {
            EnsureLists();
            var queue = new Queue<T>();

            if (_isValueSerializable)
            {
                foreach (var value in _values)
                {
                    queue.Enqueue(value);
                }
            }
            else
            {
                foreach (var _ in _stringValues)
                {
                    queue.Enqueue(default);
                }
            }

            return queue;
        }

        public void FromQueue(Queue<T> queue)
        {
            if (queue == null)
                return;

            EnsureLists();
            _values.Clear();
            _stringValues.Clear();

            foreach (var value in queue)
            {
                if (_isValueSerializable)
                {
                    _values.Add(value);
                }
                else
                {
                    _stringValues.Add(value?.ToString() ?? "null");
                }
            }
        }

        public bool IsSerializable => _isValueSerializable;
        public int Count => _isValueSerializable ? _values.Count : _stringValues.Count;

        public string GetDisplayValue(int index) => _isValueSerializable
            ? (_values[index]?.ToString() ?? "null")
            : (_stringValues[index] ?? "null");
    }
}
