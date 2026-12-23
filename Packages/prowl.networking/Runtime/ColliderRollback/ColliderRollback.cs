using System.Linq;
using Prowl.Networking.Modules;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Collider Rollback")]
    public class ColliderRollback : NetworkEventsComponent
    {
        [Tooltip("How long to store the collider state for rollback in seconds.\n" +
                 "This should be long enough to account for ping and jitter.")]
        [SerializeField, HideInInspector]
        float _storeHistoryInSeconds = 5f;

        [SerializeField, HideInInspector]
        bool _autoAddAllChildren = true;

        [SerializeField, HideInInspector]
        Collider[] _colliders3D;


        public Collider[] colliders3D => _colliders3D;


        public float storeHistoryInSeconds => _storeHistoryInSeconds;

        private RollbackModule _moduleServer;
        private RollbackModule _moduleClient;

        public override void OnAddedToScene()
        {
            if (_autoAddAllChildren)
            {
                _colliders3D = GameObject.GetComponentsInChildren<Collider>(true, true).ToArray();
            }
        }

        public override void Subscribe(NetworkManager manager, bool asServer)
        {
            if (!manager.TryGetModule<ScenesModule>(asServer, out var scenesModule))
                return;

            scenesModule.onSceneLoaded -= SceneLoaded;

            if (!scenesModule.TryGetSceneID(GameObject.Section, out var sceneID))
            {
                scenesModule.onSceneLoaded += SceneLoaded;
                return;
            }

            if (manager.TryGetModule<ColliderRollbackFactory>(asServer, out var factory) &&
                factory.TryGetModule(sceneID, out var module))
            {
                if (asServer)
                    _moduleServer = module;
                else _moduleClient = module;
                module.Register(this);
            }
        }

        private void SceneLoaded(SceneID scene, bool asServer)
        {
            Subscribe(manager, asServer);
        }

        public override void Unsubscribe(NetworkManager manager, bool asServer)
        {
            if (manager.TryGetModule<ScenesModule>(asServer, out var scenesModule))
                scenesModule.onSceneLoaded -= SceneLoaded;

            if (_moduleServer != null)
            {
                _moduleServer.Unregister(this);
                _moduleServer = null;
            }

            if (_moduleClient != null)
            {
                _moduleClient.Unregister(this);
                _moduleClient = null;
            }
        }

        /// <summary>
        /// Registers a 3D collider for rollback.
        /// Duplicate registrations are ignored.
        /// </summary>
        /// <param name="collider">The collider to register.</param>
        /// <param name="asServer">Whether to register on the server or client.</param>
        public void RegisterCollider(Collider collider, bool asServer)
        {
            if (asServer)
                _moduleServer?.Register(collider, _storeHistoryInSeconds);
            else _moduleClient?.Register(collider, _storeHistoryInSeconds);
        }

        /// <summary>
        /// Unregisters a 3D collider from rollback.
        /// Duplicate unregistrations are ignored.
        /// </summary>
        /// <param name="collider">The collider to unregister.</param>
        /// <param name="asServer">Whether to unregister on the server or client.</param>
        public void UnregisterCollider(Collider collider, bool asServer)
        {
            if (asServer)
                _moduleServer?.Unregister(collider);
            else _moduleClient?.Unregister(collider);
        }

    }
}
