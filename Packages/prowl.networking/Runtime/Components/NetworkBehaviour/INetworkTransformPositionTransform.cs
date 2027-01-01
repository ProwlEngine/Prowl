using Prowl.Runtime;
using Prowl.Vector;

namespace Prowl.Networking
{
    public interface INetworkTransformPositionTransform
    {
        Double3 ToAbsolute(NetworkTransform self, Float3 localWorldPos);

        Float3 ToLocal(NetworkTransform self, Double3 absolutePosition);
    }
}
