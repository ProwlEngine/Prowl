using Prowl.Networking.Packing;
using Prowl.Networking.Transports;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    public interface IBroadcastCallback
    {
        bool IsSame(object callback);

        void TriggerCallback(Connection conn, BitPacker data, bool asServer);

        void Subscribe(BroadcastModule module);
    }
}
