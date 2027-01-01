using System;
using Prowl.Networking.Packing;
using Prowl.Networking.Transports;
using Prowl.Networking.Utils;

using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public struct SyncEventData : IDisposable
    {
        public BitData data;

        [DontPack] private bool _ownsPacker;

        public SyncEventData AddData<T>(T value)
        {
            var packer = _ownsPacker ? data.packer : BitPackerPool.Get();
            _ownsPacker = true;

            Packer<T>.Write(packer, value);
            data = new BitData(packer);
            return this;
        }

        public T ReadData<T>()
        {
            if (data.packer == null)
                return default;

            return Packer<T>.Read(data.packer);
        }

        public BitDataScope BeginRead() => data.AutoScope();

        public void Dispose()
        {
            if (_ownsPacker)
            {
                data.Dispose();
                _ownsPacker = false;
            }

            data = default;
        }
    }

    [Serializable]
    public abstract class SyncEventBase : NetworkModule
    {
        [SerializeField] protected bool _ownerAuth;

        [SerializeField] protected bool _ownerOnly;

        /// <summary>
        /// Whether it is the owner or  the server that has the authority to invoke the event
        /// </summary>
        public bool ownerAuth => _ownerAuth;

        public override bool ownerOnly => _ownerOnly;

        protected SyncEventBase(bool ownerAuth = false, bool ownerOnly = false)
        {
            _ownerAuth = ownerAuth;
            _ownerOnly = ownerOnly;
        }

        protected bool ValidateInvoke()
        {
            if (!isSpawned) return true;

            bool controller = parent.IsController(_ownerAuth);
            if (!controller)
            {
                Debug.LogError($"Invalid permissions when invoking `<b>{GetType().Name} {name}</b>` on `{parent.Name}`." +
                    $"\n{GetPermissionErrorDetails(_ownerAuth, this)}");
                return false;
            }

            return true;
        }

        protected abstract void InvokeLocal();
    }

    [Serializable]
    public abstract class SyncEventLogic<T> : SyncEventBase
    {
        protected SyncEventData _lastData;

        protected SyncEventLogic(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        protected abstract void InvokeListeners(T data);
        protected virtual void ClearListeners() { }

        public override void OnPoolReset()
        {
            ClearListeners();
            _lastData.Dispose();
        }

        public void InvokePacket(SyncEventData data)
        {
            if (!ValidateInvoke())
            {
                data.Dispose();
                return;
            }

            _lastData.Dispose();
            _lastData = data;

            if (isSpawned)
            {
                if (isServer) SendToAll(data);
                else SendToServer(data);
            }

            InvokeLocal();
        }

        public void RemoveAllListeners(bool sync = false)
        {
            if (!sync) { ClearListeners(); return; }
            RemoveAllListenersRpc();
        }

        [ServerRpc(Channel.ReliableOrdered, requireOwnership: true)]
        private void SendToServer(SyncEventData data)
        {
            using (data)
            {
                if (!_ownerAuth)
                    return;
                SendToOthers(data);
            }
        }

        [ObserversRpc(Channel.ReliableOrdered, excludeOwner: true)]
        private void SendToOthers(SyncEventData data)
        {
            if (isServer && !isHost)
            {
                data.Dispose();
                return;
            }

            _lastData.Dispose();
            _lastData = data;
            InvokeLocal();
        }

        [ObserversRpc(Channel.ReliableOrdered)]
        private void SendToAll(SyncEventData data)
        {
            if (!isHost)
            {
                _lastData.Dispose();
                _lastData = data;
                InvokeLocal();
            }
            else data.Dispose();
        }

        [ObserversRpc(runLocally: true)]
        private void RemoveAllListenersRpc() => ClearListeners();
    }

    [Serializable]
    public class SyncEventListeners
    {
        [SerializeField] private ProwlAction _persistent = new ProwlAction();

        private event Action _listeners;

        public void AddListener(Action listener) => _listeners += listener;
        public void RemoveListener(Action listener) => _listeners -= listener;
        public void RemoveAllListeners() => _listeners = null;

        public void Invoke()
        {
            _persistent?.Invoke();
            _listeners?.Invoke();
        }
    }

    [Serializable]
    public class SyncEvent : SyncEventLogic<byte>
    {
        [SerializeField] private SyncEventListeners listeners = new SyncEventListeners();

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action listener) => listeners.AddListener(listener);
        public void RemoveListener(Action listener) => listeners.RemoveListener(listener);

        public void Invoke() => InvokePacket(default);

        protected override void InvokeLocal()
        {
            listeners.Invoke();
        }

        protected override void InvokeListeners(byte data) => listeners?.Invoke();
        protected override void ClearListeners() => listeners.RemoveAllListeners();

        public static SyncEvent operator +(SyncEvent e, Action listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent operator -(SyncEvent e, Action listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }

    [Serializable]
    public class SyncEventListeners<T>
    {
        private event Action<T> _listeners;

        public void AddListener(Action<T> listener) => _listeners += listener;
        public void RemoveListener(Action<T> listener) => _listeners -= listener;
        public void RemoveAllListeners() => _listeners = null;

        public void Invoke(T arg0)
        {
            _listeners?.Invoke(arg0);
        }
    }

    [Serializable]
    public class SyncEvent<T> : SyncEventLogic<T>
    {
        [SerializeField] private SyncEventListeners<T> listeners = new SyncEventListeners<T>();

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action<T> listener) => listeners.AddListener(listener);
        public void RemoveListener(Action<T> listener) => listeners.RemoveListener(listener);

        public void Invoke(T arg) => InvokePacket(new SyncEventData().AddData<T>(arg));

        protected override void InvokeLocal()
        {
            using var scope = _lastData.BeginRead();
            var value = _lastData.ReadData<T>();
            listeners.Invoke(value);
        }

        protected override void InvokeListeners(T arg) => listeners?.Invoke(arg);
        protected override void ClearListeners() => listeners.RemoveAllListeners();

        public static SyncEvent<T> operator +(SyncEvent<T> e, Action<T> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent<T> operator -(SyncEvent<T> e, Action<T> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }

    [Serializable]
    public class SyncEventListeners<T1, T2>
    {
        private event Action<T1, T2> _listeners;

        public void AddListener(Action<T1, T2> listener) => _listeners += listener;
        public void RemoveListener(Action<T1, T2> listener) => _listeners -= listener;
        public void RemoveAllListeners() => _listeners = null;

        public void Invoke(T1 arg0, T2 arg1)
        {
            _listeners?.Invoke(arg0, arg1);
        }
    }

    [Serializable]
    public class SyncEvent<T1, T2> : SyncEventLogic<(T1, T2)>
    {
        [SerializeField] private SyncEventListeners<T1, T2> listeners = new SyncEventListeners<T1, T2>();

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action<T1, T2> listener) => listeners.AddListener(listener);
        public void RemoveListener(Action<T1, T2> listener) => listeners.RemoveListener(listener);

        public void Invoke(T1 arg1, T2 arg2) => InvokePacket(new SyncEventData().AddData<T1>(arg1).AddData<T2>(arg2));

        protected override void InvokeLocal()
        {
            using var scope = _lastData.BeginRead();
            var value1 = _lastData.ReadData<T1>();
            var value2 = _lastData.ReadData<T2>();
            listeners.Invoke(value1, value2);
        }

        protected override void InvokeListeners((T1, T2) data) => listeners?.Invoke(data.Item1, data.Item2);
        protected override void ClearListeners() => listeners.RemoveAllListeners();

        public static SyncEvent<T1, T2> operator +(SyncEvent<T1, T2> e, Action<T1, T2> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent<T1, T2> operator -(SyncEvent<T1, T2> e, Action<T1, T2> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }

    [Serializable]
    public class SyncEventListeners<T1, T2, T3>
    {
        private event Action<T1, T2, T3> _listeners;

        public void AddListener(Action<T1, T2, T3> listener) => _listeners += listener;
        public void RemoveListener(Action<T1, T2, T3> listener) => _listeners -= listener;
        public void RemoveAllListeners() => _listeners = null;

        public void Invoke(T1 arg0, T2 arg1, T3 arg2)
        {
            _listeners?.Invoke(arg0, arg1, arg2);
        }
    }

    [Serializable]
    public class SyncEvent<T1, T2, T3> : SyncEventLogic<(T1, T2, T3)>
    {
        [SerializeField] private SyncEventListeners<T1, T2, T3> listeners = new SyncEventListeners<T1, T2, T3>();

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action<T1, T2, T3> listener) => listeners.AddListener(listener);
        public void RemoveListener(Action<T1, T2, T3> listener) => listeners.RemoveListener(listener);

        public void Invoke(T1 a, T2 b, T3 c) => InvokePacket(new SyncEventData().AddData<T1>(a).AddData<T2>(b).AddData<T3>(c));
        protected override void InvokeLocal()
        {
            using var scope = _lastData.BeginRead();
            var value1 = _lastData.ReadData<T1>();
            var value2 = _lastData.ReadData<T2>();
            var value3 = _lastData.ReadData<T3>();
            listeners.Invoke(value1, value2, value3);
        }

        protected override void InvokeListeners((T1, T2, T3) data) => listeners?.Invoke(data.Item1, data.Item2, data.Item3);
        protected override void ClearListeners() => listeners.RemoveAllListeners();

        public static SyncEvent<T1, T2, T3> operator +(SyncEvent<T1, T2, T3> e, Action<T1, T2, T3> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent<T1, T2, T3> operator -(SyncEvent<T1, T2, T3> e, Action<T1, T2, T3> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }

    [Serializable]
    public class SyncEventListeners<T1, T2, T3, T4>
    {
        private event Action<T1, T2, T3, T4> _listeners;

        public void AddListener(Action<T1, T2, T3, T4> listener) => _listeners += listener;
        public void RemoveListener(Action<T1, T2, T3, T4> listener) => _listeners -= listener;
        public void RemoveAllListeners() => _listeners = null;

        public void Invoke(T1 arg0, T2 arg1, T3 arg2, T4 arg3)
        {
            _listeners?.Invoke(arg0, arg1, arg2, arg3);
        }
    }

    [Serializable]
    public class SyncEvent<T1, T2, T3, T4> : SyncEventLogic<(T1, T2, T3, T4)>
    {
        [SerializeField] private SyncEventListeners<T1, T2, T3, T4> listeners = new SyncEventListeners<T1, T2, T3, T4>();

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action<T1, T2, T3, T4> listener) => listeners.AddListener(listener);
        public void RemoveListener(Action<T1, T2, T3, T4> listener) => listeners.RemoveListener(listener);

        public void Invoke(T1 a, T2 b, T3 c, T4 d) => InvokePacket(new SyncEventData().AddData<T1>(a).AddData<T2>(b).AddData<T3>(c).AddData<T4>(d));
        protected override void InvokeLocal()
        {
            using var scope = _lastData.BeginRead();
            var value1 = _lastData.ReadData<T1>();
            var value2 = _lastData.ReadData<T2>();
            var value3 = _lastData.ReadData<T3>();
            var value4 = _lastData.ReadData<T4>();
            listeners.Invoke(value1, value2, value3, value4);
        }

        protected override void InvokeListeners((T1, T2, T3, T4) data) => listeners?.Invoke(data.Item1, data.Item2, data.Item3, data.Item4);
        protected override void ClearListeners() => listeners.RemoveAllListeners();

        public static SyncEvent<T1, T2, T3, T4> operator +(SyncEvent<T1, T2, T3, T4> e, Action<T1, T2, T3, T4> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent<T1, T2, T3, T4> operator -(SyncEvent<T1, T2, T3, T4> e, Action<T1, T2, T3, T4> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }

    [Serializable]
    public class SyncEvent<T1, T2, T3, T4, T5> : SyncEventLogic<(T1, T2, T3, T4, T5)>
    {
        private event Action<T1, T2, T3, T4, T5> listeners;

        public SyncEvent(bool ownerAuth = false, bool ownerOnly = false) : base(ownerAuth, ownerOnly) { }

        public void AddListener(Action<T1, T2, T3, T4, T5> listener) => listeners += listener;
        public void RemoveListener(Action<T1, T2, T3, T4, T5> listener) => listeners -= listener;

        public void Invoke(T1 a, T2 b, T3 c, T4 d, T5 e) => InvokePacket(new SyncEventData().AddData<T1>(a).AddData<T2>(b).AddData<T3>(c).AddData<T4>(d).AddData<T5>(e));
        protected override void InvokeLocal()
        {
            using var scope = _lastData.BeginRead();
            var value1 = _lastData.ReadData<T1>();
            var value2 = _lastData.ReadData<T2>();
            var value3 = _lastData.ReadData<T3>();
            var value4 = _lastData.ReadData<T4>();
            var value5 = _lastData.ReadData<T5>();
            listeners?.Invoke(value1, value2, value3, value4, value5);
        }

        protected override void InvokeListeners((T1, T2, T3, T4, T5) data) => listeners?.Invoke(data.Item1, data.Item2, data.Item3, data.Item4, data.Item5);
        protected override void ClearListeners() => listeners = null;

        public static SyncEvent<T1, T2, T3, T4, T5> operator +(SyncEvent<T1, T2, T3, T4, T5> e, Action<T1, T2, T3, T4, T5> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.AddListener(listener);
            return e;
        }

        public static SyncEvent<T1, T2, T3, T4, T5> operator -(SyncEvent<T1, T2, T3, T4, T5> e, Action<T1, T2, T3, T4, T5> listener)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            e.RemoveListener(listener);
            return e;
        }
    }
}
