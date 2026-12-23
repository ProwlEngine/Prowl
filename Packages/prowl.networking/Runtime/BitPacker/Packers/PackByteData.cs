using System;
using Prowl.Networking.Modules;
using Prowl.Networking.Transports;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class PackByteData
    {
        [UsedByIL]
        public static void Write(this BitPacker packer, ByteData data)
        {
            Packer<Size>.Write(packer, data.length);
            packer.WriteBytes(data.span);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref ByteData data)
        {
            Size length = default;
            Packer<Size>.Read(packer, ref length);

            if (length.value == 0)
            {
                data = new ByteData(Array.Empty<byte>(), 0, 0);
                return;
            }

            int byteLength = DeserializationLimits.ValidateByteLength(packer, length.value);
            byte[] buffer = new byte[byteLength];
            packer.ReadBytes(buffer);
            data = new ByteData(buffer, 0, (int)length.value);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, BitPacker data)
        {
            if (data == null)
            {
                Write(packer, new ByteData());
                return;
            }

            Write(packer, data.ToByteData());
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref BitPacker data)
        {
            Size length = default;
            Packer<Size>.Read(packer, ref length);
            int byteLength = DeserializationLimits.ValidateByteLength(packer, length.value);

            if (data == null)
                data = BitPackerPool.Get();
            else data.ResetPositionAndMode(false);

            var dest = data.GetSpan(byteLength);
            packer.ReadBytes(dest);
            data.AdvanceBytes(byteLength);
            data.ResetPositionAndMode(true);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, BitPackerWithLength data)
        {
            Write(packer, data.packer.ToByteData());
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref BitPackerWithLength data)
        {
            Size length = default;
            Packer<Size>.Read(packer, ref length);
            int byteLength = DeserializationLimits.ValidateByteLength(packer, length.value);

            var dataPacker = BitPackerPool.Get();
            var span = dataPacker.GetSpan(byteLength);
            packer.ReadBytes(span);
            dataPacker.AdvanceBytes(byteLength);
            dataPacker.ResetPositionAndMode(true);

            data = new BitPackerWithLength(length, dataPacker);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, BitData data)
        {
            Packer<Size>.Write(packer, data.bitLength);
            packer.WriteBitDataWithoutConsumingIt(data);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref BitData data)
        {
            Size length = default;
            Packer<Size>.Read(packer, ref length);
            int lengthInt = DeserializationLimits.ValidateBitLength(packer, length.value);
            int origin = packer.AdvanceBits(lengthInt);
            data = new BitData(packer, origin, lengthInt);
        }

        [UsedByIL]
        public static bool WriteDelta(this BitPacker packer, BitData oldValue, BitData newValue)
        {
            Write(packer, newValue);
            return true;
        }

        [UsedByIL]
        public static void ReadDelta(this BitPacker packer, BitData oldValue, ref BitData newValue)
        {
            Read(packer, ref newValue);
        }

        [UsedByIL]
        public static bool WriteDelta(this BitPacker packer, BitPacker oldValue, BitPacker newValue)
        {
            Write(packer, newValue);
            return true;
        }

        [UsedByIL]
        public static void ReadDelta(this BitPacker packer, BitPacker oldValue, ref BitPacker newValue)
        {
            Read(packer, ref newValue);
        }
    }
}
