using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Transports;
using Prowl.Runtime;
namespace Prowl.Networking
{
    public enum CompressionLevel : int
    {
        None,
        Fast,
        Balanced,
        Best
    }

    public class ServerRpcAttribute : Attribute
    {
        [UsedByIL]
        public ServerRpcAttribute(
            Channel channel = Channel.ReliableOrdered,
            bool runLocally = false,
            bool requireOwnership = true,
            CompressionLevel compressionLevel = CompressionLevel.None,
            float asyncTimeoutInSec = 5f,
            StripCodeModeOverride stripCode = StripCodeModeOverride.Settings,
            bool deltaPacked = false,
            MTUBehaviour mtuExceeded = MTUBehaviour.NetworkManager,
            bool immediate = false)
        {
        }
    }
}
