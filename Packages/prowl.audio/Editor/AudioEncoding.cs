// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Runtime;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.GUI;

/// <summary>Names how a clip's data is encoded, for the inspector.</summary>
internal static class AudioEncoding
{
    // How much of the front of a clip is read. A WAVE file can put metadata chunks ahead of its format.
    private const int EncodingHeaderBytes = 4096;

    /// <summary>Names the encoding of a clip's stored data, such as "16-bit PCM" or "Ogg Vorbis".</summary>
    /// <param name="clip">The clip to look at.</param>
    /// <returns>A short display name, or "Unknown" if the data is not in a format recognised here.</returns>
    internal static string DescribeEncoding(AudioClip clip)
    {
        byte[] header = ReadEncodingHeader(clip);
        return DescribeEncoding(header);
    }

    /// <summary>Names the encoding of audio data from the bytes at its start.</summary>
    /// <param name="data">The start of the encoded data; the first few hundred bytes are enough.</param>
    /// <returns>A short display name, or "Unknown" if the data is not in a format recognised here.</returns>
    internal static string DescribeEncoding(ReadOnlySpan<byte> data)
    {
        if (StartsWith(data, "RIFF"u8) && data.Length >= 12 && data[8..12].SequenceEqual("WAVE"u8))
            return DescribeWave(data);

        if (StartsWith(data, "OggS"u8))
            return DescribeOgg(data);

        if (StartsWith(data, "fLaC"u8))
            return DescribeFlac(data);

        // An ID3 tag usually comes first. Without one, an MPEG audio frame starts with eleven set bits.
        if (StartsWith(data, "ID3"u8) || (data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0))
            return "MP3";

        return "Unknown";
    }

    /// <summary>Copies the front of a clip's data, from memory or from the file it streams.</summary>
    private static byte[] ReadEncodingHeader(AudioClip clip)
    {
        if (clip.Handle != IntPtr.Zero && clip.DataSize > 0)
        {
            byte[] header = new byte[(int)Math.Min((ulong)EncodingHeaderBytes, clip.DataSize)];
            Marshal.Copy(clip.Handle, header, 0, header.Length);
            return header;
        }

        if (!string.IsNullOrEmpty(clip.FilePath) && File.Exists(clip.FilePath))
        {
            // The file can be locked by another program, or go away after the check above; the
            // encoding then shows as unknown rather than taking the inspector down.
            try
            {
                using FileStream stream = File.OpenRead(clip.FilePath);
                byte[] header = new byte[(int)Math.Min(EncodingHeaderBytes, stream.Length)];
                stream.ReadExactly(header);
                return header;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        return [];
    }

    /// <summary>Reads the format chunk of a WAVE file: PCM at some bit depth, float, or a compressed codec.</summary>
    private static string DescribeWave(ReadOnlySpan<byte> data)
    {
        int offset = 12;

        while (offset + 8 <= data.Length)
        {
            ReadOnlySpan<byte> id = data.Slice(offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 4, 4));
            int body = offset + 8;

            if (size < 0) break;

            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > data.Length) break;

                int tag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body, 2));
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 14, 2));

                // WAVE_FORMAT_EXTENSIBLE keeps the real format in the first two bytes of its sub-format GUID.
                if (tag == 0xFFFE && size >= 40 && body + 26 <= data.Length)
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 24, 2));

                return tag switch
                {
                    1 => $"{bits}-bit PCM",
                    3 => $"{bits}-bit Float",
                    2 => "MS ADPCM",
                    0x11 => "IMA ADPCM",
                    6 => "A-law",
                    7 => "μ-law",
                    _ => "WAV",
                };
            }

            // Chunks are padded to an even length. Counted in long, since a size near int.MaxValue
            // would otherwise wrap round to a negative offset.
            long next = (long)body + size + (size & 1);
            if (next > data.Length) break;
            offset = (int)next;
        }

        return "WAV";
    }

    /// <summary>Reads the codec from the first packet of an Ogg stream.</summary>
    private static string DescribeOgg(ReadOnlySpan<byte> data)
    {
        // The page header is 27 bytes, then one length byte per segment, then the first packet.
        if (data.Length < 27) return "Ogg";

        int packet = 27 + data[26];
        if (packet >= data.Length) return "Ogg";

        ReadOnlySpan<byte> first = data[packet..];

        if (first.Length >= 7 && first[0] == 0x01 && first[1..7].SequenceEqual("vorbis"u8)) return "Ogg Vorbis";
        if (StartsWith(first, "OpusHead"u8)) return "Ogg Opus";
        if (first.Length >= 5 && first[0] == 0x7F && first[1..5].SequenceEqual("FLAC"u8)) return "Ogg FLAC";

        return "Ogg";
    }

    /// <summary>Reads the bit depth from a FLAC file's STREAMINFO block, which always comes first.</summary>
    private static string DescribeFlac(ReadOnlySpan<byte> data)
    {
        // "fLaC", a four byte block header, then STREAMINFO. Its bit depth less one is five bits that
        // straddle bytes 12 and 13 of the block.
        const int StreamInfo = 8;
        if (data.Length < StreamInfo + 14 || (data[4] & 0x7F) != 0) return "FLAC";

        int bits = (((data[StreamInfo + 12] & 0x01) << 4) | (data[StreamInfo + 13] >> 4)) + 1;
        return $"FLAC {bits}-bit";
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix)
        => data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);
}
