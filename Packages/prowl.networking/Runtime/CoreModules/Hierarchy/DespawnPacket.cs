using Prowl.Runtime;
﻿using Prowl.Networking.Packing;

namespace Prowl.Networking.Modules
{
    public struct DespawnPacket : IPackedAuto
    {
        public SceneID sceneId;
        public NetworkID parentId;
        public bool destroyAsync;
    }
}