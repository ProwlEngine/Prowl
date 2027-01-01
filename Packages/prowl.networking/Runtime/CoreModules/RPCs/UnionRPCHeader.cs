using System;
using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;
using Prowl.Networking.Packing;

using Prowl.Runtime;
namespace Prowl.Networking
{
    public struct UnionRPCHeader : IPackedAuto, IEquatable<UnionRPCHeader>
    {
        public const int MAX_SIZE = 6 + 6 + 6 + MinimalIdentityHeader.MAX_SIZE;

        public MinimalIdentityHeader? identityRpc;
        public MinimalModuleHeader? moduleRpc;
        public MinimalStaticHeader? staticRpc;

        public Size rpcId;
        public PlayerID senderId;
        public PlayerID? targetId;

        public NetworkModuleRPCHeader ToModuleHeader()
        {
            return new NetworkModuleRPCHeader
            {
                childId = moduleRpc!.Value.childId,
                sceneId = identityRpc!.Value.sceneId,
                networkId = identityRpc!.Value.networkId,
                rpcId = rpcId,
                senderId = senderId,
                targetId = targetId
            };
        }

        public NetworkIdentityRPCHeader ToIdentityHeader()
        {
            return new NetworkIdentityRPCHeader
            {
                sceneId = identityRpc!.Value.sceneId,
                networkId = identityRpc!.Value.networkId,
                rpcId = rpcId,
                senderId = senderId,
                targetId = targetId
            };
        }

        public StaticRPCHeader ToStaticHeader()
        {
            return new StaticRPCHeader
            {
                typeHash = staticRpc!.Value.typeHash,
                rpcId = rpcId,
                senderId = senderId,
                targetId = targetId
            };
        }

        public UnionRPCHeader(NetworkIdentityRPCHeader identityRpc)
        {
            this.identityRpc = new MinimalIdentityHeader
            {
                sceneId = identityRpc.sceneId,
                networkId = identityRpc.networkId
            };
            rpcId = identityRpc.rpcId;
            senderId = identityRpc.senderId;
            targetId = identityRpc.targetId;
            moduleRpc = null;
            staticRpc = null;
        }

        public UnionRPCHeader(NetworkModuleRPCHeader moduleRpc)
        {
            this.moduleRpc = new MinimalModuleHeader
            {
                childId = moduleRpc.childId,
            };

            this.identityRpc = new MinimalIdentityHeader
            {
                sceneId = moduleRpc.sceneId,
                networkId = moduleRpc.networkId
            };

            rpcId = moduleRpc.rpcId;
            senderId = moduleRpc.senderId;
            targetId = moduleRpc.targetId;
            staticRpc = null;
        }

        public UnionRPCHeader(StaticRPCHeader staticRpc)
        {
            this.staticRpc = new MinimalStaticHeader
            {
                typeHash = staticRpc.typeHash,
            };
            rpcId = staticRpc.rpcId;
            senderId = staticRpc.senderId;
            targetId = staticRpc.targetId;
            identityRpc = null;
            moduleRpc = null;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(UnionRPCHeader other)
        {
            if (rpcId.value != other.rpcId.value ||
                senderId.id.value != other.senderId.id.value ||
                senderId.isBot != other.senderId.isBot)
                return false;

            bool hasT = targetId.HasValue;
            if (hasT != other.targetId.HasValue)
                return false;
            if (hasT)
            {
                var a = targetId.GetValueOrDefault();
                var b = other.targetId.GetValueOrDefault();
                if (a.id.value != b.id.value || a.isBot != b.isBot)
                    return false;
            }

            bool hasId = identityRpc.HasValue;
            if (hasId != other.identityRpc.HasValue)
                return false;
            if (hasId)
            {
                var a = identityRpc.GetValueOrDefault();
                var b = other.identityRpc.GetValueOrDefault();
                if (a.networkId.id.value != b.networkId.id.value ||
                    a.networkId.scope.id.value != b.networkId.scope.id.value ||
                    a.networkId.scope.isBot != b.networkId.scope.isBot ||
                    a.sceneId.id.value != b.sceneId.id.value)
                    return false;
            }

            bool hasMod = moduleRpc.HasValue;
            if (hasMod != other.moduleRpc.HasValue)
                return false;
            if (hasMod && moduleRpc.GetValueOrDefault().childId.value != other.moduleRpc.GetValueOrDefault().childId.value)
                return false;

            bool hasStat = staticRpc.HasValue;
            if (hasStat != other.staticRpc.HasValue)
                return false;
            if (hasStat && staticRpc.GetValueOrDefault().typeHash != other.staticRpc.GetValueOrDefault().typeHash)
                return false;

            return true;
        }

        public override bool Equals(object obj)
        {
            return obj is UnionRPCHeader other && Equals(other);
        }

        public override int GetHashCode()
        {
            return HashCode.Combine(identityRpc, moduleRpc, staticRpc);
        }
    }

    public static class UnionRPCHeaderPacking
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte GetKind(in UnionRPCHeader h)
        {
            bool hasId = h.identityRpc.HasValue;
            bool hasMod = h.moduleRpc.HasValue;
            bool hasStat = h.staticRpc.HasValue;

            if (hasId && !hasStat)
                return hasMod ? (byte)1 : (byte)0;
            if (hasStat && !hasId && !hasMod)
                return 2;
            return 3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool PlayerExactEquals(PlayerID a, PlayerID b) =>
            a.id.value == b.id.value && a.isBot == b.isBot;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool NullablePlayerExactEquals(PlayerID? a, PlayerID? b)
        {
            bool hasA = a.HasValue;
            if (hasA != b.HasValue)
                return false;
            return !hasA || PlayerExactEquals(a.GetValueOrDefault(), b.GetValueOrDefault());
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WritePlayerChanged(PlayerID oldVal, PlayerID newVal, BitPacker packer)
        {
            bool botChanged = oldVal.isBot != newVal.isBot;
            if (!botChanged)
            {
                packer.WriteBit(false);
                DeltaPackInteger.WriteDiff64NoFlag(
                    PackingIntegers.ZigzagEncode((long)(newVal.id.value - oldVal.id.value)), packer);
                return;
            }

            bool idChanged = oldVal.id.value != newVal.id.value;
            packer.WriteBits(idChanged ? 3UL : 1UL, 2);
            if (idChanged)
                DeltaPackInteger.WriteDiff64NoFlag(
                    PackingIntegers.ZigzagEncode((long)(newVal.id.value - oldVal.id.value)), packer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PlayerID ReadPlayerChanged(PlayerID oldVal, BitPacker packer)
        {
            bool botChanged = packer.ReadBit();
            if (!botChanged)
            {
                long diff = PackingIntegers.ZigzagDecode(DeltaPackInteger.ReadDiff64NoFlag(packer));
                return new PlayerID((ulong)((long)oldVal.id.value + diff), oldVal.isBot);
            }

            bool idChanged = packer.ReadBit();
            ulong newId = oldVal.id.value;
            if (idChanged)
            {
                long diff = PackingIntegers.ZigzagDecode(DeltaPackInteger.ReadDiff64NoFlag(packer));
                newId = (ulong)((long)newId + diff);
            }
            return new PlayerID(newId, !oldVal.isBot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteTargetChanged(PlayerID? oldVal, PlayerID? newVal, BitPacker packer)
        {
            if (!oldVal.HasValue)
            {
                // old was null, so new must have a value
                WritePlayerChanged(default, newVal.GetValueOrDefault(), packer);
                return;
            }

            if (!newVal.HasValue)
            {
                packer.WriteBit(false);
                return;
            }

            packer.WriteBit(true);
            WritePlayerChanged(oldVal.GetValueOrDefault(), newVal.GetValueOrDefault(), packer);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static PlayerID? ReadTargetChanged(PlayerID? oldVal, BitPacker packer)
        {
            if (!oldVal.HasValue)
                return ReadPlayerChanged(default, packer);

            if (!packer.ReadBit())
                return null;

            return ReadPlayerChanged(oldVal.GetValueOrDefault(), packer);
        }

        [UsedByIL]
        public static bool WriteDelta(BitPacker packer, UnionRPCHeader oldvalue, UnionRPCHeader newvalue)
        {
            if (oldvalue.Equals(newvalue))
            {
                packer.WriteBit(false);
                return false;
            }

            byte oldKind = GetKind(in oldvalue);
            byte newKind = GetKind(in newvalue);
            bool kindChanged = newKind != oldKind || newKind == 3;

            if (newKind == 0 || newKind == 1)
            {
                var oldId = oldvalue.identityRpc.GetValueOrDefault();
                var newId = newvalue.identityRpc.GetValueOrDefault();

                ulong mask = 0;
                if (oldId.networkId.id.value != newId.networkId.id.value) mask |= 1UL;
                if (!PlayerExactEquals(oldId.networkId.scope, newId.networkId.scope)) mask |= 2UL;
                if (oldId.sceneId.id.value != newId.sceneId.id.value) mask |= 4UL;
                if (oldvalue.rpcId.value != newvalue.rpcId.value) mask |= 8UL;
                if (!PlayerExactEquals(oldvalue.senderId, newvalue.senderId)) mask |= 16UL;
                if (!NullablePlayerExactEquals(oldvalue.targetId, newvalue.targetId)) mask |= 32UL;

                if (newKind == 0)
                {
                    if (!kindChanged)
                        packer.WriteBits(1UL | (mask << 2), 8);
                    else
                        packer.WriteBits(3UL | (mask << 4), 10);
                }
                else
                {
                    var oldMod = oldvalue.moduleRpc.GetValueOrDefault();
                    var newMod = newvalue.moduleRpc.GetValueOrDefault();
                    if (oldMod.childId.value != newMod.childId.value) mask |= 64UL;

                    if (!kindChanged)
                        packer.WriteBits(1UL | (mask << 2), 9);
                    else
                        packer.WriteBits(3UL | (1UL << 2) | (mask << 4), 11);
                }

                if ((mask & 1UL) != 0)
                    DeltaPackInteger.WriteDiff64NoFlag(
                        PackingIntegers.ZigzagEncode((long)(newId.networkId.id.value - oldId.networkId.id.value)), packer);
                if ((mask & 2UL) != 0)
                    WritePlayerChanged(oldId.networkId.scope, newId.networkId.scope, packer);
                if ((mask & 4UL) != 0)
                    DeltaPackInteger.WriteDiff32NoFlag(
                        PackingIntegers.ZigzagEncode((int)(newId.sceneId.id.value - oldId.sceneId.id.value)), packer);
                if ((mask & 8UL) != 0)
                    DeltaPackInteger.WriteDiff32NoFlag(
                        PackingIntegers.ZigzagEncode((int)(newvalue.rpcId.value - oldvalue.rpcId.value)), packer);
                if ((mask & 16UL) != 0)
                    WritePlayerChanged(oldvalue.senderId, newvalue.senderId, packer);
                if ((mask & 32UL) != 0)
                    WriteTargetChanged(oldvalue.targetId, newvalue.targetId, packer);
                if ((mask & 64UL) != 0)
                    DeltaPackInteger.WriteDiff32NoFlag(
                        PackingIntegers.ZigzagEncode((int)(newvalue.moduleRpc.GetValueOrDefault().childId.value -
                                                           oldvalue.moduleRpc.GetValueOrDefault().childId.value)), packer);

                return true;
            }

            if (newKind == 2)
            {
                var oldStat = oldvalue.staticRpc.GetValueOrDefault();
                var newStat = newvalue.staticRpc.GetValueOrDefault();

                ulong mask = 0;
                if (oldStat.typeHash != newStat.typeHash) mask |= 1UL;
                if (oldvalue.rpcId.value != newvalue.rpcId.value) mask |= 2UL;
                if (!PlayerExactEquals(oldvalue.senderId, newvalue.senderId)) mask |= 4UL;
                if (!NullablePlayerExactEquals(oldvalue.targetId, newvalue.targetId)) mask |= 8UL;

                if (!kindChanged)
                    packer.WriteBits(1UL | (mask << 2), 6);
                else
                    packer.WriteBits(3UL | (2UL << 2) | (mask << 4), 8);

                if ((mask & 1UL) != 0)
                    DeltaPackInteger.WriteDiff32NoFlag(
                        PackingIntegers.ZigzagEncode((int)(newStat.typeHash - oldStat.typeHash)), packer);
                if ((mask & 2UL) != 0)
                    DeltaPackInteger.WriteDiff32NoFlag(
                        PackingIntegers.ZigzagEncode((int)(newvalue.rpcId.value - oldvalue.rpcId.value)), packer);
                if ((mask & 4UL) != 0)
                    WritePlayerChanged(oldvalue.senderId, newvalue.senderId, packer);
                if ((mask & 8UL) != 0)
                    WriteTargetChanged(oldvalue.targetId, newvalue.targetId, packer);

                return true;
            }

            // Fallback (kind == 3): arbitrary/empty nullable combination
            ulong presence = (newvalue.identityRpc.HasValue ? 1UL : 0UL) |
                             (newvalue.moduleRpc.HasValue ? 2UL : 0UL) |
                             (newvalue.staticRpc.HasValue ? 4UL : 0UL);
            packer.WriteBits(3UL | (3UL << 2) | (presence << 4), 7);
            if (newvalue.identityRpc.HasValue)
                Packer<MinimalIdentityHeader>.Write(packer, newvalue.identityRpc.Value);
            if (newvalue.moduleRpc.HasValue)
                Packer<MinimalModuleHeader>.Write(packer, newvalue.moduleRpc.Value);
            if (newvalue.staticRpc.HasValue)
                Packer<MinimalStaticHeader>.Write(packer, newvalue.staticRpc.Value);
            Packer<Size>.Write(packer, newvalue.rpcId);
            Packer<PlayerID>.Write(packer, newvalue.senderId);
            Packer<PlayerID?>.Write(packer, newvalue.targetId);
            return true;
        }

        [UsedByIL]
        public static void ReadDelta(BitPacker packer, UnionRPCHeader oldvalue, ref UnionRPCHeader value)
        {
            byte kind;
            uint mask;

            if (packer.HasReadableBits(11))
            {
                ulong word = packer.PeekBitsWithoutChecks(11);
                if ((word & 1UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    value = oldvalue;
                    return;
                }

                bool kindChanged = (word & 2UL) != 0;
                kind = kindChanged ? (byte)((word >> 2) & 3UL) : GetKind(in oldvalue);
                int maskShift = kindChanged ? 4 : 2;

                if (kind == 0)
                {
                    mask = (uint)((word >> maskShift) & 0x3FUL);
                    packer.SkipBitsWithoutChecks(maskShift + 6);
                }
                else if (kind == 1)
                {
                    mask = (uint)((word >> maskShift) & 0x7FUL);
                    packer.SkipBitsWithoutChecks(maskShift + 7);
                }
                else if (kind == 2)
                {
                    mask = (uint)((word >> maskShift) & 0xFUL);
                    packer.SkipBitsWithoutChecks(maskShift + 4);
                }
                else
                {
                    mask = (uint)((word >> 4) & 7UL);
                    packer.SkipBitsWithoutChecks(7);
                }
            }
            else
            {
                if (!packer.ReadBit())
                {
                    value = oldvalue;
                    return;
                }

                bool kindChanged = packer.ReadBit();
                kind = kindChanged ? (byte)packer.ReadBits(2) : GetKind(in oldvalue);
                mask = kind switch
                {
                    0 => (uint)packer.ReadBits(6),
                    1 => (uint)packer.ReadBits(7),
                    2 => (uint)packer.ReadBits(4),
                    _ => (uint)packer.ReadBits(3)
                };
            }

            if (kind == 0 || kind == 1)
            {
                var oldId = oldvalue.identityRpc.GetValueOrDefault();
                ulong netId = oldId.networkId.id.value;
                PlayerID scope = oldId.networkId.scope;
                uint sceneId = oldId.sceneId.id.value;
                uint rpcId = oldvalue.rpcId.value;
                PlayerID senderId = oldvalue.senderId;
                PlayerID? targetId = oldvalue.targetId;

                if ((mask & 1u) != 0)
                {
                    long diff = PackingIntegers.ZigzagDecode(DeltaPackInteger.ReadDiff64NoFlag(packer));
                    netId = (ulong)((long)netId + diff);
                }
                if ((mask & 2u) != 0)
                    scope = ReadPlayerChanged(scope, packer);
                if ((mask & 4u) != 0)
                {
                    int diff = PackingIntegers.ZigzagDecode((uint)DeltaPackInteger.ReadDiff32NoFlag(packer));
                    sceneId = (uint)(sceneId + diff);
                }
                if ((mask & 8u) != 0)
                {
                    int diff = PackingIntegers.ZigzagDecode((uint)DeltaPackInteger.ReadDiff32NoFlag(packer));
                    rpcId = (uint)(rpcId + diff);
                }
                if ((mask & 16u) != 0)
                    senderId = ReadPlayerChanged(senderId, packer);
                if ((mask & 32u) != 0)
                    targetId = ReadTargetChanged(targetId, packer);

                MinimalModuleHeader? modHeader = null;
                if (kind == 1)
                {
                    uint childId = oldvalue.moduleRpc.GetValueOrDefault().childId.value;
                    if ((mask & 64u) != 0)
                    {
                        int diff = PackingIntegers.ZigzagDecode((uint)DeltaPackInteger.ReadDiff32NoFlag(packer));
                        childId = (uint)(childId + diff);
                    }
                    modHeader = new MinimalModuleHeader { childId = new Size(childId) };
                }

                value = new UnionRPCHeader
                {
                    identityRpc = new MinimalIdentityHeader
                    {
                        networkId = new NetworkID(netId, scope),
                        sceneId = new SceneID((ushort)sceneId)
                    },
                    moduleRpc = modHeader,
                    staticRpc = null,
                    rpcId = new Size(rpcId),
                    senderId = senderId,
                    targetId = targetId
                };
                return;
            }

            if (kind == 2)
            {
                uint typeHash = oldvalue.staticRpc.GetValueOrDefault().typeHash;
                uint rpcId = oldvalue.rpcId.value;
                PlayerID senderId = oldvalue.senderId;
                PlayerID? targetId = oldvalue.targetId;

                if ((mask & 1u) != 0)
                {
                    int diff = PackingIntegers.ZigzagDecode((uint)DeltaPackInteger.ReadDiff32NoFlag(packer));
                    typeHash = (uint)(typeHash + diff);
                }
                if ((mask & 2u) != 0)
                {
                    int diff = PackingIntegers.ZigzagDecode((uint)DeltaPackInteger.ReadDiff32NoFlag(packer));
                    rpcId = (uint)(rpcId + diff);
                }
                if ((mask & 4u) != 0)
                    senderId = ReadPlayerChanged(senderId, packer);
                if ((mask & 8u) != 0)
                    targetId = ReadTargetChanged(targetId, packer);

                value = new UnionRPCHeader
                {
                    identityRpc = null,
                    moduleRpc = null,
                    staticRpc = new MinimalStaticHeader { typeHash = typeHash },
                    rpcId = new Size(rpcId),
                    senderId = senderId,
                    targetId = targetId
                };
                return;
            }

            // Fallback (kind == 3)
            MinimalIdentityHeader? fbId = null;
            MinimalModuleHeader? fbMod = null;
            MinimalStaticHeader? fbStat = null;
            if ((mask & 1u) != 0)
            {
                var tmp = default(MinimalIdentityHeader);
                Packer<MinimalIdentityHeader>.Read(packer, ref tmp);
                fbId = tmp;
            }
            if ((mask & 2u) != 0)
            {
                var tmp = default(MinimalModuleHeader);
                Packer<MinimalModuleHeader>.Read(packer, ref tmp);
                fbMod = tmp;
            }
            if ((mask & 4u) != 0)
            {
                var tmp = default(MinimalStaticHeader);
                Packer<MinimalStaticHeader>.Read(packer, ref tmp);
                fbStat = tmp;
            }
            Size fbRpcId = default;
            PlayerID fbSender = default;
            PlayerID? fbTarget = default;
            Packer<Size>.Read(packer, ref fbRpcId);
            Packer<PlayerID>.Read(packer, ref fbSender);
            Packer<PlayerID?>.Read(packer, ref fbTarget);
            value = new UnionRPCHeader
            {
                identityRpc = fbId,
                moduleRpc = fbMod,
                staticRpc = fbStat,
                rpcId = fbRpcId,
                senderId = fbSender,
                targetId = fbTarget
            };
        }
    }
}
