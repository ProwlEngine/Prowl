using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class FloatPacking
    {
        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, float data)
        {
            ulong bits = *(uint*)&data;
            packer.WriteBits(bits, 32);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref float data)
        {
            ulong bits = packer.ReadBits(32);
            data = *(float*)&bits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe bool WriteSingle(BitPacker packer, float oldvalue, float newvalue)
        {
            uint newbits = *(uint*)&newvalue;
            uint oldbits = *(uint*)&oldvalue;

            if (newbits == oldbits)
            {
                packer.WriteBit(false);
                return false;
            }

            uint zigzag = PackingIntegers.ZigzagEncode((int)(newbits - oldbits));
            int bitCount = 32 - PackingIntegers.CountLeadingZeroBits32(zigzag);
            packer.WriteBits(1UL | ((ulong)(uint)(bitCount - 1) << 1) | ((ulong)zigzag << 6), (byte)(bitCount + 6));
            return true;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static unsafe void ReadSingle(BitPacker packer, float oldvalue, ref float value)
        {
            const int widestBits = 38;
            if (packer.HasReadableBits(widestBits))
            {
                ulong word = packer.PeekBitsWithoutChecks(widestBits);
                if ((word & 1UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    value = oldvalue;
                    return;
                }

                int bitCount = (int)((word >> 1) & 31UL) + 1;
                uint zigzag = (uint)((word >> 6) & ((1UL << bitCount) - 1));
                packer.SkipBitsWithoutChecks(bitCount + 6);
                uint diff = (uint)PackingIntegers.ZigzagDecode(zigzag);
                uint newbits = *(uint*)&oldvalue + diff;
                value = *(float*)&newbits;
                return;
            }

            if (!packer.ReadBit())
            {
                value = oldvalue;
                return;
            }

            int bc = (int)packer.ReadBits(5) + 1;
            uint zz = (uint)packer.ReadBits((byte)bc);
            uint d = (uint)PackingIntegers.ZigzagDecode(zz);
            uint nb = *(uint*)&oldvalue + d;
            value = *(float*)&nb;
        }
    }
}
