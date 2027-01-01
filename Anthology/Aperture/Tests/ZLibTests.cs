// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;
using System.IO.Compression;

using Prowl.Aperture.Decoders;

namespace Prowl.Aperture.Tests;

/// <summary>Checks inflating from a span, and checksums carried from one span to the next.</summary>
public class ZLibTests
{
    [Fact]
    public void TryInflate_ReadsFromTheMiddleOfABuffer()
    {
        byte[] expected = Noise(100_000);
        byte[] compressed = Compress(expected);
        byte[] file = [1, 2, 3, .. compressed, 4, 5, 6];

        byte[] actual = new byte[expected.Length];
        Assert.True(ZLib.TryInflate(file.AsSpan(3), actual, out int written));
        Assert.Equal(expected.Length, written);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void TryInflate_ReportsHowMuchThereWas()
    {
        Assert.True(ZLib.TryInflate(Compress(Noise(10)), new byte[20], out int written));
        Assert.Equal(10, written);

        Assert.True(ZLib.TryInflate([], new byte[20], out written));
        Assert.Equal(0, written);
    }

    [Fact]
    public void Inflate_RefusesCorruptData()
    {
        byte[] corrupt = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
        Assert.False(ZLib.TryInflate(corrupt, new byte[20], out int written));
        Assert.Equal(0, written);
        Assert.Null(ZLib.InflateAll(corrupt, 20));
    }

    [Fact]
    public void InflateAll_StopsAtTheLimit()
    {
        byte[] expected = Noise(20_000);
        byte[] compressed = Compress(expected);

        Assert.Equal(expected, ZLib.InflateAll(compressed, expected.Length));
        Assert.Null(ZLib.InflateAll(compressed, expected.Length - 1));
        Assert.Null(ZLib.InflateAll([], 20));
    }

    [Fact]
    public void Crc32_CarriesOnAcrossSpans()
    {
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));

        byte[] data = Noise(50);
        for (int split = 0; split <= data.Length; split++)
            Assert.Equal(Crc32.Compute(data), Crc32.Compute(data.AsSpan(split), Crc32.Compute(data.AsSpan(0, split))));
    }

    [Fact]
    public void PngEncoder_WritesValidChunkChecksums()
    {
        using Image image = Image.FromPixels(Noise(16 * 16 * 4), 16, 16, PixelFormat.Rgba8);
        byte[] png = image.Encode(new EncodeOptions { Format = ImageFormat.Png });

        int chunks = 0;
        for (int at = 8; at < png.Length; chunks++)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            uint stored = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at + 8 + length));
            Assert.Equal(Crc32.Compute(png.AsSpan(at + 4, 4 + length)), stored);
            at += 12 + length;
        }

        Assert.True(chunks >= 3);
    }

    private static byte[] Noise(int length)
    {
        byte[] data = new byte[length];
        new Random(1).NextBytes(data);
        return data;
    }

    private static byte[] Compress(byte[] data)
    {
        using MemoryStream output = new();
        using (ZLibStream deflate = new(output, CompressionLevel.Optimal, leaveOpen: true))
            deflate.Write(data);

        return output.ToArray();
    }
}
