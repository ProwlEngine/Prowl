using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using Prowl.Networking.Modules;

using Prowl.Runtime;
namespace Prowl.Networking.Packing
{
    public static class PackStrings
    {
        [UsedByIL]
        public static void Write(this BitPacker packer, string value)
        {
            if (value == null)
            {
                packer.WriteBit(false);
                return;
            }

            int strLen = value.Length;
            packer.EnsureBitsExist(checked(33 + (strLen << 3)));

            // Null flag (1 bit = 1) + 32-bit length in a single write
            packer.WriteBitsWithoutChecks(1UL | ((ulong)(uint)strLen << 1), 33);

            int i = 0;
            int chunksEnd = strLen & ~7;
            for (; i < chunksEnd; i += 8)
            {
                ulong word = (byte)value[i]
                    | ((ulong)(byte)value[i + 1] << 8)
                    | ((ulong)(byte)value[i + 2] << 16)
                    | ((ulong)(byte)value[i + 3] << 24)
                    | ((ulong)(byte)value[i + 4] << 32)
                    | ((ulong)(byte)value[i + 5] << 40)
                    | ((ulong)(byte)value[i + 6] << 48)
                    | ((ulong)(byte)value[i + 7] << 56);
                packer.WriteBitsWithoutChecks(word, 64);
            }

            int rem = strLen - i;
            if (rem > 0)
            {
                ulong tail = 0;
                for (int j = 0; j < rem; j++)
                    tail |= (ulong)(byte)value[i + j] << (j << 3);
                packer.WriteBitsWithoutChecks(tail, (byte)(rem << 3));
            }
        }

        /// <summary>
        /// Maximum allowed string length during deserialization to guard against
        /// corrupted or malicious packets that could cause excessive allocations.
        /// </summary>
        private const int MAX_STRING_LENGTH = 64 * 1024;

        [UsedByIL]
        public static void Read(this BitPacker packer, ref string value)
        {
            if (!packer.ReadBit())
            {
                value = null;
                return;
            }

            int strLen = (int)packer.ReadBits(32);

            if (strLen is < 0 or > MAX_STRING_LENGTH)
            {
                throw new System.Runtime.Serialization.SerializationException(
                    $"Invalid string length during deserialization: {strLen}. " +
                    $"This likely indicates a corrupted or truncated network packet.");
            }

            if (strLen == 0)
            {
                value = string.Empty;
                return;
            }

            DeserializationLimits.ValidateByteLength(packer, strLen);
            packer.EnsureReadableBits(packer.positionInBits, strLen << 3);

            char[] rented = null;
            Span<char> chars = strLen <= 256
                ? stackalloc char[strLen]
                : (rented = ArrayPool<char>.Shared.Rent(strLen)).AsSpan(0, strLen);

            try
            {
                int i = 0;
                int chunksEnd = strLen & ~7;
                for (; i < chunksEnd; i += 8)
                {
                    ulong word = packer.ReadBitsCore(64);
                    chars[i] = (char)(byte)word;
                    chars[i + 1] = (char)(byte)(word >> 8);
                    chars[i + 2] = (char)(byte)(word >> 16);
                    chars[i + 3] = (char)(byte)(word >> 24);
                    chars[i + 4] = (char)(byte)(word >> 32);
                    chars[i + 5] = (char)(byte)(word >> 40);
                    chars[i + 6] = (char)(byte)(word >> 48);
                    chars[i + 7] = (char)(byte)(word >> 56);
                }

                int rem = strLen - i;
                if (rem > 0)
                {
                    ulong tail = packer.ReadBitsCore((byte)(rem << 3));
                    for (int j = 0; j < rem; j++)
                        chars[i + j] = (char)(byte)(tail >> (j << 3));
                }

                value = new string(chars);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<char>.Shared.Return(rented);
            }
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Write(this BitPacker packer, char value)
        {
            packer.WriteBits(value, 8);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref char value)
        {
            value = (char)packer.ReadBits(8);
        }
    }
}
