using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public abstract class NetworkVisibilityRule : Asset, INetworkVisibilityRule
    {
        protected NetworkManager manager;

        public void Setup(NetworkManager nmanager)
        {
            manager = nmanager;
        }

        /// <summary>
        /// The higher the complexity the later the rule will be checked.
        /// We will prioritize rules with lower complexity first.
        /// </summary>
        public abstract int complexity { get; }

        public abstract bool CanSee(PlayerID player, NetworkIdentity target);
    }
}