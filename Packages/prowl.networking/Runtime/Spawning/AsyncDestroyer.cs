using System.Collections.Generic;
using System.Diagnostics;
using Prowl.Networking.Modules;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    internal static class AsyncDestroyer
    {
        const int MAX_PENDING = 64;


        struct Entry
        {
            public GameObject gameObject;
            public float msPerFrame;
            public int frame;
        }

        static readonly List<Entry> _pending = new List<Entry>();
        static bool _subscribed;

        internal static int pendingCount => _pending.Count;

        internal static void Reset()
        {
            _pending.Clear();
            _subscribed = false;
        }

        internal static bool IsPending(GameObject go)
        {
            for (var i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].gameObject == go)
                    return true;
            }

            return false;
        }

        internal static void Enqueue(GameObject go, float msPerFrame)
        {
            if (go.IsNotValid())
                return;

            var trs = go.Transform;

            for (var i = 0; i < _pending.Count; i++)
            {
                var pending = _pending[i].gameObject;
                if (pending.IsValid() && trs.IsChildOf(pending.Transform))
                    return;
            }

            if (_pending.Count >= MAX_PENDING)
            {
                    SpawnProxy.DestroyDirectly(go);
                return;
            }

            if (!Application.IsPlaying || Application.IsQuitting ||
                !TryPrepare(go))
            {
                SpawnProxy.DestroyDirectly(go);
                return;
            }

                _pending.Add(new Entry
                {
                    gameObject = go,
                    msPerFrame = msPerFrame,
                    frame = (int)Time.FrameCount
                });

            if (_subscribed)
                return;

            _subscribed = true;
            NetworkLoop.onAfterUpdate += Tick;
        }

        static bool TryPrepare(GameObject go)
        {
            var identities = ListPool<NetworkIdentity>.Instantiate();
                go.GetComponentsInChildren(true, identities);

            for (var i = 0; i < identities.Count; i++)
            {
                if (identities[i].isSpawned)
                {
                    ListPool<NetworkIdentity>.Destroy(identities);
                    return false;
                }
            }

            var trs = go.Transform;

            {
                if (go.Enabled)
                    go.Enabled = false;
            }

            {
                if (trs.Parent.IsValid())
                    trs.SetParent(null, false);
            }

            if (go.Enabled || trs.Parent.IsValid())
            {
                ListPool<NetworkIdentity>.Destroy(identities);
                return false;
            }

            for (var i = 0; i < identities.Count; i++)
                identities[i].PrepareForAsyncDestroy();

            ListPool<NetworkIdentity>.Destroy(identities);

            if (!go.TryGetComponent<NetworkPoolRoot>(out _))
                go.AddComponent<NetworkPoolRoot>();

            return true;
        }

        static void Tick()
        {
            if (Application.IsQuitting)
            {
                _pending.Clear();
                Unsubscribe();
                return;
            }

            long start = Stopwatch.GetTimestamp();
            int frame = (int)Time.FrameCount;

            while (_pending.Count > 0)
            {
                var entry = _pending[0];

                if (entry.gameObject.IsNotValid())
                {
                    _pending.RemoveAt(0);
                    continue;
                }

                if (entry.frame >= frame)
                    break;

                long budget = (long)(entry.msPerFrame * 0.001 * Stopwatch.Frequency);

                if (!DestroySlice(entry.gameObject, start, budget))
                    break;

                    _pending.RemoveAt(0);

                if (Stopwatch.GetTimestamp() - start >= budget)
                    break;
            }

            if (_pending.Count == 0)
                Unsubscribe();
        }

        static void Unsubscribe()
        {
            if (!_subscribed)
                return;

            _subscribed = false;
            NetworkLoop.onAfterUpdate -= Tick;
        }

        static bool DestroySlice(GameObject root, long start, long budget)
        {
            var rootTrs = root.Transform;

            do
            {
                var current = rootTrs;
                int childCount = current.ChildCount;

                while (childCount > 0)
                {
                    current = current.GetChild(childCount - 1);
                    childCount = current.ChildCount;
                }

                bool isRoot = ReferenceEquals(current, rootTrs);
                var target = current.GameObject;
                SpawnProxy.DestroyImmediateDirectly(target);

                if (target.IsValid())
                {
                    SpawnProxy.DestroyDirectly(root);
                    return true;
                }

                if (isRoot)
                    return true;
            }
            while (Stopwatch.GetTimestamp() - start < budget);

            return false;
        }
    }
}
