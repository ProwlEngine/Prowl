using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;
using Prowl.Runtime;
using Prowl.Vector;
namespace Prowl.Networking.Packing
{
    public static class DeltaPackVectors
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool BitsEqual(float a, float b) => *(uint*)&a == *(uint*)&b;

        [UsedByIL]
        private static bool WriteVector2(BitPacker packer, Float2 oldvalue, Float2 newvalue)
        {
            if (BitsEqual(oldvalue.X, newvalue.X) && BitsEqual(oldvalue.Y, newvalue.Y))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.X, newvalue.X);
            FloatPacking.WriteSingle(packer, oldvalue.Y, newvalue.Y);
            return true;
        }

        [UsedByIL]
        private static void ReadVector2(BitPacker packer, Float2 oldvalue, ref Float2 value)
        {
            if (packer.ReadBit())
            {
                { float c = value.X; FloatPacking.ReadSingle(packer, oldvalue.X, ref c); value.X = c; }
                { float c = value.Y; FloatPacking.ReadSingle(packer, oldvalue.Y, ref c); value.Y = c; }
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector3(BitPacker packer, Float3 oldvalue, Float3 newvalue)
        {
            if (BitsEqual(oldvalue.X, newvalue.X) && BitsEqual(oldvalue.Y, newvalue.Y) && BitsEqual(oldvalue.Z, newvalue.Z))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.X, newvalue.X);
            FloatPacking.WriteSingle(packer, oldvalue.Y, newvalue.Y);
            FloatPacking.WriteSingle(packer, oldvalue.Z, newvalue.Z);
            return true;
        }

        [UsedByIL]
        private static void ReadVector3(BitPacker packer, Float3 oldvalue, ref Float3 value)
        {
            if (packer.ReadBit())
            {
                { float c = value.X; FloatPacking.ReadSingle(packer, oldvalue.X, ref c); value.X = c; }
                { float c = value.Y; FloatPacking.ReadSingle(packer, oldvalue.Y, ref c); value.Y = c; }
                { float c = value.Z; FloatPacking.ReadSingle(packer, oldvalue.Z, ref c); value.Z = c; }
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector3(BitPacker packer, Int3 oldvalue, Int3 newvalue)
        {
            if (oldvalue.X == newvalue.X && oldvalue.Y == newvalue.Y && oldvalue.Z == newvalue.Z)
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            DeltaPackInteger.WriteInt32(packer, oldvalue.X, newvalue.X);
            DeltaPackInteger.WriteInt32(packer, oldvalue.Y, newvalue.Y);
            DeltaPackInteger.WriteInt32(packer, oldvalue.Z, newvalue.Z);
            return true;
        }

        [UsedByIL]
        private static void ReadVector3(BitPacker packer, Int3 oldvalue, ref Int3 value)
        {
            if (packer.ReadBit())
            {
                int x = default, y = default, z = default;
                DeltaPackInteger.ReadInt32(packer, oldvalue.X, ref x);
                DeltaPackInteger.ReadInt32(packer, oldvalue.Y, ref y);
                DeltaPackInteger.ReadInt32(packer, oldvalue.Z, ref z);

                value = new Int3(x, y, z);
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteVector4(BitPacker packer, Float4 oldvalue, Float4 newvalue)
        {
            if (BitsEqual(oldvalue.X, newvalue.X) && BitsEqual(oldvalue.Y, newvalue.Y) &&
                BitsEqual(oldvalue.Z, newvalue.Z) && BitsEqual(oldvalue.W, newvalue.W))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.X, newvalue.X);
            FloatPacking.WriteSingle(packer, oldvalue.Y, newvalue.Y);
            FloatPacking.WriteSingle(packer, oldvalue.Z, newvalue.Z);
            FloatPacking.WriteSingle(packer, oldvalue.W, newvalue.W);
            return true;
        }

        [UsedByIL]
        private static void ReadVector4(BitPacker packer, Float4 oldvalue, ref Float4 value)
        {
            if (packer.ReadBit())
            {
                { float c = value.X; FloatPacking.ReadSingle(packer, oldvalue.X, ref c); value.X = c; }
                { float c = value.Y; FloatPacking.ReadSingle(packer, oldvalue.Y, ref c); value.Y = c; }
                { float c = value.Z; FloatPacking.ReadSingle(packer, oldvalue.Z, ref c); value.Z = c; }
                { float c = value.W; FloatPacking.ReadSingle(packer, oldvalue.W, ref c); value.W = c; }
            }
            else value = oldvalue;
        }

        [UsedByIL]
        private static bool WriteQuaternion(BitPacker packer, Quaternion oldvalue, Quaternion newvalue)
        {
            if (BitsEqual(oldvalue.X, newvalue.X) && BitsEqual(oldvalue.Y, newvalue.Y) &&
                BitsEqual(oldvalue.Z, newvalue.Z) && BitsEqual(oldvalue.W, newvalue.W))
            {
                packer.WriteBit(false);
                return false;
            }

            packer.WriteBit(true);
            FloatPacking.WriteSingle(packer, oldvalue.X, newvalue.X);
            FloatPacking.WriteSingle(packer, oldvalue.Y, newvalue.Y);
            FloatPacking.WriteSingle(packer, oldvalue.Z, newvalue.Z);
            FloatPacking.WriteSingle(packer, oldvalue.W, newvalue.W);
            return true;
        }

        [UsedByIL]
        private static void ReadQuaternion(BitPacker packer, Quaternion oldvalue, ref Quaternion value)
        {
            if (packer.ReadBit())
            {
                { float c = value.X; FloatPacking.ReadSingle(packer, oldvalue.X, ref c); value.X = c; }
                { float c = value.Y; FloatPacking.ReadSingle(packer, oldvalue.Y, ref c); value.Y = c; }
                { float c = value.Z; FloatPacking.ReadSingle(packer, oldvalue.Z, ref c); value.Z = c; }
                { float c = value.W; FloatPacking.ReadSingle(packer, oldvalue.W, ref c); value.W = c; }
            }
            else value = oldvalue;
        }
    }
}
