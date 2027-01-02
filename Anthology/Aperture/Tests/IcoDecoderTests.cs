// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;

namespace Prowl.Aperture.Tests;

/// <summary>Tests for decoding icons.</summary>
public sealed class IcoDecoderTests
{
    [Theory]
    [InlineData(RowOrder.TopFirst)]
    [InlineData(RowOrder.BottomFirst)]
    public void Load_BitmapEntry_ConvertsToGreyscaleAndKeepsTheMask(RowOrder rowOrder)
    {
        using Image image = Image.Load(MakeIcon(), new DecodeOptions
        {
            TargetPixelFormat = PixelFormat.La8,
            RowOrder = rowOrder,
            RowAlignment = 8,
        });

        // The top row is a colour and a pixel that the mask hides. The bottom row is grey.
        int top = rowOrder == RowOrder.TopFirst ? 0 : 1;
        Assert.Equal([152, 255, 152, 0], image.RootFrame.GetRow(top)[..4].ToArray());
        Assert.Equal([77, 255, 77, 255], image.RootFrame.GetRow(1 - top)[..4].ToArray());
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(0, 1)]
    [InlineData(1024, 3)]
    public void DecodeAllFrames_StopsAtMaxFrames(int maxFrames, int expected)
    {
        // Three entries, each with its own copy of the bitmap.
        byte[] single = MakeIcon();
        byte[] bitmap = single[22..];
        List<byte> icon = [0, 0, 1, 0, 3, 0];
        for (int i = 0; i < 3; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(single.AsSpan(18), 6 + (3 * 16) + (i * bitmap.Length));
            icon.AddRange(single[6..22]);
        }

        icon.AddRange([.. bitmap, .. bitmap, .. bitmap]);
        using Image image = Image.Load([.. icon], new DecodeOptions { DecodeAllFrames = true, MaxFrames = maxFrames });

        Assert.Equal(expected, image.Frames.Count);
    }

    /// <summary>A 2x2 icon holding a 24 bit bitmap, whose rows are stored bottom first.</summary>
    private static byte[] MakeIcon()
    {
        byte[] icon = new byte[22 + 40 + 16 + 8];
        icon[2] = 1;                // an icon
        icon[4] = 1;                // one entry
        icon[6] = 2;                // width
        icon[7] = 2;                // height
        icon[10] = 1;               // planes
        icon[12] = 24;              // bits
        Write(14, icon.Length - 22);
        Write(18, 22);              // where the bitmap starts
        Write(22, 40);              // bitmap header size
        Write(26, 2);               // width
        Write(30, 4);               // height, counting the mask
        icon[34] = 1;               // planes
        icon[36] = 24;              // bits
        new byte[] { 77, 77, 77, 77, 77, 77, 0, 0, 90, 200, 10, 90, 200, 10 }.CopyTo(icon, 62);
        icon[82] = 0x40;            // hides the second pixel of the top row
        return icon;

        void Write(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(icon.AsSpan(offset), value);
    }
}
