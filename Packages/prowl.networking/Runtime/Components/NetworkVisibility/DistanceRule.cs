using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    internal static class DistanceRulePassCache
    {
        public readonly struct Anchor
        {
            public readonly Float3 position;
            public readonly int layerMaskBit;

            public Anchor(Float3 position, int layer)
            {
                this.position = position;
                layerMaskBit = 1 << layer;
            }
        }

        private static NetworkManager _activeManager;
        private static int _depth;
        private static readonly Dictionary<PlayerID, List<Anchor>> _anchorsByPlayer = new();

        public static void BeginPass(NetworkManager manager)
        {
            if (_depth == 0)
                _activeManager = manager;
            _depth++;
        }

        public static void EndPass()
        {
            if (_depth <= 0)
                return;

            _depth--;
            if (_depth == 0)
            {
                foreach (var list in _anchorsByPlayer.Values)
                    ListPool<Anchor>.Destroy(list);
                _anchorsByPlayer.Clear();
                _activeManager = null;
            }
        }

        public static bool TryGetAnchors(NetworkManager manager, PlayerID player, out List<Anchor> anchors)
        {
            if (_depth == 0 || !ReferenceEquals(_activeManager, manager))
            {
                anchors = null;
                return false;
            }

            if (_anchorsByPlayer.TryGetValue(player, out anchors))
                return true;

            anchors = ListPool<Anchor>.Instantiate();
            var owned = ListPool<NetworkIdentity>.Instantiate();
            try
            {
                if (manager.TryGetModule<Modules.GlobalOwnershipModule>(out var ownership, true))
                {
                    ownership.GetAllPlayerOwnedIds(player, owned);
                    for (int i = 0; i < owned.Count; i++)
                    {
                        var identity = owned[i];
                        if (identity.IsNotValid() || !identity.EnabledInHierarchy)
                            continue;
                        anchors.Add(new Anchor(identity.Transform.Position, identity.layer));
                    }
                }
            }
            finally
            {
                ListPool<NetworkIdentity>.Destroy(owned);
            }

            _anchorsByPlayer.Add(player, anchors);
            return true;
        }
    }

    [CreateAssetMenu("Networking/NetworkVisibility/DistanceRule")]
    public class DistanceRule : NetworkVisibilityRule
    {
        [SerializeField] private LayerMask _layerMask = LayerMask.Everything;
        [SerializeField] private float _distance = 30f;
        [SerializeField] private float _deadZone = 5f;

        public override int complexity => 100;

        public override bool CanSee(PlayerID player, NetworkIdentity networkIdentity)
        {
            var myPos = networkIdentity.Transform.Position;
            bool wasPreviouslyVisible = networkIdentity.IsObserverOrPending(player);
            float threshold = wasPreviouslyVisible ? _distance + _deadZone : _distance;
            float thresholdSqr = threshold * threshold;
            int mask = (int)_layerMask.Mask;

            if (DistanceRulePassCache.TryGetAnchors(manager, player, out var anchors))
            {
                for (int i = 0; i < anchors.Count; i++)
                {
                    var anchor = anchors[i];
                    if ((mask & anchor.layerMaskBit) == 0)
                        continue;

                    if (Float3.LengthSquared((myPos - anchor.position)) <= thresholdSqr)
                        return true;
                }

                return false;
            }

            if (!manager.TryGetModule<Modules.GlobalOwnershipModule>(out var ownership, true))
                return false;

            var owned = ListPool<NetworkIdentity>.Instantiate();
            try
            {
                ownership.GetAllPlayerOwnedIds(player, owned);
                for (int i = 0; i < owned.Count; i++)
                {
                    var playerIdentity = owned[i];
                    if (playerIdentity.IsNotValid() || (mask & (1 << playerIdentity.layer)) == 0)
                        continue;

                    if (!playerIdentity.EnabledInHierarchy)
                        continue;

                    if (Float3.LengthSquared((myPos - playerIdentity.Transform.Position)) <= thresholdSqr)
                        return true;
                }
            }
            finally
            {
                ListPool<NetworkIdentity>.Destroy(owned);
            }

            return false;
        }
    }
}
