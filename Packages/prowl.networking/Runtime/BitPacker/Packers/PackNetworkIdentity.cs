using System;
using System.Collections.Generic;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    [RegisterNetworkType(typeof(DisposableList<int>))]
    public static class PackNetworkIdentity
    {
        [UsedByIL]
        public static bool WriteNetworkIDDelta(BitPacker packer, NetworkID oldvalue, NetworkID newvalue)
        {
            bool changed = DeltaPacker<PlayerID>.Write(packer, oldvalue.scope, newvalue.scope);
            return DeltaPackInteger.WriteUInt64(packer, oldvalue.id, newvalue.id) || changed;
        }

        [UsedByIL]
        public static void ReadNetworkIDDelta(BitPacker packer, NetworkID oldvalue, ref NetworkID value)
        {
            var scope = oldvalue.scope;
            DeltaPacker<PlayerID>.Read(packer, oldvalue.scope, ref scope);
            var id = oldvalue.id;
            DeltaPackInteger.ReadUInt64(packer, oldvalue.id, ref id);
            value = new NetworkID(id, scope);
        }

        [UsedByIL]
        public static void WriteIdentityConcrete(this BitPacker packer, NetworkIdentity identity)
        {
            WriteIdentity(packer, identity);
        }

        [UsedByIL]
        public static void ReadIdentityConcrete(this BitPacker packer, ref NetworkIdentity identity)
        {
            ReadIdentity(packer, ref identity);
        }

        [UsedByIL]
        public static void WriteGameObject(this BitPacker packer, GameObject go)
        {
            Transform trs = null;
            if (go.IsValid())
                trs = go.Transform;
            WriteTransform(packer, trs);
        }

        [UsedByIL]
        public static void ReadGameObject(this BitPacker packer, ref GameObject go)
        {
            Transform trs = null;
            ReadTransform(packer, ref trs);
            go = trs.IsValid() ? trs.GameObject : null;
        }

        static NetworkIdentity GetSpawnedParent(Transform trs)
        {
            if (trs.IsNotValid())
                return null;

            if (trs.GameObject.TryGetComponent<NetworkIdentity>(out var identity) && identity.isSpawned)
                return identity;

            while (true)
            {
                if (trs.IsNotValid())
                    return null;

                if (trs.Parent.IsNotValid())
                    return null;

                var parent = trs.Parent.GameObject.GetComponentInParent<NetworkIdentity>(true, true);

                if (parent.IsNotValid())
                    return null;

                if (parent.isSpawned)
                    return parent;

                trs = parent.Transform;
            }
        }

        static Transform WalkThePath(Transform parent, DisposableList<int> inversedPath)
        {
            try
            {
                if (inversedPath.rawList == null || inversedPath.Count == 0)
                    return parent;

                int len = inversedPath.Count;
                for (var i = len - 1; i >= 0; i--)
                {
                    var siblingIndex = inversedPath[i];

                    if (parent.ChildCount <= siblingIndex)
                    {
                        Debug.LogWarning($"Parent {parent} doesn't have child with index {siblingIndex}");
                        break;
                    }

                    parent = parent.GetChild(siblingIndex);
                }

                return parent;
            }
            catch
            {
                return null;
            }
        }

        [UsedByIL]
        public static void WriteTransform(this BitPacker packer, Transform trs)
        {
            if (trs.IsNotValid())
            {
                packer.WriteBit(false);
                return;
            }

            var parent = GetSpawnedParent(trs);

            if (parent.IsNotValid() || !parent.isSpawned || !parent.id.HasValue)
            {
                var manager = NetworkManager.main;

                if (manager.IsValid() && manager.prefabResolver.TryGetPrefabData(trs.GameObject, out var data))
                {
                    packer.WriteBit(true);
                    packer.WriteBit(false);
                    packer.WriteBit(false);
                    Packer<PrefabID>.Write(packer, data.prefabId);
                    return;
                }

                if (manager.IsValid() && manager.networkAssetResolver.TryGetId(trs.GameObject, out _))
                {
                    packer.WriteBit(true);
                    packer.WriteBit(false);
                    packer.WriteBit(true);
                    packer.WriteBit(true);
                    Packer.WriteAsNetworkAsset(packer, trs.GameObject);
                    return;
                }

                if (manager.IsValid() && manager.networkAssetResolver.TryGetId(trs.GameObject, out _))
                {
                    packer.WriteBit(true);
                    packer.WriteBit(false);
                    packer.WriteBit(true);
                    packer.WriteBit(false);
                    Packer.WriteAsNetworkAsset(packer, trs.GameObject);
                    return;
                }

                // Nothing on the other side can resolve it; the reader expects a reference after the header,
                // so anything but the null encoding would shift every field written after this one.
                WarnUnresolvable(trs);
                packer.WriteBit(false);
                return;
            }

            packer.WriteBit(true);
            packer.WriteBit(true);
            using var invPath = HierarchyPool.GetInvPath(parent.Transform, trs);

            Packer<SceneID>.Write(packer, parent.sceneId);
            Packer<NetworkID>.Write(packer, parent.id.Value);
            Packer<DisposableList<int>>.Write(packer, invPath);
        }

        static readonly HashSet<int> _warnedUnresolvable = new();

        static void WarnUnresolvable(Transform trs)
        {
            if (!_warnedUnresolvable.Add(trs.GameObject.InstanceID))
                return;

            Debug.LogWarning($"'{trs.GameObject.Name}' is not under a spawned NetworkIdentity, a registered network prefab or a network asset, " +
                "so it is packed as null. Keep references to plain scene or child objects as component fields " +
                "instead of in networked or predicted data.");
        }

        [UsedByIL]
        public static void ReadTransform(this BitPacker packer, ref Transform trs)
        {
            if (!packer.ReadBit())
            {
                trs = null;
                return;
            }
            var isSpawned = packer.ReadBit();

            if (!isSpawned)
            {
                var useFallback = packer.ReadBit();
                if (useFallback)
                {
                    var isTrs = packer.ReadBit();
                    if (isTrs)
                    {
                        Packer.ReadAsNetworkAsset(packer, ref trs);
                        return;
                    }

                    GameObject g = null;
                    Packer.ReadAsNetworkAsset(packer, ref g);
                    if (g.IsValid())
                        trs = g.Transform;
                    return;
                }

                var prefabId = Packer<PrefabID>.Read(packer);
                if (NetworkManager.main.IsValid() && NetworkManager.main.prefabResolver.TryGetPrefabData(prefabId, out var prefabData))
                    trs = prefabData.prefab.Transform;
                return;
            }

            SceneID sceneId = default;
            NetworkID id = default;
            DisposableList<int> invPath = default;

            Packer<SceneID>.Read(packer, ref sceneId);
            Packer<NetworkID>.Read(packer, ref id);
            Packer<DisposableList<int>>.Read(packer, ref invPath);

            try
            {
                var networkManager = NetworkManager.main;

                if (networkManager.IsNotValid())
                {
                    trs = null;
                    return;
                }

                if (!networkManager.TryGetModule<HierarchyFactory>(networkManager.isServer, out var module) ||
                    !module.TryGetIdentity(sceneId, id, out var result))
                {
                    trs = null;
                    return;
                }

                var root = result.Transform;
                trs = WalkThePath(root, invPath);
            }
            finally
            {
                invPath.Dispose();
            }
        }

        [UsedByIL]
        public static void RegisterIdentity<T>() where T : NetworkIdentity
        {
            Packer<T>.RegisterWriter(WriteIdentity);
            Packer<T>.RegisterReader(ReadIdentity);
        }

        [UsedByIL]
        public static void WriteIdentity<T>(this BitPacker packer, T value) where T : NetworkIdentity
        {
            if (value.IsNotValid() || !value.id.HasValue)
            {
                packer.WriteBit(false);
                return;
            }

            packer.WriteBit(true);
            Packer<NetworkID>.Write(packer, value.id.Value);
            Packer<SceneID>.Write(packer, value.sceneId);
        }

        [UsedByIL]
        public static void ReadIdentity<T>(this BitPacker packer, ref T value) where T : NetworkIdentity
        {
            if (!packer.ReadBit())
            {
                value = null;
                return;
            }

            NetworkID id = default;
            SceneID sceneId = default;

            Packer<NetworkID>.Read(packer, ref id);
            Packer<SceneID>.Read(packer, ref sceneId);

            var networkManager = NetworkManager.main;

            if (networkManager.IsNotValid())
            {
                value = null;
                return;
            }

            if (!networkManager.TryGetModule<HierarchyFactory>(networkManager.isServer, out var module) ||
                !module.TryGetIdentity(sceneId, id, out var result) || result is not T identity)
            {
                value = null;
                return;
            }

            value = identity;
        }
    }
}
