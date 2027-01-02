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
            bool wide = value.AsSpan().ContainsAnyExceptInRange('\0', '\u00FF');
            packer.EnsureBitsExist(checked(33 + (strLen << (wide ? 4 : 3))));

            // Null flag (1 bit = 1) + 32-bit length, whose top bit marks 16 bit characters, in a single write
            packer.WriteBitsWithoutChecks(1UL | ((ulong)((uint)strLen | (wide ? WideFlag : 0u)) << 1), 33);

            if (wide)
            {
                foreach (char c in value)
                    packer.WriteBitsWithoutChecks(c, 16);
                return;
            }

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

        private const uint WideFlag = 1u << 31;

        [UsedByIL]
        public static void Read(this BitPacker packer, ref string value)
        {
            if (!packer.ReadBit())
            {
                value = null;
                return;
            }

            uint header = (uint)packer.ReadBits(32);
            bool wide = (header & WideFlag) != 0;
            int strLen = (int)(header & ~WideFlag);

            if (strLen > MAX_STRING_LENGTH)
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

            int byteLength = wide ? strLen * 2 : strLen;
            DeserializationLimits.ValidateByteLength(packer, byteLength);
            packer.EnsureReadableBits(packer.positionInBits, byteLength << 3);

            char[] rented = null;
            Span<char> chars = strLen <= 256
                ? stackalloc char[strLen]
                : (rented = ArrayPool<char>.Shared.Rent(strLen)).AsSpan(0, strLen);

            try
            {
                if (wide)
                {
                    for (int c = 0; c < strLen; c++)
                        chars[c] = (char)packer.ReadBitsCore(16);
                    value = new string(chars);
                    return;
                }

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
            packer.WriteBits(value, 16);
        }

        [UsedByIL, MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Read(this BitPacker packer, ref char value)
        {
            value = packer.ReadChar();
        }
    }
}
