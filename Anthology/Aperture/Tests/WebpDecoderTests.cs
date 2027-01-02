// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;

namespace Prowl.Aperture.Tests;

/// <summary>Runs the WebP decoder over small animations assembled here, each frame one flat colour.</summary>
public class WebpDecoderTests
{
    private const int Size = 4;

    private static readonly byte[][] s_colours = [[255, 0, 0], [0, 255, 0], [0, 0, 255]];

    [Fact]
    public void Load_Animation_DecodesOnlyTheFirstFrameByDefault()
    {
        using Image image = Image.Load(Animation());

        Assert.Equal(3, image.Info.FrameCount);
        ImageFrame frame = Assert.Single(image.Frames);
        AssertFlat(frame, s_colours[0]);
    }

    [Fact]
    public void Load_Animation_DecodeAllFrames_DecodesEveryFrame()
    {
        using Image image = Image.Load(Animation(), new DecodeOptions { DecodeAllFrames = true });

        Assert.Equal(3, image.Frames.Count);
        for (int i = 0; i < 3; i++)
            AssertFlat(image.Frames[i], s_colours[i]);
    }

    [Fact]
    public void Load_Animation_DecodeAllFrames_StopsAtMaxFrames()
    {
        using Image image = Image.Load(Animation(), new DecodeOptions { DecodeAllFrames = true, MaxFrames = 2 });

        Assert.Equal(2, image.Frames.Count);
    }

    [Theory]
    [InlineData(PixelFormat.L8)]
    [InlineData(PixelFormat.La8)]
    [InlineData(PixelFormat.Rgb16)]
    [InlineData(PixelFormat.RgbF32)]
    public void Load_ConvertsToTheTargetLayout(PixelFormat format)
    {
        byte[] file = Chunk("RIFF"u8, [.. "WEBP"u8, .. Chunk("VP8L"u8, FlatPicture([10, 200, 90]))]);
        using Image image = Image.Load(file, new DecodeOptions { TargetPixelFormat = format });

        byte[] expected = new byte[Size * format.BytesPerPixel()];
        byte[] colours = [.. Enumerable.Repeat(new byte[] { 10, 200, 90, 255 }, Size).SelectMany(colour => colour)];
        PixelConverter.ConvertRow(colours, PixelFormat.Rgba8, expected, format, Size);

        Assert.Equal(format, image.PixelFormat);
        Assert.Equal(expected, image.RootFrame.GetRow(0).ToArray());
    }

    private static void AssertFlat(ImageFrame frame, byte[] colour)
    {
        Assert.Equal(PixelFormat.Rgb8, frame.PixelFormat);
        for (int y = 0; y < Size; y++)
        {
            ReadOnlySpan<byte> row = frame.GetRow(y);
            for (int x = 0; x < Size; x++)
                Assert.Equal(colour, row.Slice(x * 3, 3).ToArray());
        }
    }

    /// <summary>An animated file holding one full size lossless frame for each colour.</summary>
    private static byte[] Animation()
    {
        List<byte> body = [.. "WEBP"u8];

        // Flags, with the animation bit set, then the canvas size less one.
        body.AddRange(Chunk("VP8X"u8, [0x02, 0, 0, 0, Size - 1, 0, 0, Size - 1, 0, 0]));
        body.AddRange(Chunk("ANIM"u8, new byte[6]));

        foreach (byte[] colour in s_colours)
        {
            // Position, size less one, a 100 ms delay, and flags saying not to blend.
            byte[] header = [0, 0, 0, 0, 0, 0, Size - 1, 0, 0, Size - 1, 0, 0, 100, 0, 0, 0x02];
            body.AddRange(Chunk("ANMF"u8, [.. header, .. Chunk("VP8L"u8, FlatPicture(colour))]));
        }

        return Chunk("RIFF"u8, [.. body]);
    }

    private static byte[] Chunk(ReadOnlySpan<byte> name, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length + (payload.Length & 1)];
        name.CopyTo(result);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), payload.Length);
        payload.CopyTo(result, 8);
        return result;
    }

    /// <summary>
    /// A lossless bitstream in which every prefix code holds a single symbol, so the pixels
    /// themselves take no bits at all.
    /// </summary>
    private static byte[] FlatPicture(byte[] colour)
    {
        List<bool> bits = [];
        void Write(int value, int count)
        {
            for (int i = 0; i < count; i++)
                bits.Add(((value >> i) & 1) != 0);
        }

        Write(0x2F, 8);
        Write(Size - 1, 14);
        Write(Size - 1, 14);
        Write(0, 1);    // no alpha
        Write(0, 3);    // version
        Write(0, 1);    // no transforms
        Write(0, 1);    // no colour cache
        Write(0, 1);    // one group of prefix codes

        // Green, red, blue, alpha, distance.
        foreach (int symbol in new[] { colour[1], colour[0], colour[2], 255, 0 })
        {
            Write(1, 1);    // simple code
            Write(0, 1);    // one symbol
            Write(1, 1);    // written in eight bits
            Write(symbol, 8);
        }

        byte[] result = new byte[(bits.Count + 7) / 8];
        for (int i = 0; i < bits.Count; i++)
        {
            if (bits[i])
                result[i / 8] |= (byte)(1 << (i % 8));
        }

        return result;
    }
}
