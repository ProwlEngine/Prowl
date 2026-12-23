using Prowl.Runtime;
﻿using System.Runtime.CompilerServices;

namespace Prowl.Networking.Packing
{
    public static class PackNullables
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool WriteDeltaNullable<T>(BitPacker packer, T? oldvalue, T? newvalue) where T : struct
        {
            bool oldHas = oldvalue.HasValue;
            bool newHas = newvalue.HasValue;

            if (!oldHas && !newHas)
            {
                packer.WriteBit(false);
                return false;
            }

            if (oldHas != newHas)
            {
                // changed = true (bit 0), hasValue changed = true (bit 1)
                packer.WriteBits(0b11UL, 2);
                if (newHas)
                    DeltaPacker<T>.Write(packer, default, newvalue.GetValueOrDefault());
                return true;
            }

            // Both have values: changed bit depends on inner value delta
            int flagPos = packer.AdvanceBits(2);
            bool hasChanged = DeltaPacker<T>.Write(packer, oldvalue.GetValueOrDefault(), newvalue.GetValueOrDefault());

            if (hasChanged)
            {
                // bit 0 = 1 (changed), bit 1 = 0 (hasValue unchanged)
                packer.WriteAt(flagPos, true);
                packer.WriteAt(flagPos + 1, false);
                return true;
            }

            packer.WriteAt(flagPos, false);
            packer.SetBitPosition(flagPos + 1);
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ReadDeltaNullable<T>(BitPacker packer, T? oldvalue, ref T? value) where T : struct
        {
            if (!packer.ReadBit())
            {
                value = RuntimeHelpers.IsReferenceOrContainsReferences<T>()
                    ? Packer.Copy(oldvalue)
                    : oldvalue;
                return;
            }

            bool hasValue = default;
            T readValue = default;

            DeltaPackInteger.ReadBool(packer, oldvalue.HasValue, ref hasValue);

            if (hasValue)
            {
                DeltaPacker<T>.Read(packer, oldvalue.GetValueOrDefault(), ref readValue);
                value = readValue;
            }
            else
            {
                value = null;
            }
        }

        public static void WriteNullable<T>(BitPacker packer, T? value) where T : struct
        {
            if (!value.HasValue)
            {
                packer.WriteBit(false);
                return;
            }

            packer.WriteBit(true);
            Packer<T>.Write(packer, value.Value);
        }

        public static void ReadNullable<T>(BitPacker packer, ref T? value) where T : struct
        {
            if (!packer.ReadBit())
            {
                value = null;
                return;
            }

            T val = default;
            Packer<T>.Read(packer, ref val);
            value = val;
        }
    }
}
