using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public partial class NetworkIdentity
    {
        [SerializeField, HideInInspector] private NetworkRules _networkRules;
        [SerializeField, HideInInspector] private NetworkVisibilityRuleSet _visitiblityRules;

        private readonly HashSet<PlayerID> _whitelist = new HashSet<PlayerID>();

        private readonly HashSet<PlayerID> _whiteBlackDirtyPlayers = new HashSet<PlayerID>();

        private readonly HashSet<PlayerID> _blacklist = new HashSet<PlayerID>();

        /// <summary>
        /// Whitelist of players that can interact with this identity.
        /// This doesn't block visibility for others but rather enforces visibility for these players.
        /// </summary>
        public IReadOnlySet<PlayerID> whitelist => _whitelist;

        /// <summary>
        /// Blacklist of players that can't interact with this identity.
        /// </summary>
        public IReadOnlySet<PlayerID> blacklist => _blacklist;


        private bool _whiteBlackDirty;

        public bool WhitelistPlayer(PlayerID player)
        {
            if (!isServer)
            {
                Debug.LogError($"Tried to whitelist player `{player}` on `{this}` but only the server can modify the whitelist.");
                return false;
            }

            if (_whitelist.Add(player))
            {
                SetVisibilityDirty(player);
                return true;
            }
            return false;
        }

        private void SetVisibilityDirty(PlayerID player)
        {
            if (!_whiteBlackDirty)
            {
                RegisterTickEvent(true);
                _whiteBlackDirty = true;
            }

            _whiteBlackDirtyPlayers.Add(player);
        }

        public bool BlacklistPlayer(PlayerID player)
        {
            if (!isServer)
            {
                Debug.LogError($"Tried to blacklist player `{player}` on `{this}` but only the server can modify the blacklist.");
                return false;
            }

            if (_blacklist.Add(player))
            {
                SetVisibilityDirty(player);
                return true;
            }
            return false;
        }

        public bool RemoveWhitelistPlayer(PlayerID player)
        {
            if (!isServer)
            {
                Debug.LogError($"Tried to remove player `{player}` from whitelist on `{this}` but only the server can modify the whitelist.");
                return false;
            }

            if (_whitelist.Remove(player))
            {
                SetVisibilityDirty(player);
                return true;
            }
            return false;
        }

        public bool RemoveBlacklistPlayer(PlayerID player)
        {
            if (!isServer)
            {
                Debug.LogError($"Tried to remove player `{player}` from blacklist on `{this}` but only the server can modify the blacklist.");
                return false;
            }

            if (_blacklist.Remove(player))
            {
                SetVisibilityDirty(player);
                return true;
            }
            return false;
        }

        public NetworkRules networkRules =>
            _networkRules.IsValid() ? _networkRules : networkManager.IsValid() ? networkManager.networkRules : null;

        /// <summary>
        /// Override the per-identity <see cref="NetworkRules"/> that this identity uses, taking
        /// precedence over the <see cref="NetworkManager"/>'s default rules. Pass <c>null</c> to
        /// fall back to the manager's rules. Set this before spawn for predictable behavior;
        /// runtime changes only affect rule queries made after the call.
        /// </summary>
        public void SetNetworkRules(NetworkRules rules)
        {
            _networkRules = rules;
        }

        /// <summary>
        /// Override the per-identity visibility ruleset, taking precedence over the
        /// <see cref="NetworkManager"/>'s default visibility rules. Pass <c>null</c> to fall back.
        /// </summary>
        public void SetVisibilityRules(NetworkVisibilityRuleSet rules)
        {
            if (rules.IsValid() && !rules.isInitialized && networkManager.IsValid())
            {
                rules = ObjectCopy.Clone(rules);
                rules.Setup(networkManager);
            }

            _visitiblityRules = rules;
        }

        public NetworkVisibilityRuleSet visibilityRules => _visitiblityRules.IsValid() ? _visitiblityRules :
            networkManager.IsValid() ? networkManager.visibilityRules : null;

        public NetworkVisibilityRuleSet GetOverrideOrDefault(NetworkVisibilityRuleSet defaultValue)
        {
            return _visitiblityRules.IsValid() ? _visitiblityRules : defaultValue;
        }

        public bool HasDespawnAuthority(PlayerID player, bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && networkRules.HasDespawnAuthority(this, player, asServer);
        }

        public bool HasSpawnAuthority(NetworkManager manager, bool asServer)
        {
            var rules = _networkRules.IsValid() ? _networkRules : manager.networkRules;
            return rules.IsValid() && rules.HasSpawnAuthority(manager, asServer);
        }

        public bool ShouldDespawnOnOwnerDisconnect()
        {
            var rules = networkRules;
            return rules.IsValid() && rules.ShouldDespawnOnOwnerDisconnect();
        }

        private NetworkRules GetNetworkRules(NetworkManager manager)
        {
            return _networkRules.IsValid() ? _networkRules : manager.networkRules;
        }

        public bool ShouldClientGiveOwnershipOnSpawn(NetworkManager manager)
        {
            var rules = GetNetworkRules(manager);
            return rules.IsValid() && rules.ShouldClientGiveOwnershipOnSpawn();
        }

        public bool ShouldAutoSpawnOnInstantiate(NetworkManager manager, bool isAsync)
        {
            var rules = GetNetworkRules(manager);

            if (rules.IsNotValid())
                return true;

            return isAsync ? rules.ShouldAutoSpawnOnInstantiateAsync() : rules.ShouldAutoSpawnOnInstantiate();
        }

        public bool ShouldPlayRPCsWhenDisabled()
        {
            var rules = networkRules;
            return rules.IsValid() && rules.ShouldPlayRPCsWhenDisabled();
        }

        public bool ShouldPropagateToChildren()
        {
            var rules = networkRules;
            return rules.IsValid() && rules.ShouldPropagateToChildren();
        }

        public bool ShouldOverrideExistingOwnership(bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.ShouldOverrideExistingOwnership(this, asServer);
        }

        public bool HasPropagateOwnershipAuthority()
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasPropagateOwnershipAuthority(this);
        }

        public bool HasChangeParentAuthority(bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasChangeParentAuthority(this, localPlayer, asServer);
        }

        public bool HasChangeParentAuthority(PlayerID player, bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasChangeParentAuthority(this, player, asServer);
        }


        public bool HasTransferOwnershipAuthority(bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasTransferOwnershipAuthority(this, localPlayer, asServer);
        }

        public bool HasTransferOwnershipAuthority(PlayerID player, bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasTransferOwnershipAuthority(this, player, asServer);
        }

        public bool HasGiveOwnershipAuthority(bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasGiveOwnershipAuthority(this, asServer);
        }

        public bool HasRemoveOwnershipAuthority(PlayerID player, bool asServer)
        {
            var rules = networkRules;
            return rules.IsValid() && rules.HasRemoveOwnershipAuthority(this, player, asServer);
        }

        internal bool TryAddObserver(PlayerID player)
        {
            if (_observerSet.Contains(player) || _pendingObservers?.Contains(player) == true)
                return false;

            if (_observers.Count == 0 && networkManager.IsValid())
            {
                int players = networkManager.playerCount;
                if (_observers.Capacity < players)
                    _observers.Capacity = players;
            }

            _observers.Add(player);
            _observerSet.Add(player);
            observersVersion++;
            return true;
        }

        internal bool TryRemoveObserver(PlayerID player)
        {
            if (_observerSet.Remove(player))
            {
                _observers.Remove(player);
                observersVersion++;
                return true;
            }

            return TryRemovePendingObserver(player);
        }

        /// <summary>
        /// Marks a player that still has this GameObject through a sibling identity after this one
        /// stopped observing them, so the removal isn't reported a second time when the object goes.
        /// </summary>
        internal void SetMutedObserver(PlayerID player, bool muted)
        {
            if (!muted)
            {
                _mutedObservers?.Remove(player);
                return;
            }

            _mutedObservers ??= new List<PlayerID>();
            if (!_mutedObservers.Contains(player))
                _mutedObservers.Add(player);
        }

        internal bool TryRemoveMutedObserver(PlayerID player)
        {
            return _mutedObservers != null && _mutedObservers.Remove(player);
        }

        internal bool TryMoveObserverToPending(PlayerID player)
        {
            if (!_observerSet.Remove(player))
                return false;

            _observers.Remove(player);
            observersVersion++;
            _pendingObservers ??= ListPool<PlayerID>.Instantiate();
            _pendingObservers.Add(player);
            return true;
        }

        internal bool TryPromotePendingObserver(PlayerID player)
        {
            if (_pendingObservers == null || !_pendingObservers.Remove(player))
                return false;

            ReleasePendingObserversIfEmpty();
            if (_observerSet.Add(player))
            {
                _observers.Add(player);
                observersVersion++;
            }
            return true;
        }

        internal bool TryRemovePendingObserver(PlayerID player)
        {
            if (_pendingObservers == null || !_pendingObservers.Remove(player))
                return false;

            ReleasePendingObserversIfEmpty();
            return true;
        }
    }
}
