using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    [AddComponentMenu("Networking/Debug/Network Ownership Debug")]
    public class NetworkOwnershipDebug : NetworkIdentity
    {
        [Button]
        public void TakeOwnershipTest()
        {
            GiveOwnership(localPlayer);
        }

        [Button]
        public void ReleaseOwnership()
        {
            RemoveOwnership();
        }
    }
}
