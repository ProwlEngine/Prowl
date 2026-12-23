using System.Collections.Generic;
using System.Threading.Tasks;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking
{
    public interface IAsyncPrefabProvider : IPrefabProvider
    {
        bool NeedsLoad(int prefabId);
        Task<PrefabData> LoadPrefabAsync(int prefabId);
    }


    public struct PrefabData
    {
        public PrefabID prefabId;
        public GameObject prefab;
        public PoolingConfig pooling;

    }

    public interface IPersistentPrefabProvider
    {
        IEnumerable<string> persistentIds { get; }

        bool TryGetPersistentId(int prefabId, out string persistentId);

        bool TryGetPersistentId(GameObject prefab, out string persistentId);

        bool TryGetPrefabDataByPersistentId(string persistentId, out PrefabData prefabData);
    }

    public interface IPrefabProvider
    {
        IEnumerable<PrefabData> allPrefabs { get; }

        bool TryGetPrefabData(int prefabId, out PrefabData prefabData);

        bool TryGetPrefabData(GameObject prefab, out PrefabData prefabData);

        bool TryGetPrefabData(PrefabAsset prefab, out PrefabData prefabData);

        void AddRuntimePrefab(string uniqueName, GameObject prefab, bool pooled = false, int warmup = 5);

        void Refresh();
    }

    public abstract class PrefabProviderScriptable : Asset, IPrefabProvider
    {
        protected static bool TryMatchByName(IEnumerable<PrefabData> candidates, GameObject prefab,
            out PrefabData prefabData)
        {
            prefabData = default;

            if (prefab.IsNotValid())
                return false;

            var prefabName = prefab.Name;
            int identityCount = -1;
            bool found = false;

            foreach (var data in candidates)
            {
                if (data.prefab.IsNotValid() || data.prefab.Name != prefabName)
                    continue;

                if (identityCount < 0)
                    identityCount = CountIdentities(prefab);

                if (CountIdentities(data.prefab) != identityCount)
                    continue;

                if (found)
                    return false;

                prefabData = data;
                found = true;
            }

            if (!found)
                prefabData = default;

            return found;
        }

        static int CountIdentities(GameObject prefab)
        {
            int count = 0;
            foreach (var _ in prefab.GetComponentsInChildren<NetworkIdentity>())
                count++;
            return count;
        }

        public abstract IEnumerable<PrefabData> allPrefabs { get; }

        public abstract bool TryGetPrefabData(int prefabId, out PrefabData prefabData);

        public abstract bool TryGetPrefabData(GameObject prefab, out PrefabData prefabData);

        public abstract bool TryGetPrefabData(PrefabAsset prefab, out PrefabData prefabData);

        public abstract void AddRuntimePrefab(string uniqueName, GameObject prefab, bool pooled = false, int warmup = 5);

        public abstract void Refresh();
    }
}
