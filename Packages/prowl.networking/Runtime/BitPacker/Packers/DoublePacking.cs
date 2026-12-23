using System;
using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class DoublePacking
    {
        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, double data)
        {
            packer.WriteBits((ulong)BitConverter.DoubleToInt64Bits(data), 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref double data)
        {
            data = BitConverter.Int64BitsToDouble((long)packer.ReadBits(64));
        }
    }
}
