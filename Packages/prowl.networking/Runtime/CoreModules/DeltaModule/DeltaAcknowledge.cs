using System;
using Prowl.Networking.Packing;
using Prowl.Networking.Pooling;

using Prowl.Runtime;
namespace Prowl.Networking.Modules
{
    internal struct DeltaAcknowledgeBatch : IPackedAuto, IDisposable
    {
        public PlayerID playerId;
        public DisposableList<DeltaAcknowledge> entries;

        public void Dispose()
        {
            entries.Dispose();
        }
    }

    internal struct DeltaBatch : IPackedAuto
    {
        public BitData data;
    }

    internal struct DeltaCleanupBatch : IPackedAuto
    {
        public BitData data;
    }

    internal struct DeltaAcknowledge : IPackedAuto
    {
        public PackedUInt keyType;
        public PackedUInt keyHash;
        public PackedUInt valueId;
    }

    internal struct DeltaCleanup : IPackedAuto
    {
        public PackedUInt keyType;
        public PackedUInt keyHash;
        public PackedUInt upToId;
    }

    internal struct DeltaBaselineMissing : IPackedAuto
    {
        public PackedUInt keyType;
        public PackedUInt keyHash;
        public PackedUInt valueId;
    }

    public interface IStableHashable
    {
        uint GetStableHash();
    }
}
