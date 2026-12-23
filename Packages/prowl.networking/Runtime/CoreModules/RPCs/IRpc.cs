using Prowl.Runtime;
﻿using Prowl.Networking.Packing;

namespace Prowl.Networking
{
    public interface IRpc
    {
        public BitData rpcData { get; set; }

        PlayerID senderPlayerId { get; }

        PlayerID targetPlayerId { get; set; }

        uint GetStableHeaderHash();
    }
}
