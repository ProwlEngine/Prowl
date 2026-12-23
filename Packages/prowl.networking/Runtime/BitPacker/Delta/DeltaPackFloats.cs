using System;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class DeltaPackFloats
    {
        [UsedByIL]
        private static void WriteHalf(BitPacker packer, Half value)
        {
            Packer<ushort>.Write(packer, BitConverter.HalfToUInt16Bits(value));
        }

        [UsedByIL]
        private static void ReadHalf(BitPacker packer, ref Half value)
        {
            ushort rawValue = default;
            Packer<ushort>.Read(packer, ref rawValue);
            value = BitConverter.UInt16BitsToHalf(rawValue);
        }

        [UsedByIL]
        private static void WriteCompressedFloat(BitPacker packer, CompressedFloat value)
        {
            Packer<PackedInt>.Write(packer, value.rounded);
        }

        [UsedByIL]
        private static void ReadCompressedFloat(BitPacker packer, ref CompressedFloat value)
        {
            PackedInt val = default;
            Packer<PackedInt>.Read(packer, ref val);
            value = new CompressedFloat(val.value);
        }

        [UsedByIL]
        private static bool WriteHalf(BitPacker packer, Half oldvalue, Half newvalue)
        {
            return DeltaPacker<ushort>.Write(packer, BitConverter.HalfToUInt16Bits(oldvalue), BitConverter.HalfToUInt16Bits(newvalue));
        }

        [UsedByIL]
        private static void ReadHalf(BitPacker packer, Half oldvalue, ref Half value)
        {
            ushort newValue = default;
            DeltaPacker<ushort>.Read(packer, BitConverter.HalfToUInt16Bits(oldvalue), ref newValue);
            value = BitConverter.UInt16BitsToHalf(newValue);
        }

        [UsedByIL]
        private static unsafe bool WriteDouble(BitPacker packer, double oldvalue, double newvalue)
        {
            ulong oldBits = *(ulong*)&oldvalue;
            ulong newBits = *(ulong*)&newvalue;

            if (newBits == oldBits)
            {
                packer.WriteBit(false);
                return false;
            }

            ulong zigzag = PackingIntegers.ZigzagEncode((long)(newBits - oldBits));
            int bitCount = 64 - PackingIntegers.CountLeadingZeroBits(zigzag);
            ulong prefix = 1UL | ((ulong)(uint)(bitCount - 1) << 1);
            if (bitCount <= 57)
            {
                packer.WriteBits(prefix | (zigzag << 7), (byte)(bitCount + 7));
            }
            else
            {
                packer.WriteBits(prefix | (zigzag << 7), 64);
                packer.WriteBits(zigzag >> 57, (byte)(bitCount - 57));
            }
            return true;
        }

        [UsedByIL]
        private static unsafe void ReadDouble(BitPacker packer, double oldvalue, ref double value)
        {
            if (packer.HasReadableBits(64))
            {
                ulong word = packer.PeekBitsWithoutChecks(64);
                if ((word & 1UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    value = oldvalue;
                    return;
                }

                int bitCount = (int)((word >> 1) & 63UL) + 1;
                ulong zigzag;
                if (bitCount <= 57)
                {
                    zigzag = (word >> 7) & ((1UL << bitCount) - 1);
                    packer.SkipBitsWithoutChecks(bitCount + 7);
                }
                else
                {
                    packer.SkipBitsWithoutChecks(7);
                    zigzag = packer.ReadBits((byte)bitCount);
                }

                ulong diff = (ulong)PackingIntegers.ZigzagDecode(zigzag);
                ulong newBits = *(ulong*)&oldvalue + diff;
                value = *(double*)&newBits;
                return;
            }

            if (packer.ReadBit())
            {
                int bitCount = (int)packer.ReadBits(6) + 1;
                ulong zigzag = packer.ReadBits((byte)bitCount);
                ulong diff = (ulong)PackingIntegers.ZigzagDecode(zigzag);
                ulong oldBits = *(ulong*)&oldvalue;
                ulong newBits = oldBits + diff;
                value = *(double*)&newBits;
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteSingle(BitPacker packer, CompressedFloat oldvalue, CompressedFloat newvalue)
        {
            int delta = newvalue.rounded - oldvalue.rounded;

            if (delta == 0)
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            PackingIntegers.Write(packer, (PackedInt)delta);
            return true;
        }

        [UsedByIL]
        private static void ReadSingle(BitPacker packer, CompressedFloat oldvalue, ref CompressedFloat value)
        {
            if (packer.ReadBit())
            {
                PackedInt packed = default;
                PackingIntegers.Read(packer, ref packed);
                value = new CompressedFloat(oldvalue.rounded + packed.value);
            }
            else value = oldvalue;
        }
    }
}
