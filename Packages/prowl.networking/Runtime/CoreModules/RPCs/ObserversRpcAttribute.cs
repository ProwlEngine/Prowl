using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Transports;
using Prowl.Runtime;
namespace Prowl.Networking
{
    public class ObserversRpcAttribute : Attribute
    {
        [UsedByIL]
        public ObserversRpcAttribute(Channel channel = Channel.ReliableOrdered,
            bool runLocally = false,
            bool bufferLast = false,
            bool requireServer = true,
            bool excludeOwner = false,
            bool excludeSender = false,
            CompressionLevel compressionLevel = CompressionLevel.None,
            float asyncTimeoutInSec = 5f,
            bool deltaPacked = false,
            MTUBehaviour mtuExceeded = MTUBehaviour.NetworkManager,
            bool immediate = false)
        {
        }
    }
}
