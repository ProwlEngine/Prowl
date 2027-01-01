using System.Collections.Generic;
using Prowl.Networking.Pooling;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Modules
{
    public readonly struct TransformIdentityPair
    {
        public readonly Transform transform;
        public readonly NetworkIdentity identity;

        public TransformIdentityPair(Transform transform, NetworkIdentity identity)
        {
            this.transform = transform;
            this.identity = identity;
        }

        public bool HasObserver(PlayerID playerID)
        {
            bool hasObserver = false;
            var components = ListPool<NetworkIdentity>.Instantiate();

            transform.GameObject.GetComponents(components);
            var count = components.Count;

            for (var i = 0; i < count; i++)
            {
                if (components[i].IsObserverOrPending(playerID))
                {
                    hasObserver = true;
                    break;
                }
            }

            ListPool<NetworkIdentity>.Destroy(components);
            return hasObserver;
        }
    }
}
