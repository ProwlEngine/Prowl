using System;
using System.Collections.Generic;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public struct SpawnPacket : IDisposable
    {
        public SceneID sceneId;
        public SpawnID packetIdx;
        public bool bypassPool;
        public bool isAsync;
        public GameObjectPrototype prototype;
        public BitData customData;

        [DontPack]
        internal List<NetworkIdentity> localcache;

        // The prototype belongs to the hierarchy's per-flush prototype cache, which outlives this
        // packet's send; it is shared by every observer's packet and must not be disposed here.
        [DontPack]
        internal bool borrowedPrototype;

        /// <summary>
        /// Checks if the prefab is a raw prefab, meaning it is not a mix between multiple prefabs or scene objects.
        /// And if it is, retrieves the prefab from the NetworkManager's prefab provider.
        /// </summary>
        /// <param name="manager">The NetworkManager containing the prefab provider.</param>
        /// <param name="prefab">The GameObject prefab if found.</param>
        /// <returns>True if the prefab is a raw prefab, false otherwise.</returns>
        public bool TryGetRawPrefab(NetworkManager manager, out GameObject prefab)
        {
            prefab = null;

            if (manager.IsNotValid() || prototype.framework.Count == 0)
            {
                Debug.LogError("NetworkManager is null or prototype framework is empty.");
                return false;
            }

            var rootPrefabId = prototype.framework[0].pid.prefabId;

            if (!manager.prefabResolver.TryGetPrefabData(rootPrefabId, out var prefabData))
            {
                Debug.LogError($"Prefab with ID {rootPrefabId} not found in prefab provider.");
                return false;
            }

            if (!HierarchyPool.TryGetOrCreatePrefabPrototype(prefabData, out var prefabProto))
            {
                Debug.LogError($"Prefab `{prefabData.prefab.Name}` is not a valid prefab prototype.");
                return false;
            }

            if (prototype.framework.Count != prefabProto.framework.Count)
            {
                Debug.LogError($"Prefab prototype framework count mismatch: {prototype.framework.Count} vs {prefabProto.framework.Count}");
                return false;
            }

            for (int i = 0; i < prototype.framework.Count; i++)
            {
                var pieceA = prototype.framework[i];
                var pieceB = prefabProto.framework[i];

                if (!pieceA.AreEqual(pieceB))
                {
                    Debug.LogError($"Prefab prototype framework piece mismatch at index {i}: {pieceA} vs {pieceB}");
                    return false;
                }
            }

            prefab = prefabData.prefab;
            return true;
        }

        public override string ToString()
        {
            return $"SpawnPacket: {{ sceneId: {sceneId}, packetIdx: {packetIdx}, prototype: {prototype} }}";
        }

        public void Dispose()
        {
            if (customData.packer is { isWrapper: false })
                customData.Dispose();
            if (!borrowedPrototype)
                prototype.Dispose();
            if (localcache != null)
            {
                ListPool<NetworkIdentity>.Destroy(localcache);
                localcache = null;
            }
        }
    }
}
