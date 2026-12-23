using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    [AddComponentMenu("")]
    internal sealed class NetworkPoolRoot : Component
    {
    }

    public static class NetworkPoolManager
    {
        internal static void ClearPools()
        {
            foreach (var pool in _pools.Values)
                pool.Dispose();

            foreach (var pool in _scenePools.Values)
                pool.Dispose();

            _pools.Clear();
            _scenePools.Clear();
            HierarchyPool.ClearPrototypes();
        }

        private static readonly Dictionary<IPrefabProvider, HierarchyPool> _pools = new();
        private static readonly Dictionary<SceneID, HierarchyPool> _scenePools = new();

        public static bool TryGetScenePool(SceneID scene, out HierarchyPool pool)
        {
            return _scenePools.TryGetValue(scene, out pool);
        }

        public static HierarchyPool GetScenePool(SceneSection section, SceneID scene, NetworkManager manager)
        {
            if (_scenePools.TryGetValue(scene, out var pool))
                return pool;

            var poolParent = section.Instance.Create(section, $"NetworkPool-{scene.ToString()}");
#if NETWORKING_DEBUG_POOLING
            poolParent.HideFlags = HideFlags.DontSave;
#else
            poolParent.HideFlags = HideFlags.HideAndDontSave;
#endif
            poolParent.AddComponent<NetworkPoolRoot>();

            pool = new HierarchyPool(poolParent.Transform, manager.prefabResolver);
            _scenePools.Add(scene, pool);
            return pool;
        }

        public static HierarchyPool GetPool(NetworkManager manager)
        {
            var prefabs = manager.prefabProvider;

            if (prefabs == null)
                return null;

            if (_pools.TryGetValue(prefabs, out var pool))
                return pool;

            var poolParent = manager.Scene.Create(manager.Scene.Persistent, $"NetworkPool-{_pools.Count}");
#if NETWORKING_DEBUG_POOLING
            poolParent.HideFlags = HideFlags.DontSave;
#else
            poolParent.HideFlags = HideFlags.HideAndDontSave;
#endif
            poolParent.AddComponent<NetworkPoolRoot>();
            pool = new HierarchyPool(poolParent.Transform, manager.prefabResolver);
            _pools.Add(prefabs, pool);
            pool.Warmup();
            return pool;
        }

        public static void RemovePool(IPrefabProvider prefabs)
        {
            if (_pools.Remove(prefabs, out var pool))
                pool.Dispose();
        }

        public static void RemovePool(SceneID scene)
        {
            if (_scenePools.Remove(scene, out var pool))
                pool.Dispose();

            HierarchyPool.EvictPrototypes(scene);
        }
    }
}
