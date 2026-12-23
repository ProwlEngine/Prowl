using Prowl.Runtime;
﻿using System;

namespace Prowl.Networking.Packing
{
    public struct BitData : IDisposable, IDuplicate<BitData>, IEquatable<BitData>
    {
        public readonly BitPacker packer;
        public Size bitOrigin;
        public Size bitLength;

        public int byteLength => ((int)bitLength.value + 7) >> 3;

        public BitData(BitPacker packer)
        {
            this.packer = packer;
            this.bitOrigin = 0;
            this.bitLength = packer.positionInBits;
        }

        public BitData(BitPacker packer, int bitOrigin, int bitLength)
        {
            this.packer = packer;
            this.bitOrigin = bitOrigin;
            this.bitLength = bitLength;
        }

        public void Dispose()
        {
            packer?.Dispose();
        }

        public BitDataScope AutoScope()
        {
            return new BitDataScope(this);
        }

        public BitData Duplicate()
        {
            if (bitLength.value == 0 || packer == null)
                return default;
            var newpacker = BitPackerPool.Get();
            newpacker.WriteBitDataWithoutConsumingIt(this);
            return new BitData(newpacker);
        }

        public bool Equals(BitData other)
        {
            int count = (int)bitLength.value;
            int otherCount = (int)other.bitLength.value;

            if (packer == null) count = 0;
            if (other.packer == null) otherCount = 0;

            if (count != otherCount)
                return false;

            if (count == 0)
                return true;

            if (ReferenceEquals(packer, other.packer) && bitOrigin.value == other.bitOrigin.value)
                return true;

            return BitsEqual(packer.buffer, (int)bitOrigin.value, other.packer.buffer, (int)other.bitOrigin.value, count);
        }

        static bool BitsEqual(byte[] a, int aPos, byte[] b, int bPos, int count)
        {
            if (((aPos | bPos) & 7) == 0)
            {
                int fullBytes = count >> 3;
                int aByte = aPos >> 3;
                int bByte = bPos >> 3;
                if (fullBytes > 0 && !a.AsSpan(aByte, fullBytes).SequenceEqual(b.AsSpan(bByte, fullBytes)))
                    return false;

                int rem = count & 7;
                if (rem == 0)
                    return true;

                int mask = (1 << rem) - 1;
                return (a[aByte + fullBytes] & mask) == (b[bByte + fullBytes] & mask);
            }

            while (count > 0)
            {
                int chunk = count > 56 ? 56 : count;
                if (PeekBits(a, aPos, chunk) != PeekBits(b, bPos, chunk))
                    return false;
                aPos += chunk;
                bPos += chunk;
                count -= chunk;
            }

            return true;
        }

        static unsafe ulong PeekBits(byte[] buffer, int bitPos, int count)
        {
            int bytePos = bitPos >> 3;
            int bitOffset = bitPos & 7;
            ulong raw;

            if (bytePos + 8 <= buffer.Length)
            {
                fixed (byte* ptr = &buffer[bytePos])
                {
                    raw = *(ulong*)ptr;
                }
#if NETWORKING_ENDIAN
                if (!BitConverter.IsLittleEndian)
                    raw = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(raw);
#endif
            }
            else
            {
                raw = 0;
                int end = buffer.Length;
                for (int i = bytePos; i < end; i++)
                    raw |= (ulong)buffer[i] << ((i - bytePos) * 8);
            }

            raw >>= bitOffset;
            return raw & ((1UL << count) - 1);
        }
    }
}
