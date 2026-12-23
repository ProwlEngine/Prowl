using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;
using Prowl.Networking.Utils;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking
{
    public struct StaticRPCHeader : IPackedAuto, IEquatable<StaticRPCHeader>
    {
        public uint typeHash;
        public Size rpcId;
        public PlayerID senderId;
        public PlayerID? targetId;

        public override string ToString()
        {
            return $"NetworkModuleRPCHeader: {{ typeHash: {typeHash}, rpcId: {rpcId}, senderId: {senderId}, targetId: {targetId} }}";
        }

        public bool Equals(StaticRPCHeader other)
        {
            return typeHash.Equals(other.typeHash) &&
                   rpcId.Equals(other.rpcId) &&
                   senderId.Equals(other.senderId) &&
                   Nullable.Equals(targetId, other.targetId);
        }

        public override bool Equals(object obj)
        {
            return obj is StaticRPCHeader other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(typeHash, rpcId, senderId, targetId);
        }
    }

    public struct StaticRPCPacket : IPackedAuto, IRpc
    {
        public StaticRPCHeader header;
        [DontDeltaCompress, UsedByIL] public BitData data;

        public BitData rpcData
        {
            get { return data; }
            set { data = value; }
        }

        public PlayerID senderPlayerId => header.senderId;
        public PlayerID targetPlayerId
        {
            get => header.targetId ?? default;
            set => header.targetId = value;
        }

        public uint GetStableHeaderHash()
        {
            ulong nid = header.typeHash;
            ulong rpc = header.rpcId.value;

            ulong hash = 1469598103934665603UL;
            const ulong prime = 1099511628211UL;

            hash ^= Hasher<StaticRPCPacket>.stableHash;
            hash *= prime;

            hash ^= nid;
            hash *= prime;

            hash ^= rpc;
            hash *= prime;

            return (uint)(hash ^ (hash >> 32));
        }
    }
}
