using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    [CreateAssetMenu("Networking/NetworkVisibility/No Visiblity")]
    public class NoVisibilityRule : NetworkVisibilityRule
    {
        public override int complexity => 0;

        public override bool CanSee(PlayerID player, NetworkIdentity target)
        {
            return false;
        }
    }
}