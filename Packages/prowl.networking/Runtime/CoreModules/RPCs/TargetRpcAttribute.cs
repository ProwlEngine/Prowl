using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Transports;
using Prowl.Runtime;
namespace Prowl.Networking
{
    public class TargetRpcAttribute : Attribute
    {
        [UsedByIL]
        public TargetRpcAttribute(
            Channel channel = Channel.ReliableOrdered,
            bool runLocally = false,
            bool bufferLast = false,
            bool requireServer = true,
            CompressionLevel compressionLevel = CompressionLevel.None,
            float asyncTimeoutInSec = 5f,
            bool deltaPacked = false,
            MTUBehaviour mtuExceeded = MTUBehaviour.NetworkManager,
            bool immediate = false)
        {
        }
    }
}
