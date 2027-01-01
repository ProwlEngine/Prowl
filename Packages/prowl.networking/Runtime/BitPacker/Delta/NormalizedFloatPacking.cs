using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class NormalizedFloatPacking
    {
        // NormalizedFloat.BIT_RESOLUTION == 11 -> Ceil(Log2(11)) == 4 prefix bits.
        private const byte PREFIX_BITS = 4;
        private const ulong PREFIX_MASK = (1UL << PREFIX_BITS) - 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void WriteRaw(long rawValue, BitPacker packer)
        {
            ulong zigzag = PackingIntegers.ZigzagEncode(rawValue);
            if (zigzag == 0)
            {
                packer.WriteBits(0UL, PREFIX_BITS);
                return;
            }

            byte bitCount = (byte)(64 - PackingIntegers.CountLeadingZeroBits(zigzag));
            packer.WriteBits(bitCount | (zigzag << PREFIX_BITS), (byte)(PREFIX_BITS + bitCount));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long ReadRaw(BitPacker packer, byte _unused = 0)
        {
            const int maxWireBits = PREFIX_BITS + 15;
            if (packer.HasReadableBits(maxWireBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(maxWireBits);
                byte bitCount = (byte)(word & PREFIX_MASK);
                if (bitCount == 0)
                {
                    packer.SkipBitsWithoutChecks(PREFIX_BITS);
                    return 0;
                }

                ulong zigzag = (word >> PREFIX_BITS) & ((1UL << bitCount) - 1);
                packer.SkipBitsWithoutChecks(PREFIX_BITS + bitCount);
                return PackingIntegers.ZigzagDecode(zigzag);
            }

            byte bc = (byte)packer.ReadBits(PREFIX_BITS);
            if (bc == 0)
                return 0;
            return PackingIntegers.ZigzagDecode(packer.ReadBits(bc));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool WriteDeltaRaw(long oldVal, long newVal, BitPacker packer)
        {
            long delta = newVal - oldVal;
            if (delta == 0)
            {
                packer.WriteBit(false);
                return false;
            }

            ulong zigzag = PackingIntegers.ZigzagEncode(delta);
            byte bitCount = (byte)(64 - PackingIntegers.CountLeadingZeroBits(zigzag));
            packer.WriteBits(1UL | ((ulong)bitCount << 1) | (zigzag << (1 + PREFIX_BITS)),
                (byte)(1 + PREFIX_BITS + bitCount));
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long ReadDeltaRaw(long oldVal, BitPacker packer)
        {
            const int maxWireBits = 1 + PREFIX_BITS + 15;
            if (packer.HasReadableBits(maxWireBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(maxWireBits);
                if ((word & 1UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    return oldVal;
                }

                byte bitCount = (byte)((word >> 1) & PREFIX_MASK);
                if (bitCount == 0)
                {
                    packer.SkipBitsWithoutChecks(1 + PREFIX_BITS);
                    return oldVal;
                }

                ulong zigzag = (word >> (1 + PREFIX_BITS)) & ((1UL << bitCount) - 1);
                packer.SkipBitsWithoutChecks(1 + PREFIX_BITS + bitCount);
                return oldVal + PackingIntegers.ZigzagDecode(zigzag);
            }

            if (!packer.ReadBit())
                return oldVal;

            byte bc = (byte)packer.ReadBits(PREFIX_BITS);
            if (bc == 0)
                return oldVal;
            return oldVal + PackingIntegers.ZigzagDecode(packer.ReadBits(bc));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteHalf(BitPacker packer, NormalizedFloat value)
        {
            WriteRaw(value.value, packer);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadHalf(BitPacker packer, ref NormalizedFloat value)
        {
            value.value = ReadRaw(packer);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool WriteAngle(BitPacker packer, NormalizedFloat oldvalue, NormalizedFloat newvalue)
        {
            return WriteDeltaRaw(oldvalue.value, newvalue.value, packer);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ReadAngle(BitPacker packer, NormalizedFloat oldvalue, ref NormalizedFloat value)
        {
            value.value = ReadDeltaRaw(oldvalue.value, packer);
        }
    }
}
