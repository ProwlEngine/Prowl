using System;
using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    internal class Visibility
    {

        readonly NetworkManager _manager;
        readonly NetworkVisibilityRuleSet _defaultRuleSet;

        public delegate void VisibilityChanged(PlayerID player, Transform scope, bool hasVisibility);

        public event VisibilityChanged visibilityChanged;

        public delegate void VisibilityCleared(Transform scope, HashSet<PlayerID> players);

        public event VisibilityCleared visibilityCleared;

        public delegate void ObserverChanged(PlayerID player, NetworkIdentity identity, bool isObserver);

        /// <summary>
        /// Raised when a single identity gains or loses an observer while its GameObject stays
        /// visible to that player through a sibling identity.
        /// </summary>
        public event ObserverChanged observerChanged;

        public Visibility(NetworkManager manager)
        {
            _manager = manager;
            _defaultRuleSet = manager.visibilityRules;
        }

        public void RefreshVisibilityForGameObject(PlayerID player, Transform transform)
        {
            if (transform.IsValid() && transform.GameObject.TryGetComponent(out NetworkIdentity identity))
                RefreshVisibilityForGameObject(player, identity);
        }

        public void RefreshVisibilityForGameObject(PlayerID player, NetworkIdentity identity,
            NetworkIdentity parent = null)
        {
            if (identity.IsNotValid() || identity.isManualSpawn)
                return;

            if (parent.IsNotValid())
                parent = identity.parent;

            bool isParentVisible = parent.IsNotValid() || !parent.isSpawned || HasObserver(parent, player);
            var frame = EvaluateNode(player, identity, _defaultRuleSet, isParentVisible, false);
            if (frame.childCount == 0)
            {
                if (frame.shouldTrigger)
                    Notify(player, frame.scope, frame.isVisible);
                return;
            }

            using var traversalLease = DisposableList<VisibilityFrame>.Create(16);
            var traversal = traversalLease.list;

            while (true)
            {
                if (TryGetNextChild(ref frame, out var child))
                {
                    traversal.Add(frame);
                    frame = EvaluateNode(player, child, frame.rules, frame.isVisible, frame.wasParentDirtied);
                    continue;
                }

                if (frame.shouldTrigger)
                    Notify(player, frame.scope, frame.isVisible);

                if (traversal.Count == 0)
                    break;

                int last = traversal.Count - 1;
                frame = traversal[last];
                traversal.RemoveAt(last);
            }
        }

        // A just spawned identity without child identities, evaluated for every player at once:
        // the players that start seeing it are returned instead of notified one by one, so the
        // caller can build their spawns together. False when the identity has children.
        internal bool TryRefreshSpawnForAll(IReadOnlyList<PlayerID> players, NetworkIdentity identity,
            List<PlayerID> visible)
        {
            if (identity.IsNotValid() || identity.isManualSpawn)
                return true;

            var identities = identity.siblingIdentities;
            if (identities.Length == 0)
                return true;

            var children = identities[0].directChildren;
            if (children != null && children.Count > 0)
                return false;

            var parent = identity.parent;
            for (var i = 0; i < players.Count; i++)
            {
                var player = players[i];
                bool isParentVisible = parent.IsNotValid() || !parent.isSpawned || HasObserver(parent, player);
                var frame = EvaluateNode(player, identity, _defaultRuleSet, isParentVisible, false);
                if (!frame.shouldTrigger)
                    continue;

                if (frame.isVisible)
                    visible.Add(player);
                else
                    Notify(player, frame.scope, false);
            }

            return true;
        }

        private struct VisibilityFrame
        {
            public Transform scope;
            public IReadOnlyList<NetworkIdentity> children;
            public int childCount;
            public int nextChild;
            public NetworkVisibilityRuleSet rules;
            public bool isVisible;
            public bool wasParentDirtied;
            public bool shouldTrigger;
        }

        private VisibilityFrame EvaluateNode(PlayerID player, NetworkIdentity identity,
            NetworkVisibilityRuleSet rules, bool isParentVisible, bool wasParentDirtied)
        {
            var identities = identity.siblingIdentities;
            if (identities.Length == 0)
                return default;

            var scope = identity.Transform;
            bool isVisible = Evaluate(player, identities, ref rules, isParentVisible, out bool fullyChanged);
            bool shouldTrigger = !wasParentDirtied && fullyChanged;
            var children = identities[0].directChildren;
            return new VisibilityFrame
            {
                scope = scope,
                children = children,
                childCount = children?.Count ?? 0,
                rules = rules,
                isVisible = isVisible,
                wasParentDirtied = wasParentDirtied || shouldTrigger,
                shouldTrigger = shouldTrigger
            };
        }

        private static bool HasObserver(NetworkIdentity identity, PlayerID player)
        {
            var identities = identity.siblingIdentities;
            for (var i = 0; i < identities.Length; i++)
            {
                if (identities[i].IsValid() && identities[i].IsObserverOrPending(player))
                    return true;
            }

            return false;
        }

        private static bool TryGetNextChild(ref VisibilityFrame frame, out NetworkIdentity child)
        {
            while (frame.nextChild < frame.childCount && frame.nextChild < frame.children.Count)
            {
                child = frame.children[frame.nextChild++];
                if (child.IsValid() && !child.isManualSpawn)
                    return true;
            }

            child = null;
            return false;
        }

        public void ClearVisibilityForGameObject(NetworkIdentity identity)
        {
            if (identity.IsNotValid())
                return;

            var scope = identity.Transform;
            var affectedPlayers = HashSetPool<PlayerID>.Instantiate();
            try
            {
                ClearObservers(identity, null, affectedPlayers);
                if (visibilityCleared != null)
                {
                    if (affectedPlayers.Count > 0)
                    {
                        visibilityCleared.Invoke(scope, affectedPlayers);
                    }
                }
                else
                {
                    foreach (var player in affectedPlayers)
                        Notify(player, scope, false);
                }
            }
            finally
            {
                HashSetPool<PlayerID>.Destroy(affectedPlayers);
            }
        }

        public void ClearVisibilityForGameObject(NetworkIdentity identity, PlayerID player)
        {
            if (identity.IsNotValid())
                return;

            var scope = identity.Transform;
            ClearObservers(identity, player, null);
            Notify(player, scope, false);
        }

        private static void ClearObservers(NetworkIdentity root, PlayerID? player, HashSet<PlayerID> affectedPlayers)
        {
            var children = ClearNode(root, player, affectedPlayers);
            if (children == null || children.Count == 0)
                return;

            using var traversalLease = DisposableList<NetworkIdentity>.Create(16);
            var traversal = traversalLease.list;
            for (var i = children.Count - 1; i >= 0; i--)
                traversal.Add(children[i]);

            while (traversal.Count > 0)
            {
                int last = traversal.Count - 1;
                var current = traversal[last];
                traversal.RemoveAt(last);

                if (current.IsNotValid())
                    continue;

                children = ClearNode(current, player, affectedPlayers);

                if (children == null)
                    continue;

                for (var i = children.Count - 1; i >= 0; i--)
                    traversal.Add(children[i]);
            }
        }

        private static IReadOnlyList<NetworkIdentity> ClearNode(NetworkIdentity current, PlayerID? player,
            HashSet<PlayerID> affectedPlayers)
        {
            var identities = current.siblingIdentities;
            if (identities.Length == 0)
                return null;

            for (var i = 0; i < identities.Length; i++)
            {
                var identity = identities[i];
                if (identity.IsNotValid())
                    continue;

                if (player.HasValue)
                {
                    identity.TryRemoveObserver(player.Value);
                }
                else
                {
                    AddAll(affectedPlayers, identity.observers);
                    if (identity.hasPendingObservers)
                        AddAll(affectedPlayers, identity.pendingObservers);
                    identity.ClearObservers();
                }
            }

            return identities[0].directChildren;
        }

        private static void AddAll(HashSet<PlayerID> target, IReadOnlyList<PlayerID> players)
        {
            for (var i = 0; i < players.Count; i++)
                target.Add(players[i]);
        }

        private void Notify(PlayerID player, Transform scope, bool isVisible)
        {
            visibilityChanged?.Invoke(player, scope, isVisible);
        }

        public void EvaluateAll(IReadOnlyList<PlayerID> players, List<NetworkIdentity> identities)
        {
            var roots = HashSetPool<NetworkIdentity>.Instantiate();
            DistanceRulePassCache.BeginPass(_manager);
            try
            {
                for (var i = 0; i < identities.Count; i++)
                {
                    var identity = identities[i];
                    if (identity.IsNotValid())
                        continue;
                    var root = identity.GetRootIdentity();
                    if (root.IsValid())
                    {
                        var siblings = root.siblingIdentities;
                        if (siblings.Length > 0)
                            roots.Add(siblings[0]);
                    }
                }

                for (var i = 0; i < players.Count; i++)
                {
                    var player = players[i];
                    foreach (var root in roots)
                        RefreshVisibilityForGameObject(player, root);
                }
            }
            finally
            {
                DistanceRulePassCache.EndPass();
                HashSetPool<NetworkIdentity>.Destroy(roots);
            }
        }

        /// <summary>
        /// Evaluate visibility of the object.
        /// Also adds/removes observers based on the visibility.
        /// </summary>
        private bool Evaluate(PlayerID player, NetworkIdentity[] identities,
            ref NetworkVisibilityRuleSet rules, bool isParentVisible, out bool fullyChanged)
        {
            fullyChanged = false;

            if (!isParentVisible)
            {
                for (var i = 0; i < identities.Length; i++)
                    if (identities[i].IsValid() && identities[i].TryRemoveObserver(player))
                        fullyChanged = true;
                return false;
            }

            bool isAnyVisible = false;
            Span<sbyte> changes = stackalloc sbyte[identities.Length];

            for (var i = 0; i < identities.Length; i++)
            {
                var identity = identities[i];
                if (identity.IsNotValid())
                    continue;

                if (identity.whitelist.Contains(player))
                {
                    // A player that still has to load this identity's prefab does not see it yet,
                    // and so not its children either: a child sent ahead would have no parent there.
                    if (ShouldAddObserver(player, identity))
                    {
                        isAnyVisible = true;
                        if (identity.TryAddObserver(player))
                            changes[i] = 1;
                    }
                    continue;
                }

                if (identity.blacklist.Contains(player))
                {
                    if (identity.TryRemoveObserver(player))
                        changes[i] = -1;
                    continue;
                }

                var r = identity.GetOverrideOrDefault(rules);

                if (r.IsValid() && r.childrenInherit)
                    rules = r;

                if (r.IsNotValid())
                {
                    // A player that still has to load this identity's prefab does not see it yet,
                    // and so not its children either: a child sent ahead would have no parent there.
                    if (ShouldAddObserver(player, identity))
                    {
                        isAnyVisible = true;
                        if (identity.TryAddObserver(player))
                            changes[i] = 1;
                    }
                    continue;
                }

                if (identity.owner == player)
                {
                    // A player that still has to load this identity's prefab does not see it yet,
                    // and so not its children either: a child sent ahead would have no parent there.
                    if (ShouldAddObserver(player, identity))
                    {
                        isAnyVisible = true;
                        if (identity.TryAddObserver(player))
                            changes[i] = 1;
                    }
                    continue;
                }

                if (!r.CanSee(player, identity))
                {
                    if (identity.TryRemoveObserver(player))
                        changes[i] = -1;
                }
                else
                {
                    // A player that still has to load this identity's prefab does not see it yet,
                    // and so not its children either: a child sent ahead would have no parent there.
                    if (ShouldAddObserver(player, identity))
                    {
                        isAnyVisible = true;
                        if (identity.TryAddObserver(player))
                            changes[i] = 1;
                    }
                }
            }

            bool added = false;
            bool removed = false;

            for (var i = 0; i < changes.Length; i++)
            {
                added |= changes[i] > 0;
                removed |= changes[i] < 0;
            }

            if (!added && !removed)
                return isAnyVisible;

            bool stayedVisible = added && removed;

            for (var i = 0; !stayedVisible && i < changes.Length; i++)
                stayedVisible = changes[i] == 0 && identities[i].IsValid() && identities[i].IsObserverOrPending(player);

            if (!stayedVisible)
            {
                fullyChanged = true;
                return isAnyVisible;
            }

            for (var i = 0; i < changes.Length; i++)
            {
                if (changes[i] == 0)
                    continue;

                identities[i].SetMutedObserver(player, changes[i] < 0);
                observerChanged?.Invoke(player, identities[i], changes[i] > 0);
            }

            return isAnyVisible;
        }

        private bool ShouldAddObserver(PlayerID player, NetworkIdentity identity)
        {
            return true;
        }

    }
}
