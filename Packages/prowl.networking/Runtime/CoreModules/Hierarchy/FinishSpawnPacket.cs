using System;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    public struct FinishSpawnPacket : IPackedAuto
    {
        public SceneID sceneId;
        public SpawnID packetIdx;

        public override string ToString()
        {
            return $"FinishSpawnPacket: {{ sceneId: {sceneId}, packetIdx: {packetIdx} }}";
        }
    }

    internal struct FinishSpawnPacketBatch : IPackedAuto, IDisposable
    {
        public SceneID sceneId;
        public DisposableList<SpawnID> packetIds;

        public void Dispose()
        {
            packetIds.Dispose();
        }
    }
}