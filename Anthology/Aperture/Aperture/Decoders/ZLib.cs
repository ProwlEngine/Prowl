// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;

namespace Prowl.Aperture.Decoders;

/// <summary>
/// Inflates zlib data straight out of a span. The framework only inflates from a stream, so the
/// source is pinned and read in place rather than copied into an array first.
/// </summary>
internal static class ZLib
{
    /// <summary>Inflates until <paramref name="destination"/> is full or the data runs out.</summary>
    /// <param name="source">The compressed data, zlib header included.</param>
    /// <param name="destination">Receives the inflated bytes.</param>
    /// <param name="written">How many bytes were inflated, including those ahead of any corruption.</param>
    /// <returns>False where the data is corrupt. Running out early is not corruption, so check <paramref name="written"/>.</returns>
    public static unsafe bool TryInflate(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        written = 0;

        // An empty span pins to a null pointer, which the stream refuses.
        if (source.IsEmpty)
            return true;

        try
        {
            fixed (byte* pointer = source)
            {
                using UnmanagedMemoryStream input = new(pointer, source.Length);
                using ZLibStream inflate = new(input, CompressionMode.Decompress);

                while (written < destination.Length)
                {
                    int read = inflate.Read(destination[written..]);
                    if (read <= 0)
                        break;

                    written += read;
                }
            }

            return true;
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return false;
        }
    }

    /// <summary>Inflates data whose size is not known ahead of time.</summary>
    /// <param name="source">The compressed data, zlib header included.</param>
    /// <param name="maxLength">The most bytes to accept.</param>
    /// <returns>The inflated bytes, or null where the data is corrupt, empty or inflates past <paramref name="maxLength"/>.</returns>
    public static unsafe byte[]? InflateAll(ReadOnlySpan<byte> source, int maxLength)
    {
        if (source.IsEmpty)
            return null;

        try
        {
            fixed (byte* pointer = source)
            {
                using UnmanagedMemoryStream input = new(pointer, source.Length);
                using ZLibStream inflate = new(input, CompressionMode.Decompress);
                using MemoryStream output = new();

                byte[] buffer = new byte[8192];
                int read;
                while ((read = inflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > maxLength)
                        return null;

                    output.Write(buffer, 0, read);
                }

                return output.Length == 0 ? null : output.ToArray();
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            return null;
        }
    }
}
