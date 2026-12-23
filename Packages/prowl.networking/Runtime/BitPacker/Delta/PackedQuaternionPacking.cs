using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class PackedQuaternionPacking
    {
        [UsedByIL]
        private static void Write(BitPacker packer, PackedQuaternion value)
        {
            int k = value.DerivedIndex();
            if (k >= 0)
            {
                ulong header = 1UL | ((ulong)k << 1) | (value.Get(k) < 0 ? 8UL : 0UL);
                packer.WriteBits(header, 4);
            }
            else
            {
                packer.WriteBit(false);
            }

            if (k != 0) NormalizedFloatPacking.WriteRaw(value.x.value, packer);
            if (k != 1) NormalizedFloatPacking.WriteRaw(value.y.value, packer);
            if (k != 2) NormalizedFloatPacking.WriteRaw(value.z.value, packer);
            if (k != 3) NormalizedFloatPacking.WriteRaw(value.w.value, packer);
        }

        [UsedByIL]
        private static void Read(BitPacker packer, ref PackedQuaternion value)
        {
            int k = -1;
            bool negative = false;
            if (packer.HasReadableBits(4))
            {
                ulong header = packer.PeekBitsWithoutChecks(4);
                if ((header & 1UL) != 0)
                {
                    k = (int)((header >> 1) & 3UL);
                    negative = (header & 8UL) != 0;
                    packer.SkipBitsWithoutChecks(4);
                }
                else
                {
                    packer.SkipBitsWithoutChecks(1);
                }
            }
            else if (packer.ReadBit())
            {
                ulong meta = packer.ReadBits(3);
                k = (int)(meta & 3UL);
                negative = (meta & 4UL) != 0;
            }

            value.x.value = k != 0 ? NormalizedFloatPacking.ReadRaw(packer) : 0;
            value.y.value = k != 1 ? NormalizedFloatPacking.ReadRaw(packer) : 0;
            value.z.value = k != 2 ? NormalizedFloatPacking.ReadRaw(packer) : 0;
            value.w.value = k != 3 ? NormalizedFloatPacking.ReadRaw(packer) : 0;

            if (k >= 0)
            {
                long d = value.DeriveAt(k);
                value.Set(k, negative ? -d : d);
            }
        }

        [UsedByIL]
        private static bool WriteDelta(BitPacker packer, PackedQuaternion oldvalue, PackedQuaternion newvalue)
        {
            if (oldvalue.x.value == newvalue.x.value &&
                oldvalue.y.value == newvalue.y.value &&
                oldvalue.z.value == newvalue.z.value &&
                oldvalue.w.value == newvalue.w.value)
            {
                packer.WriteBit(false);
                return false;
            }

            int k = newvalue.DerivedIndex();
            if (k >= 0)
            {
                ulong header = 3UL | ((ulong)k << 2) | (newvalue.Get(k) < 0 ? 16UL : 0UL);
                packer.WriteBits(header, 5);
            }
            else
            {
                packer.WriteBits(1UL, 2);
            }

            if (k != 0) NormalizedFloatPacking.WriteDeltaRaw(oldvalue.x.value, newvalue.x.value, packer);
            if (k != 1) NormalizedFloatPacking.WriteDeltaRaw(oldvalue.y.value, newvalue.y.value, packer);
            if (k != 2) NormalizedFloatPacking.WriteDeltaRaw(oldvalue.z.value, newvalue.z.value, packer);
            if (k != 3) NormalizedFloatPacking.WriteDeltaRaw(oldvalue.w.value, newvalue.w.value, packer);

            return true;
        }

        [UsedByIL]
        private static void ReadDelta(BitPacker packer, PackedQuaternion oldvalue, ref PackedQuaternion value)
        {
            int k = -1;
            bool negative = false;
            if (packer.HasReadableBits(5))
            {
                ulong header = packer.PeekBitsWithoutChecks(5);
                if ((header & 1UL) == 0)
                {
                    packer.SkipBitsWithoutChecks(1);
                    value = oldvalue;
                    return;
                }

                if ((header & 2UL) != 0)
                {
                    k = (int)((header >> 2) & 3UL);
                    negative = (header & 16UL) != 0;
                    packer.SkipBitsWithoutChecks(5);
                }
                else
                {
                    packer.SkipBitsWithoutChecks(2);
                }
            }
            else
            {
                if (!packer.ReadBit())
                {
                    value = oldvalue;
                    return;
                }

                if (packer.ReadBit())
                {
                    ulong meta = packer.ReadBits(3);
                    k = (int)(meta & 3UL);
                    negative = (meta & 4UL) != 0;
                }
            }

            value.x.value = k != 0 ? NormalizedFloatPacking.ReadDeltaRaw(oldvalue.x.value, packer) : 0;
            value.y.value = k != 1 ? NormalizedFloatPacking.ReadDeltaRaw(oldvalue.y.value, packer) : 0;
            value.z.value = k != 2 ? NormalizedFloatPacking.ReadDeltaRaw(oldvalue.z.value, packer) : 0;
            value.w.value = k != 3 ? NormalizedFloatPacking.ReadDeltaRaw(oldvalue.w.value, packer) : 0;

            if (k >= 0)
            {
                long d = value.DeriveAt(k);
                value.Set(k, negative ? -d : d);
            }
        }
    }
}
