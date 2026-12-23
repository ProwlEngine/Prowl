using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class DeltaPackInteger
    {
        // Note: all internal/private helpers intentionally do NOT put BitPacker as parameter 0
        // with a matching serializer signature so Codegen never registers them as type codecs.

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteChangedDiff8(ulong zigzag, BitPacker packer)
        {
            ulong selector;
            byte payloadBits;
            if (zigzag < 4UL) { selector = 0; payloadBits = 2; }
            else if (zigzag < 16UL) { selector = 1; payloadBits = 4; }
            else if (zigzag < 64UL) { selector = 2; payloadBits = 6; }
            else { selector = 3; payloadBits = 8; }
            packer.WriteBits((zigzag << 3) | 1UL | (selector << 1), (byte)(payloadBits + 3));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool ReadChangedDiff8(out ulong diff, BitPacker packer)
        {
            const int widestBits = 3 + 8;
            if (packer.HasReadableBits(widestBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(widestBits);
                if ((word & 1) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    diff = 0;
                    return false;
                }

                int payloadBits = (((int)(word >> 1) & 3) + 1) << 1;
                diff = (word >> 3) & ((1UL << payloadBits) - 1);
                packer.SkipBitsWithoutChecks(3 + payloadBits);
                return true;
            }

            if (!packer.ReadBit())
            {
                diff = 0;
                return false;
            }

            int sel = (int)packer.ReadBits(2);
            diff = packer.ReadBits((byte)((sel + 1) << 1));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteChangedDiff16(ulong zigzag, BitPacker packer)
        {
            ulong selector;
            byte payloadBits;
            if (zigzag < 16UL) { selector = 0; payloadBits = 4; }
            else if (zigzag < 256UL) { selector = 1; payloadBits = 8; }
            else if (zigzag < 4096UL) { selector = 2; payloadBits = 12; }
            else { selector = 3; payloadBits = 16; }
            packer.WriteBits((zigzag << 3) | 1UL | (selector << 1), (byte)(payloadBits + 3));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool ReadChangedDiff16(out ulong diff, BitPacker packer)
        {
            const int widestBits = 3 + 16;
            if (packer.HasReadableBits(widestBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(widestBits);
                if ((word & 1) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    diff = 0;
                    return false;
                }

                int payloadBits = (((int)(word >> 1) & 3) + 1) << 2;
                diff = (word >> 3) & ((1UL << payloadBits) - 1);
                packer.SkipBitsWithoutChecks(3 + payloadBits);
                return true;
            }

            if (!packer.ReadBit())
            {
                diff = 0;
                return false;
            }

            int sel = (int)packer.ReadBits(2);
            diff = packer.ReadBits((byte)((sel + 1) << 2));
            return true;
        }

        // The 32-bit widths 4, 8, 16 and 32 as constants: every 32-bit field of every delta-packed struct
        // comes through here, and direct threshold comparisons avoid CLZ + table lookup.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteChangedDiff32(ulong zigzag, BitPacker packer)
        {
            ulong selector;
            byte payloadBits;
            if (zigzag < 16UL) { selector = 0; payloadBits = 4; }
            else if (zigzag < 256UL) { selector = 1; payloadBits = 8; }
            else if (zigzag < 65536UL) { selector = 2; payloadBits = 16; }
            else { selector = 3; payloadBits = 32; }
            packer.WriteBits((zigzag << 3) | 1UL | (selector << 1), (byte)(payloadBits + 3));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool ReadChangedDiff32(out ulong diff, BitPacker packer)
        {
            const int widestBits = 3 + 32;
            if (packer.HasReadableBits(widestBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(widestBits);
                if ((word & 1) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    diff = 0;
                    return false;
                }

                int payloadBits = 4 << ((int)(word >> 1) & 3);
                diff = (word >> 3) & ((1UL << payloadBits) - 1);
                packer.SkipBitsWithoutChecks(3 + payloadBits);
                return true;
            }

            if (!packer.ReadBit())
            {
                diff = 0;
                return false;
            }

            diff = packer.ReadBits((byte)(4 << (int)packer.ReadBits(2)));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void WriteChangedDiff64(ulong zigzag, BitPacker packer)
        {
            if (zigzag < 16UL)
            {
                packer.WriteBits((zigzag << 3) | 1UL, 7);
            }
            else if (zigzag < 256UL)
            {
                packer.WriteBits((zigzag << 3) | 3UL, 11);
            }
            else if (zigzag < 16777216UL)
            {
                packer.WriteBits((zigzag << 3) | 5UL, 27);
            }
            else
            {
                packer.WriteBits((zigzag << 3) | 7UL, 64);
                packer.WriteBits(zigzag >> 61, 3);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool ReadChangedDiff64(out ulong diff, BitPacker packer)
        {
            // Buckets 0, 1, 2 fit in 3 + 24 = 27 bits; handle unchanged and 99%+ of 64-bit deltas in 1 peek.
            const int fastPeekBits = 3 + 24;
            if (packer.HasReadableBits(fastPeekBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(fastPeekBits);
                if ((word & 1) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    diff = 0;
                    return false;
                }

                int selector = (int)(word >> 1) & 3;
                if (selector == 0)
                {
                    diff = (word >> 3) & 0xFUL;
                    packer.SkipBitsWithoutChecks(7);
                    return true;
                }
                if (selector == 1)
                {
                    diff = (word >> 3) & 0xFFUL;
                    packer.SkipBitsWithoutChecks(11);
                    return true;
                }
                if (selector == 2)
                {
                    diff = (word >> 3) & 0xFFFFFFUL;
                    packer.SkipBitsWithoutChecks(27);
                    return true;
                }

                packer.SkipBitsWithoutChecks(3);
                diff = packer.ReadBits(64);
                return true;
            }

            if (!packer.ReadBit())
            {
                diff = 0;
                return false;
            }

            int sel = (int)packer.ReadBits(2);
            byte payloadBits = sel switch { 0 => 4, 1 => 8, 2 => 24, _ => 64 };
            diff = packer.ReadBits(payloadBits);
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteDiff32NoFlag(ulong zigzag, BitPacker packer)
        {
            ulong selector;
            byte payloadBits;
            if (zigzag < 16UL) { selector = 0; payloadBits = 4; }
            else if (zigzag < 256UL) { selector = 1; payloadBits = 8; }
            else if (zigzag < 65536UL) { selector = 2; payloadBits = 16; }
            else { selector = 3; payloadBits = 32; }
            packer.WriteBits((zigzag << 2) | selector, (byte)(payloadBits + 2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong ReadDiff32NoFlag(BitPacker packer, byte _unused = 0)
        {
            const int widestBits = 2 + 32;
            if (packer.HasReadableBits(widestBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(widestBits);
                int payloadBits = 4 << ((int)word & 3);
                packer.SkipBitsWithoutChecks(2 + payloadBits);
                return (word >> 2) & ((1UL << payloadBits) - 1);
            }

            return packer.ReadBits((byte)(4 << (int)packer.ReadBits(2)));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteDiff64NoFlag(ulong zigzag, BitPacker packer)
        {
            if (zigzag < 16UL)
            {
                packer.WriteBits(zigzag << 2, 6);
            }
            else if (zigzag < 256UL)
            {
                packer.WriteBits((zigzag << 2) | 1UL, 10);
            }
            else if (zigzag < 16777216UL)
            {
                packer.WriteBits((zigzag << 2) | 2UL, 26);
            }
            else
            {
                packer.WriteBits((zigzag << 2) | 3UL, 64);
                packer.WriteBits(zigzag >> 62, 2);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static ulong ReadDiff64NoFlag(BitPacker packer, byte _unused = 0)
        {
            const int fastPeekBits = 2 + 24;
            if (packer.HasReadableBits(fastPeekBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(fastPeekBits);
                int selector = (int)word & 3;
                if (selector == 0)
                {
                    packer.SkipBitsWithoutChecks(6);
                    return (word >> 2) & 0xFUL;
                }
                if (selector == 1)
                {
                    packer.SkipBitsWithoutChecks(10);
                    return (word >> 2) & 0xFFUL;
                }
                if (selector == 2)
                {
                    packer.SkipBitsWithoutChecks(26);
                    return (word >> 2) & 0xFFFFFFUL;
                }

                packer.SkipBitsWithoutChecks(2);
                return packer.ReadBits(64);
            }

            int sel = (int)packer.ReadBits(2);
            byte payloadBits = sel switch { 0 => 4, 1 => 8, 2 => 24, _ => 64 };
            return packer.ReadBits(payloadBits);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteBool(BitPacker packer, bool oldvalue, bool newvalue)
        {
            bool hasChanged = oldvalue != newvalue;
            packer.WriteBit(hasChanged);
            return hasChanged;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadBool(BitPacker packer, bool oldvalue, ref bool value)
        {
            bool hasChanged = packer.ReadBit();
            value = hasChanged ? !oldvalue : oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteInt8(BitPacker packer, sbyte oldvalue, sbyte newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff8(PackingIntegers.ZigzagEncode((sbyte)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadInt8(BitPacker packer, sbyte oldvalue, ref sbyte value)
        {
            if (ReadChangedDiff8(out ulong zigzag, packer))
            {
                sbyte diff = PackingIntegers.ZigzagDecode((byte)zigzag);
                value = (sbyte)(oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteUInt8(BitPacker packer, byte oldvalue, byte newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff8(PackingIntegers.ZigzagEncode((sbyte)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadUInt8(BitPacker packer, byte oldvalue, ref byte value)
        {
            if (ReadChangedDiff8(out ulong zigzag, packer))
            {
                sbyte diff = PackingIntegers.ZigzagDecode((byte)zigzag);
                value = (byte)(oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteInt16(BitPacker packer, short oldvalue, short newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff16(PackingIntegers.ZigzagEncode((short)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadInt16(BitPacker packer, short oldvalue, ref short value)
        {
            if (ReadChangedDiff16(out ulong zigzag, packer))
            {
                short diff = PackingIntegers.ZigzagDecode((ushort)zigzag);
                value = (short)(oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteUInt16(BitPacker packer, ushort oldvalue, ushort newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff16(PackingIntegers.ZigzagEncode((short)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadUInt16(BitPacker packer, ushort oldvalue, ref ushort value)
        {
            if (ReadChangedDiff16(out ulong zigzag, packer))
            {
                short diff = PackingIntegers.ZigzagDecode((ushort)zigzag);
                value = (ushort)(oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteInt32(BitPacker packer, int oldvalue, int newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff32(PackingIntegers.ZigzagEncode(newvalue - oldvalue), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadInt32(BitPacker packer, int oldvalue, ref int value)
        {
            if (ReadChangedDiff32(out ulong zigzag, packer))
            {
                int diff = PackingIntegers.ZigzagDecode((uint)zigzag);
                value = oldvalue + diff;
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteUInt32(BitPacker packer, uint oldvalue, uint newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff32(PackingIntegers.ZigzagEncode((int)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadUInt32(BitPacker packer, uint oldvalue, ref uint value)
        {
            if (ReadChangedDiff32(out ulong zigzag, packer))
            {
                int diff = PackingIntegers.ZigzagDecode((uint)zigzag);
                value = (uint)(oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteInt64(BitPacker packer, long oldvalue, long newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff64(PackingIntegers.ZigzagEncode(newvalue - oldvalue), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadInt64(BitPacker packer, long oldvalue, ref long value)
        {
            if (ReadChangedDiff64(out ulong zigzag, packer))
            {
                long diff = PackingIntegers.ZigzagDecode(zigzag);
                value = oldvalue + diff;
            }
            else value = oldvalue;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteUInt64(BitPacker packer, ulong oldvalue, ulong newvalue)
        {
            if (oldvalue == newvalue)
            {
                packer.WriteBit(false);
                return false;
            }

            WriteChangedDiff64(PackingIntegers.ZigzagEncode((long)(newvalue - oldvalue)), packer);
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadUInt64(BitPacker packer, ulong oldvalue, ref ulong value)
        {
            if (ReadChangedDiff64(out ulong zigzag, packer))
            {
                long diff = PackingIntegers.ZigzagDecode(zigzag);
                value = (ulong)((long)oldvalue + diff);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        public static bool WriteUInt32(BitPacker packer, PackedUInt oldvalue, PackedUInt newvalue)
        {
            return WriteUInt32(packer, oldvalue.value, newvalue.value);
        }

        [UsedByIL]
        public static void ReadUInt32(BitPacker packer, PackedUInt oldvalue, ref PackedUInt value)
        {
            ReadUInt32(packer, oldvalue.value, ref value.value);
        }

        [UsedByIL]
        public static bool WriteInt64(BitPacker packer, PackedLong oldvalue, PackedLong newvalue)
        {
            return WriteInt64(packer, oldvalue.value, newvalue.value);
        }

        [UsedByIL]
        public static void ReadInt64(BitPacker packer, PackedLong oldvalue, ref PackedLong value)
        {
            ReadInt64(packer, oldvalue.value, ref value.value);
        }

        [UsedByIL]
        public static bool WriteIndex(BitPacker packer, Size oldvalue, Size newvalue)
        {
            return WriteUInt32(packer, oldvalue.value, newvalue.value);
        }

        [UsedByIL]
        public static void ReadIndex(BitPacker packer, Size oldvalue, ref Size value)
        {
            ReadUInt32(packer, oldvalue.value, ref value.value);
        }

        [UsedByIL]
        public static bool WriteUInt64(BitPacker packer, PackedULong oldvalue, PackedULong newvalue)
        {
            return WriteUInt64(packer, oldvalue.value, newvalue.value);
        }

        [UsedByIL]
        public static void ReadUInt64(BitPacker packer, PackedULong oldvalue, ref PackedULong value)
        {
            ReadUInt64(packer, oldvalue.value, ref value.value);
        }

        [UsedByIL]
        public static bool WriteUInt16(BitPacker packer, PackedUShort oldvalue, PackedUShort newvalue)
        {
            return WriteUInt16(packer, oldvalue.value, newvalue.value);
        }

        [UsedByIL]
        public static void ReadUInt16(BitPacker packer, PackedUShort oldvalue, ref PackedUShort value)
        {
            ReadUInt16(packer, oldvalue.value, ref value.value);
        }
    }
}
