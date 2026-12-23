using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Prowl.Networking.Modules;
using Prowl.Networking.Pooling;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking
{
    /// <summary>
    /// Spawns and destroys objects, going through the network when they are network prefabs. Calls to
    /// <c>GameObject.Instantiate</c> and <c>Destroy</c> in game code are routed here.
    /// </summary>
    [UsedByIL]
    public static partial class SpawnProxy
    {
        public delegate void GameObjectCreated(GameObject go, GameObject prefab);

        /// <summary>Raised when a prefab instance is created through the spawn proxy.</summary>
        public static event GameObjectCreated onGameObjectCreated;

        static partial void OnCreated(GameObject instance);

        static partial void OnDestroying(EngineObject instance);

        static GameObject Created(GameObject instance)
        {
            OnCreated(instance);
            return instance;
        }

        static GameObject GetGameObject(EngineObject obj)
        {
            return obj switch
            {
                Component component => component.GameObject,
                GameObject gameObject => gameObject,
                _ => null
            };
        }

        static GameObject OnPreInstantiate(PrefabData prefabData, InstantiateData instantiateData, bool notifyCreated = true)
        {
            var prefab = prefabData.prefab;

            if (!instantiateData.TryGetHierarchy(out var hierarchy, out var target))
                return null;

            if (!prefabData.pooling.pooled || !HierarchyPool.TryGetPrefabPrototype(prefabData.prefabId, out var prototype))
            {
                var instance = instantiateData.Instantiate(target);
                if (notifyCreated)
                    onGameObjectCreated?.Invoke(instance, prefab);
                return instance;
            }

            prototype.position = instantiateData.position;
            prototype.rotation = instantiateData.rotation;

            var result = hierarchy.CreatePrototype(prototype, null);

            if (result.IsNotValid())
            {
                Debug.LogError($"Failed to create prototype for `{prefab.Name}`.\n" +
                                    "This usually happens when the provided prefab is invalid.");
                return null;
            }

            instantiateData.ApplyToExisting(result, prefab);

            if (notifyCreated)
                onGameObjectCreated?.Invoke(result, prefab);

            return result;
        }

        static bool OnDestroy(EngineObject instance, bool destroyAsync = false, float msPerFrame = 0f)
        {
            if (Application.IsQuitting)
                return true;

            if (instance is not NetworkIdentity &&
                instance is not GameObject)
                return true;

            var go = GetGameObject(instance);

            if (go.IsNotValid())
                return true;

            if (AsyncDestroyer.IsPending(go))
                return false;

            if (go.GetComponentInChildren<NetworkIdentity>().IsNotValid())
                return true;

            var identities = ListPool<NetworkIdentity>.Instantiate();
            identities.AddRange(go.GetComponentsInChildren<NetworkIdentity>());

            for (var i = 0; i < identities.Count; i++)
                identities[i].Despawn(destroyAsync, msPerFrame);

            ListPool<NetworkIdentity>.Destroy(identities);

            bool shouldDestroy = go.GetComponent<NetworkIdentity>().IsNotValid();
            return shouldDestroy;
        }

        static readonly HashSet<string> _warnedUnresolvedPrefabs = new();

        static bool TryGetPrefabData(GameObject prefabGo, out PrefabData prefabData)
        {
            prefabData = default;

            if (prefabGo.IsNotValid())
                return false;

            var manager = NetworkManager.main;

            if (manager.IsNotValid())
                return false;

            if (manager.prefabResolver.TryGetPrefabData(prefabGo, out prefabData))
                return true;

            if (prefabGo.GetComponentInChildren<NetworkIdentity>().IsValid() &&
                _warnedUnresolvedPrefabs.Add(prefabGo.Name))
            {
                Debug.LogWarning($"Instantiating `{prefabGo.Name}` without networking: it has a NetworkIdentity but isn't a registered network prefab, so it won't be spawned.");
            }

            return false;
        }

        static bool TryGetPrefabData(PrefabAsset prefab, out PrefabData prefabData)
        {
            prefabData = default;

            if (prefab.IsNotValid())
                return false;

            var manager = NetworkManager.main;

            if (manager.IsNotValid())
                return false;

            return manager.prefabResolver.TryGetPrefabData(prefab, out prefabData);
        }

        /// <summary>Moves the object into its world's persistent section, which survives scene loads.</summary>
        public static void MoveToPersistent(GameObject target)
        {
            if (target.IsValid() && target.Scene.IsValid())
                target.MoveTo(target.Scene.Persistent);
        }

        [UsedByIL]
        public static GameObject Instantiate(PrefabAsset prefab)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
                return Created(GameObject.Instantiate(prefab));
            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab));
        }

        [UsedByIL]
        public static GameObject Instantiate(PrefabAsset prefab, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
                return Created(GameObject.Instantiate(prefab, position, rotation));
            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab, position, rotation));
        }

        [UsedByIL]
        public static GameObject Instantiate(PrefabAsset prefab, GameObject parent, bool worldPositionStays = false)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
                return Created(GameObject.Instantiate(prefab, parent, worldPositionStays));
            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab, parent, worldPositionStays));
        }

        [UsedByIL]
        public static GameObject Instantiate(PrefabAsset prefab, Scene scene)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
                return Created(GameObject.Instantiate(prefab, scene));
            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab, SectionOf(scene)));
        }

        [UsedByIL]
        public static GameObject Instantiate(PrefabAsset prefab, Scene scene, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
                return Created(GameObject.Instantiate(prefab, scene, position, rotation));
            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab, SectionOf(scene), position, rotation));
        }

        public static GameObject Instantiate(PrefabAsset prefab, SceneSection section, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(prefab, out var prefabData))
            {
                var go = GameObject.Instantiate(prefab, section.Instance, position, rotation);
                if (go.IsValid() && go.Section != section)
                    go.MoveTo(section);
                return Created(go);
            }

            return OnPreInstantiate(prefabData, new InstantiateData(prefabData.prefab, section, position, rotation));
        }

        [UsedByIL]
        public static GameObject Instantiate(GameObject original)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original));
            return OnPreInstantiate(prefabData, new InstantiateData(original));
        }

        [UsedByIL]
        public static GameObject Instantiate(GameObject original, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original, position, rotation));
            return OnPreInstantiate(prefabData, new InstantiateData(original, position, rotation));
        }

        [UsedByIL]
        public static GameObject Instantiate(GameObject original, GameObject parent, bool worldPositionStays = false)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original, parent, worldPositionStays));
            return OnPreInstantiate(prefabData, new InstantiateData(original, parent, worldPositionStays));
        }

        [UsedByIL]
        public static GameObject Instantiate(GameObject original, Scene scene)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original, scene));
            return OnPreInstantiate(prefabData, new InstantiateData(original, SectionOf(scene)));
        }

        public static GameObject InstantiateFromPool(GameObject original)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original));
            return OnPreInstantiate(prefabData, new InstantiateData(original), false);
        }

        public static GameObject InstantiateFromPool(GameObject original, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original, position, rotation));
            return OnPreInstantiate(prefabData, new InstantiateData(original, position, rotation), false);
        }

        public static GameObject InstantiateFromPool(GameObject original, GameObject parent, bool worldPositionStays = false)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return Created(GameObject.Instantiate(original, parent, worldPositionStays));
            return OnPreInstantiate(prefabData, new InstantiateData(original, parent, worldPositionStays), false);
        }

        public static GameObject InstantiateFromPool(GameObject original, SceneSection section)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return InstantiateDirectly(original, section);
            return OnPreInstantiate(prefabData, new InstantiateData(original, section), false);
        }

        public static GameObject InstantiateFromPool(GameObject original, SceneSection section, Float3 position, Quaternion rotation)
        {
            if (!TryGetPrefabData(original, out var prefabData))
                return InstantiateDirectly(original, section, position, rotation);
            return OnPreInstantiate(prefabData, new InstantiateData(original, section, position, rotation), false);
        }

        public static GameObject InstantiateDirectly(GameObject original) => Created(GameObject.Instantiate(original));

        public static GameObject InstantiateDirectly(GameObject original, Float3 position, Quaternion rotation)
            => Created(GameObject.Instantiate(original, position, rotation));

        public static GameObject InstantiateDirectly(GameObject original, GameObject parent, bool worldPositionStays = false)
            => Created(GameObject.Instantiate(original, parent, worldPositionStays));

        public static GameObject InstantiateDirectly(GameObject original, SceneSection section)
        {
            var go = GameObject.Instantiate(original, section.Instance);
            if (go.IsValid() && go.Section != section)
                go.MoveTo(section);
            return Created(go);
        }

        public static GameObject InstantiateDirectly(GameObject original, SceneSection section, Float3 position, Quaternion rotation)
        {
            var go = InstantiateDirectly(original, section);
            if (go.IsValid())
                go.Transform.SetPositionAndRotation(position, rotation);
            return go;
        }

        static SceneSection SectionOf(Scene scene) => scene.IsValid() ? scene.ActiveSection : null;

        [UsedByIL]
        public static void Destroy(EngineObject obj)
        {
            if (!OnDestroy(obj))
                return;
            OnDestroying(obj);
            obj.Destroy();
        }

        public static void DestroyDirectly(EngineObject obj)
        {
            if (obj.IsValid())
                obj.Destroy();
        }

        public const float DEFAULT_DESTROY_ASYNC_MS = 0.5f;

        public static void DestroyAsync(EngineObject obj, float msPerFrame = DEFAULT_DESTROY_ASYNC_MS)
        {
            var go = obj as GameObject;

            if (go.IsNotValid() && obj is NetworkIdentity identity)
                go = identity.GameObject;

            if (go.IsNotValid())
            {
                Destroy(obj);
                return;
            }

            if (OnDestroy(obj, true, msPerFrame))
                AsyncDestroyer.Enqueue(go, msPerFrame);
        }

        [UsedByIL]
        public static async void Destroy(EngineObject obj, float t)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(t));

                if (obj.IsValid())
                    Destroy(obj);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        [UsedByIL]
        public static void DestroyImmediate(EngineObject obj)
        {
            if (OnDestroy(obj))
                obj.Dispose();
        }

        public static void DestroyImmediateDirectly(EngineObject obj) => obj.Dispose();
    }
}
