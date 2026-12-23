using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
using Prowl.Echo;
namespace Prowl.Networking
{
    public class NetworkSceneAssets : SceneRegistry<NetworkAssets>
    {
        [SerializeField] private NetworkAssets _networkAssets;

        public override NetworkAssets Me() => _networkAssets;
    }
}
