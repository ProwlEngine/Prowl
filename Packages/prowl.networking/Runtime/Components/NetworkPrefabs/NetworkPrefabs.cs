using System;
using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Echo;
using Prowl.Vector;
namespace Prowl.Networking
{
    [CreateAssetMenu("Networking")]
    public class NetworkPrefabs : PrefabProviderScriptable, IPersistentPrefabProvider
    {
        public bool autoGenerate = true;
        public bool networkOnly = true;
        public bool poolByDefault;
        [Tooltip("Asset folder to collect prefabs from.")]
        public string folder;
        [Tooltip("When no folder is set, search all of Assets/ instead of doing nothing.")]
        public bool searchAllIfNoFolder = true;
        [Tooltip("Will also get prefabs from these nested prefabs. This is to allow further organization")]
        public List<NetworkPrefabs> linkedNetworkPrefabs = new();
        public List<UserPrefabData> prefabs = new List<UserPrefabData>();

        [Serializable]
        public struct UserPrefabData
        {
            public string guid;
            public PrefabAsset prefab;
            public PoolingConfig pooling;

            [SerializeIgnore] internal GameObject runtimePrefab;
        }

        public override IEnumerable<PrefabData> allPrefabs
        {
            get
            {
                EnsureLookup();
                return prefabLookup.Values;
            }
        }

        public IEnumerable<string> persistentIds
        {
            get
            {
                EnsureLookup();
                return persistentIdToPrefabData.Keys;
            }
        }

        public int count
        {
            get
            {
                EnsureLookup();
                return prefabLookup.Count;
            }
        }

        private bool _lookupBuilt;

        private readonly Dictionary<int, PrefabData> prefabLookup = new();
        private readonly Dictionary<GameObject, PrefabData> prefabToData = new();
        private readonly Dictionary<Guid, PrefabData> assetToData = new();
        private readonly Dictionary<Guid, GameObject> _templates = new();
        private readonly Dictionary<string, PrefabData> persistentIdToPrefabData = new();
        private readonly Dictionary<int, string> prefabIdToPersistentId = new();
        private readonly Dictionary<GameObject, string> prefabToPersistentId = new();

        void EnsureLookup()
        {
            if (!_lookupBuilt)
                RegeneratePrefabLookup();
        }

        public override bool TryGetPrefabData(int prefabId, out PrefabData prefabData)
        {
            EnsureLookup();
            return this.prefabLookup.TryGetValue(prefabId, out prefabData);
        }

        public override bool TryGetPrefabData(GameObject prefab, out PrefabData prefabData)
        {
            EnsureLookup();

            if (prefab.IsValid())
                return prefabToData.TryGetValue(prefab, out prefabData);

            prefabData = default;
            return false;
        }

        public override bool TryGetPrefabData(PrefabAsset prefab, out PrefabData prefabData)
        {
            EnsureLookup();

            if (prefab.IsValid())
                return assetToData.TryGetValue(prefab.AssetID, out prefabData);

            prefabData = default;
            return false;
        }

        public bool TryGetPersistentId(int prefabId, out string persistentId)
        {
            EnsureLookup();
            return prefabIdToPersistentId.TryGetValue(prefabId, out persistentId);
        }

        public bool TryGetPersistentId(GameObject prefab, out string persistentId)
        {
            EnsureLookup();

            if (prefab.IsValid() && prefabToPersistentId.TryGetValue(prefab, out persistentId))
                return true;

            if (TryGetPrefabData(prefab, out var prefabData))
                return TryGetPersistentId((int)prefabData.prefabId, out persistentId);

            persistentId = null;
            return false;
        }

        public bool TryGetPrefabDataByPersistentId(string persistentId, out PrefabData prefabData)
        {
            EnsureLookup();

            if (!string.IsNullOrEmpty(persistentId) &&
                persistentIdToPrefabData.TryGetValue(persistentId, out prefabData))
                return true;

            prefabData = default;
            return false;
        }

        public bool TryGetPrefabByPersistentId(string persistentId, out GameObject prefab)
        {
            if (TryGetPrefabDataByPersistentId(persistentId, out var prefabData))
            {
                prefab = prefabData.prefab;
                return prefab.IsValid();
            }

            prefab = null;
            return false;
        }

        public override void AddRuntimePrefab(string uniqueName, GameObject prefab, bool pooled = false, int warmup = 5)
        {
            prefabs.Add(new UserPrefabData
            {
                guid = uniqueName,
                pooling = new PoolingConfig { pooled = pooled, warmupCount = warmup },
                runtimePrefab = prefab
            });

            Refresh();
        }

        public override void Refresh()
        {
            RegeneratePrefabLookup();
        }

        GameObject GetTemplate(UserPrefabData ud)
        {
            if (ud.runtimePrefab.IsValid())
                return ud.runtimePrefab;

            if (ud.prefab.IsNotValid())
                return null;

            if (_templates.TryGetValue(ud.prefab.AssetID, out var template) && template.IsValid())
                return template;

            template = GameObject.InstantiateDetached(ud.prefab);
            _templates[ud.prefab.AssetID] = template;
            return template;
        }

        private void RegeneratePrefabLookup()
        {
            _lookupBuilt = true;
            prefabLookup.Clear();
            prefabToData.Clear();
            assetToData.Clear();
            persistentIdToPrefabData.Clear();
            prefabIdToPersistentId.Clear();
            prefabToPersistentId.Clear();

            var visited = new HashSet<NetworkPrefabs>();
            var seenGuid = new HashSet<string>();
            var seenGO = new HashSet<GameObject>();
            var buffer = new List<(UserPrefabData data, GameObject template)>();

            Collect(this);

            for (int i = 0; i < buffer.Count; i++)
            {
                var (ud, template) = buffer[i];
                var data = new PrefabData
                {
                    prefabId = i,
                    prefab = template,
                    pooling = ud.pooling
                };

                prefabLookup.Add(i, data);

                prefabToData.TryAdd(template, data);

                if (ud.prefab.IsValid())
                    assetToData.TryAdd(ud.prefab.AssetID, data);

                RegisterPersistentId(ud.guid, data);
            }

            return;

            void Collect(NetworkPrefabs np)
            {
                if (np.IsNotValid() || !visited.Add(np)) return;

                var list = np.prefabs;
                for (int i = 0; i < list.Count; i++)
                {
                    var ud = list[i];
                    var template = np.GetTemplate(ud);
                    if (template.IsNotValid()) continue;

                    var hasGuid = !string.IsNullOrEmpty(ud.guid);
                    if (hasGuid)
                    {
                        if (!seenGuid.Add(ud.guid)) continue;
                    }
                    else
                    {
                        if (!seenGO.Add(template)) continue;
                    }

                    buffer.Add((ud, template));
                }

                var links = np.linkedNetworkPrefabs;
                if (links == null) return;
                for (int i = 0; i < links.Count; i++)
                {
                    var link = links[i];
                    if (link.IsValid()) Collect(link);
                }
            }
        }

        private void RegisterPersistentId(string persistentId, PrefabData prefabData)
        {
            if (string.IsNullOrEmpty(persistentId))
                return;

            persistentIdToPrefabData.TryAdd(persistentId, prefabData);
            prefabIdToPersistentId[(int)prefabData.prefabId] = persistentId;

            if (prefabData.prefab.IsValid())
                prefabToPersistentId[prefabData.prefab] = persistentId;
        }


        /// <summary>Fills <see cref="prefabs"/> from the project's prefabs. The editor sets it; builds have none.</summary>
        public static Action<NetworkPrefabs> generator;

        /// <summary>
        /// Editor only method to generate network prefabs from a specified folder.
        /// </summary>
        public void Generate()
        {
            if (generator == null)
                return;

            generator(this);
            Refresh();
        }

    }
}
