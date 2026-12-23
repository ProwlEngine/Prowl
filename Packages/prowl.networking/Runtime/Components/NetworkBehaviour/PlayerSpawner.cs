using System.Collections.Generic;
using Prowl.Networking.Modules;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public struct SpawnPoint
    {
        public Float3 position;
        public Quaternion rotation;
    }

    public interface IProvideSpawnPoints
    {
        public SpawnPoint NextSpawnPoint(PlayerID player, SceneID scene);
    }

    public interface IProvidePrefabInstantiated
    {
        public void OnPrefabInstantiated(GameObject prefabInstance, PlayerID player, SceneID scene);
    }

    [AddComponentMenu("Networking/Player Spawner")]
    public class PlayerSpawner : NetworkEventsComponent
    {
        [SerializeField] private PrefabAsset _playerPrefab;
        [Tooltip("Even if rules are to not despawn on disconnect, this will ignore that and always spawn a player.")]
        [SerializeField] private bool _ignoreNetworkRules;

        [SerializeField] private List<Transform> spawnPoints = new List<Transform>();
        public IReadOnlyList<Transform> SpawnPoints => spawnPoints;
        private int _currentSpawnPoint;

        private IProvideSpawnPoints _spawnPointProvider;
        private IProvidePrefabInstantiated _prefabInstantiatedProvider;

        /// <summary>
        /// Sets a provider that will be used to provide spawn points for players.
        /// Spawn points lists will be ignored.
        /// </summary>
        public void SetRespawnPointProvider(IProvideSpawnPoints provider)
        {
            _spawnPointProvider = provider;
        }

        /// <summary>
        /// Resets the spawn point provider.
        /// Uses the spawn points list instead.
        /// </summary>
        public void ResetSpawnPointProvider()
        {
            _spawnPointProvider = null;
        }

        /// <summary>
        /// Sets a provider that will be used to notify when a player prefab has been instantiated.
        /// </summary>
        public void SetPrefabInstantiatedProvider(IProvidePrefabInstantiated provider)
        {
            _prefabInstantiatedProvider = provider;
        }

        /// <summary>
        /// Resets the prefab instantiated provider.
        /// </summary>
        public void ResetPrefabInstantiatedProvider()
        {
            _prefabInstantiatedProvider = null;
        }

        public override void OnAddedToScene()
        {
            CleanupSpawnPoints();
        }

        private void CleanupSpawnPoints()
        {
            bool hadNullEntry = false;
            for (int i = 0; i < spawnPoints.Count; i++)
            {
                if (spawnPoints[i].IsNotValid())
                {
                    hadNullEntry = true;
                    spawnPoints.RemoveAt(i);
                    i--;
                }
            }

            if (hadNullEntry)
                Debug.LogWarning($"Some spawn points were invalid and have been cleaned up.");
        }

        public override void Subscribe(NetworkManager manager, bool asServer)
        {
            if (asServer && manager.TryGetModule(out ScenePlayersModule scenePlayersModule, true))
            {
                scenePlayersModule.onPlayerLoadedScene += OnPlayerLoadedScene;

                if (!manager.TryGetModule(out ScenesModule scenes, true))
                    return;

                if (!scenes.TryGetSceneID(GameObject.Section, out var sceneID))
                    return;

                if (scenePlayersModule.TryGetPlayersInScene(sceneID, out var players))
                {
                    foreach (var player in players)
                        OnPlayerLoadedScene(player, sceneID, true);
                }
            }
        }

        public override void Unsubscribe(NetworkManager manager, bool asServer)
        {
            if (asServer && manager.TryGetModule(out ScenePlayersModule scenePlayersModule, true))
                scenePlayersModule.onPlayerLoadedScene -= OnPlayerLoadedScene;
        }

        protected override void OnDispose()
        {
            if (NetworkManager.main.IsValid() &&
                NetworkManager.main.TryGetModule(out ScenePlayersModule scenePlayersModule, true))
                scenePlayersModule.onPlayerLoadedScene -= OnPlayerLoadedScene;
            base.OnDispose();
        }

        private void OnPlayerLoadedScene(PlayerID player, SceneID scene, bool asServer)
        {
            var main = NetworkManager.main;

            if (main.IsNotValid() || !main.TryGetModule(out ScenesModule scenes, true))
                return;

            var section = GameObject.Section;

            if (!scenes.TryGetSceneID(section, out var sceneID))
                return;

            if (sceneID != scene)
                return;

            if (!asServer)
                return;

            bool isDestroyOnDisconnectEnabled = main.networkRules.ShouldDespawnOnOwnerDisconnect();
            if (!_ignoreNetworkRules && !isDestroyOnDisconnectEnabled && PlayerOwnsPlayerPrefab(main, player))
                return;

            GameObject newPlayer;
            NetworkIdentity identity;

            CleanupSpawnPoints();

            if (_spawnPointProvider != null)
            {
                var point = _spawnPointProvider.NextSpawnPoint(player, scene);
                newPlayer = SpawnPlayer(point.position, point.rotation, section, out identity);
            }
            else if (spawnPoints.Count > 0)
            {
                var spawnPoint = spawnPoints[_currentSpawnPoint];
                _currentSpawnPoint = (_currentSpawnPoint + 1) % spawnPoints.Count;
                newPlayer = SpawnPlayer(spawnPoint.Position, spawnPoint.Rotation, section, out identity);
            }
            else
            {
                newPlayer = SpawnPlayer(Float3.Zero, Quaternion.Identity, section, out identity);
            }

            if (newPlayer.IsNotValid())
                return;

            _prefabInstantiatedProvider?.OnPrefabInstantiated(newPlayer, player, scene);

            if (identity.IsValid())
                identity.GiveOwnership(player);
        }

        private bool PlayerOwnsPlayerPrefab(NetworkManager main, PlayerID player)
        {
            if (!main.TryGetModule(out GlobalOwnershipModule ownership, true))
                return false;

            if (main.prefabProvider == null || !main.prefabProvider.TryGetPrefabData(_playerPrefab, out var prefabData))
                return false;

            foreach (var owned in ownership.EnumerateAllPlayerOwnedIds(player))
            {
                if (owned.IsValid() && owned.scopedPrefabId == prefabData.prefabId)
                    return true;
            }

            return false;
        }

        private GameObject SpawnPlayer(Float3 position, Quaternion rotation, SceneSection section,
            out NetworkIdentity identity)
        {
            identity = null;

            var newPlayer = SpawnProxy.Instantiate(_playerPrefab, section, position, rotation);

            if (newPlayer.IsNotValid())
                return null;

            if (!newPlayer.TryGetComponent(out identity))
                return newPlayer;

            var nm = manager.IsValid() ? manager : NetworkManager.main;

            if (nm.IsValid() && !identity.IsSpawned(nm.isServer))
                nm.Spawn(newPlayer);

            return newPlayer;
        }
    }
}
