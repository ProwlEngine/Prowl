using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Packing
{
    public static class BitPackerEngineExtensions
    {
        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, ForceMode value)
        {
            packer.WriteBits((ulong)(uint)value, 3);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref ForceMode value)
        {
            value = (ForceMode)(int)packer.ReadBits(3);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LayerMask value)
        {
            packer.Write(value.Mask);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LayerMask value)
        {
            uint val = default;
            packer.Read(ref val);
            value = LayerMask.FromMask(val);
        }

        [UsedByIL]
        public static unsafe void Write(this BitPacker packer, Float2 value)
        {
            var x = value.X;
            var y = value.Y;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;

            ulong xyBits = ((ulong)xbits << 32) | ybits;

            packer.EnsureBitsExist(64);
            packer.WriteBitsWithoutChecks(xyBits, 64);
        }

        [UsedByIL]
        public static unsafe void Read(this BitPacker packer, ref Float2 value)
        {
            ulong xyBits = packer.ReadBits(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);

            value.X = *(float*)&xbits;
            value.Y = *(float*)&ybits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Ray value)
        {
            packer.Write(value.Origin);
            packer.Write(value.Direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Ray value)
        {
            Float3 origin = default;
            Float3 direction = default;

            packer.Read(ref origin);
            packer.Read(ref direction);

            value = new Ray(origin, direction);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Float3 value)
        {
            var x = value.X;
            var y = value.Y;
            var z = value.Z;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;

            ulong xyBits = ((ulong)xbits << 32) | ybits;

            packer.EnsureBitsExist(64 + 32);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zbits, 32);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Float3 value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 96);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zbits = packer.ReadBitsCore(32);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);

            value.X = *(float*)&xbits;
            value.Y = *(float*)&ybits;
            value.Z = *(float*)&zbits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Float4 value)
        {
            var x = value.X;
            var y = value.Y;
            var z = value.Z;
            var w = value.W;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;
            uint wbits = *(uint*)&w;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong zwBits = ((ulong)zbits << 32) | wbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zwBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Float4 value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zwBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint zbits = (uint)(zwBits >> 32);
            uint wbits = (uint)(zwBits & 0xFFFFFFFF);

            value.X = *(float*)&xbits;
            value.Y = *(float*)&ybits;
            value.Z = *(float*)&zbits;
            value.W = *(float*)&wbits;
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Int2 value)
        {
            ulong xyBits = ((ulong)(uint)value.Y << 32) | (uint)value.X;
            packer.EnsureBitsExist(64);
            packer.WriteBitsWithoutChecks(xyBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Int2 value)
        {
            ulong xyBits = packer.ReadBits(64);
            value = new Int2((int)(uint)xyBits, (int)(uint)(xyBits >> 32));
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, Int3 value)
        {
            ulong xyBits = ((ulong)(uint)value.Y << 32) | (uint)value.X;
            packer.EnsureBitsExist(96);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks((uint)value.Z, 32);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref Int3 value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 96);
            ulong xyBits = packer.ReadBitsCore(64);
            uint z = (uint)packer.ReadBitsCore(32);
            value = new Int3((int)(uint)xyBits, (int)(uint)(xyBits >> 32), (int)z);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Write(this BitPacker packer, Quaternion value)
        {
            var x = value.X;
            var y = value.Y;
            var z = value.Z;
            var w = value.W;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint zbits = *(uint*)&z;
            uint wbits = *(uint*)&w;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong zwBits = ((ulong)zbits << 32) | wbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(zwBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Quaternion value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong zwBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint zbits = (uint)(zwBits >> 32);
            uint wbits = (uint)(zwBits & 0xFFFFFFFF);

            value.X = *(float*)&xbits;
            value.Y = *(float*)&ybits;
            value.Z = *(float*)&zbits;
            value.W = *(float*)&wbits;
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, Color32 value)
        {
            uint packed = ((uint)value.R << 24) | ((uint)value.G << 16) | ((uint)value.B << 8) | value.A;

            packer.EnsureBitsExist(32);
            packer.WriteBitsWithoutChecks(packed, 32);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Color32 value)
        {
            uint packed = (uint)packer.ReadBits(32);

            value = new Color32(
                (byte)(packed >> 24),
                (byte)(packed >> 16),
                (byte)(packed >> 8),
                (byte)packed
            );
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, Color value)
        {
            Color32 color32 = value;
            packer.Write(color32);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref Color value)
        {
            Color32 color32 = default;
            packer.Read(ref color32);
            value = color32;
        }

        [UsedByIL]
        public static unsafe void Write(this BitPacker packer, Rect value)
        {
            var x = value.Min.X;
            var y = value.Min.Y;
            var w = value.Max.X;
            var h = value.Max.Y;

            uint xbits = *(uint*)&x;
            uint ybits = *(uint*)&y;
            uint wbits = *(uint*)&w;
            uint hbits = *(uint*)&h;

            ulong xyBits = ((ulong)xbits << 32) | ybits;
            ulong whBits = ((ulong)wbits << 32) | hbits;

            packer.EnsureBitsExist(128);
            packer.WriteBitsWithoutChecks(xyBits, 64);
            packer.WriteBitsWithoutChecks(whBits, 64);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe void Read(this BitPacker packer, ref Rect value)
        {
            packer.EnsureReadableBits(packer.positionInBits, 128);
            ulong xyBits = packer.ReadBitsCore(64);
            ulong whBits = packer.ReadBitsCore(64);

            uint xbits = (uint)(xyBits >> 32);
            uint ybits = (uint)(xyBits & 0xFFFFFFFF);
            uint wbits = (uint)(whBits >> 32);
            uint hbits = (uint)(whBits & 0xFFFFFFFF);

            value = new Rect(*(float*)&xbits, *(float*)&ybits, *(float*)&wbits, *(float*)&hbits);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, AABB value)
        {
            packer.Write(value.Center);
            packer.Write(value.Size);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref AABB value)
        {
            Float3 center = default;
            Float3 size = default;

            packer.Read(ref center);
            packer.Read(ref size);

            value = AABB.FromCenterAndSize(center, size);
        }

        [UsedByIL]
        public static void Write(this BitPacker packer, LoadSceneMode value)
        {
            packer.WriteInteger((int)value, 1);
        }

        [UsedByIL]
        public static void Read(this BitPacker packer, ref LoadSceneMode value)
        {
            long intValue = default;
            packer.ReadInteger(ref intValue, 1);
            value = (LoadSceneMode)intValue;
        }

    }
}
