// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

public class FormatDetectorTests
{
    [Fact]
    public void Ico_IsDetected()
    {
        // The head of Prowl.Editor/prowl.ico: six entries, the first 256x256 32-bit at offset 102.
        byte[] icon = Padded(0x00, 0x00, 0x01, 0x00, 0x06, 0x00,
                             0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x20, 0x00, 0xF6, 0x2C, 0x00, 0x00, 0x66, 0x00, 0x00, 0x00);

        Assert.Equal(ImageFormat.Ico, Image.DetectFormat(icon));
    }

    [Fact]
    public void Cur_IsDetectedWhateverItsHotspot()
    {
        // One 32x32 cursor with its hotspot at (300, 17), where an icon keeps planes and bits.
        byte[] cursor = Padded(0x00, 0x00, 0x02, 0x00, 0x01, 0x00,
                               0x20, 0x20, 0x00, 0x00, 0x2C, 0x01, 0x11, 0x00, 0x30, 0x01, 0x00, 0x00, 0x16, 0x00, 0x00, 0x00);

        Assert.Equal(ImageFormat.Ico, Image.DetectFormat(cursor));
    }

    [Fact]
    public void Ico_IsNotDetectedInABufferOfSmallIntegers()
    {
        // The head of the Sponza glTF sample's Sponza.bin: 16-bit indices that start like an icon header.
        byte[] indices = Padded(0x00, 0x00, 0x01, 0x00, 0x02, 0x00,
                                0x02, 0x00, 0x01, 0x00, 0x03, 0x00, 0x04, 0x00, 0x02, 0x00, 0x03, 0x00, 0x04, 0x00, 0x05, 0x00);

        Assert.Equal(ImageFormat.Unknown, Image.DetectFormat(indices));
    }

    [Fact]
    public void Ico_IsNotDetectedWhenItsImageOverlapsTheDirectory()
    {
        byte[] icon = Padded(0x00, 0x00, 0x01, 0x00, 0x01, 0x00,
                             0x10, 0x10, 0x00, 0x00, 0x01, 0x00, 0x20, 0x00, 0x68, 0x04, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00);

        Assert.NotEqual(ImageFormat.Ico, Image.DetectFormat(icon));
    }

    /// <summary>The bytes followed by zeros, so the detector sees a file of a plausible size.</summary>
    private static byte[] Padded(params byte[] head)
    {
        byte[] data = new byte[256];
        head.CopyTo(data, 0);
        return data;
    }
}
