using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    [CreateAssetMenu("Networking/NetworkVisibility/Always Visible")]
    public class AlwaysVisibleRule : NetworkVisibilityRule
    {
        public override int complexity => 0;

        public override bool CanSee(PlayerID player, NetworkIdentity target)
        {
            return true;
        }
    }
}