using System;
using Prowl.Networking.Modules;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking
{
    internal enum InstantiateType
    {
        Default,
        Parent,
        PositionRotation,
        Section,
        PositionRotationSection
    }

    internal readonly struct InstantiateData
    {
        public readonly InstantiateType type;
        public readonly GameObject original;
        public readonly Float3 position;
        public readonly Quaternion rotation;
        public readonly GameObject parent;
        public readonly SceneSection section;
        public readonly bool worldPositionStays;

        public InstantiateData(GameObject original) : this()
        {
            type = InstantiateType.Default;
            this.original = original;
            rotation = Quaternion.Identity;
        }

        public InstantiateData(GameObject original, GameObject parent, bool worldPositionStays) : this()
        {
            type = InstantiateType.Parent;
            this.original = original;
            rotation = Quaternion.Identity;
            this.parent = parent;
            this.worldPositionStays = worldPositionStays;
        }

        public InstantiateData(GameObject original, Float3 position, Quaternion rotation) : this()
        {
            type = InstantiateType.PositionRotation;
            this.original = original;
            this.position = position;
            this.rotation = rotation;
        }

        public InstantiateData(GameObject original, SceneSection section) : this()
        {
            type = InstantiateType.Section;
            this.original = original;
            rotation = Quaternion.Identity;
            this.section = section;
        }

        public InstantiateData(GameObject original, SceneSection section, Float3 position, Quaternion rotation) : this()
        {
            type = InstantiateType.PositionRotationSection;
            this.original = original;
            this.position = position;
            this.rotation = rotation;
            this.section = section;
        }

        public bool TryGetHierarchy(out Hierarchy result, out SceneSection target)
        {
            target = null;
            var manager = NetworkManager.main;

            if (manager.IsNotValid())
            {
                Debug.LogError($"Can't spawn object because there's no NetworkManager.\n" +
                                    "You can bypass spawning via `SpawnProxy.InstantiateDirectly`.");
                result = default;
                return false;
            }

            bool isServer = manager.isServer;

            if (!manager.TryGetModule<HierarchyFactory>(isServer, out var factory))
            {
                Debug.LogError($"Can't spawn object because NetworkManager doesn't contain a `HierarchyFactory`.\n" +
                                    "Modules are only registered once the NetworkManager is started.\n" +
                                    "You can bypass spawning via `SpawnProxy.InstantiateDirectly`.");
                result = default;
                return false;
            }

            if (!manager.TryGetModule<ScenesModule>(isServer, out var scenes))
            {
                Debug.LogError($"Can't spawn object because NetworkManager doesn't contain a `ScenesModule`.\n" +
                                    "Modules are only registered once the NetworkManager is started.\n" +
                                    "You can bypass spawning via `SpawnProxy.InstantiateDirectly`.");
                result = default;
                return false;
            }

            target = section;

            if (target == null)
                target = parent.IsValid() ? parent.Section : (manager.Scene.IsValid() ? manager.Scene.ActiveSection : null);

            if (target == null || !scenes.TryGetSceneID(target, out var sceneID))
            {
                Debug.LogError($"Can't spawn object in scene `{target?.Name}` because it's not being tracked by the network manager.\n" +
                                    $"Only the default scene or scenes loaded through the `sceneModule` are tracked.\n" +
                                    "You can bypass spawning via `SpawnProxy.InstantiateDirectly`.");
                result = default;
                return false;
            }

            return factory.TryGetHierarchy(sceneID, out result);
        }

        /// <summary>Makes the instance, in <paramref name="target"/> unless a parent places it.</summary>
        public GameObject Instantiate(SceneSection target)
        {
            return type switch
            {
                InstantiateType.Default => SpawnProxy.InstantiateDirectly(original, target),
                InstantiateType.Parent when parent.IsNotValid() => SpawnProxy.InstantiateDirectly(original, target),
                InstantiateType.Parent => SpawnProxy.InstantiateDirectly(original, parent, worldPositionStays),
                InstantiateType.PositionRotation => SpawnProxy.InstantiateDirectly(original, target, position, rotation),
                InstantiateType.Section => SpawnProxy.InstantiateDirectly(original, section),
                InstantiateType.PositionRotationSection => SpawnProxy.InstantiateDirectly(original, section, position, rotation),
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        public void ApplyToExisting(GameObject go, GameObject prefab)
        {
            var trs = go.Transform;
            switch (type)
            {
                case InstantiateType.PositionRotationSection:
                case InstantiateType.PositionRotation:
                    trs.SetPositionAndRotation(position, rotation);
                    break;
                case InstantiateType.Parent:
                    if (worldPositionStays)
                    {
                        trs.SetParent(parent.IsValid() ? parent.Transform : null, true);
                        trs.SetPositionAndRotation(prefab.Transform.Position, prefab.Transform.Rotation);
                    }
                    else
                    {
                        trs.SetParent(parent.IsValid() ? parent.Transform : null, false);
                        trs.SetLocalPositionAndRotation(prefab.Transform.LocalPosition, prefab.Transform.LocalRotation);
                    }
                    break;
                case InstantiateType.Default:
                case InstantiateType.Section:
                    trs.SetPositionAndRotation(prefab.Transform.Position, prefab.Transform.Rotation);
                    break;
                default: throw new ArgumentOutOfRangeException();
            }
        }
    }
}
