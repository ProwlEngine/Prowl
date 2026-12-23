using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public class NetworkScenePrefabs : SceneRegistry<NetworkPrefabs>
    {
        [SerializeField] private NetworkPrefabs _networkPrefabs;

        public override NetworkPrefabs Me() => _networkPrefabs;
    }
}
