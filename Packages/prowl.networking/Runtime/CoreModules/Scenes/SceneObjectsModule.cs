using System;
using System.Collections.Generic;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public static class SceneObjectsModule
    {
        public static event Action<SceneSection> onPreSceneLoad;

        public static event Action<SceneSection> onPostSceneLoad;

        private static readonly List<NetworkIdentity> _sceneIdentities = new List<NetworkIdentity>();

        public static void GetSceneIdentities(SceneSection scene, List<NetworkIdentity> networkIdentities)
        {
            onPreSceneLoad?.Invoke(scene);

            try
            {
                foreach (var rootObject in scene.Roots)
                {
                    if (rootObject.IsNotValid()) continue;
                    if (rootObject.TryGetComponent<NetworkPoolRoot>(out _)) continue;

                    rootObject.GetComponentsInChildren(true, _sceneIdentities);

                    if (_sceneIdentities.Count == 0) continue;

                    networkIdentities.AddRange(_sceneIdentities);
                }
            }
            finally
            {
                _sceneIdentities.Clear();
            }

            onPostSceneLoad?.Invoke(scene);
        }
    }
}
