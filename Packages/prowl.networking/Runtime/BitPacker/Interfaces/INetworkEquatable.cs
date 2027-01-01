using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public interface INetworkEquatable<T>
    {
        bool NetworkEquals(T other);
    }
}
