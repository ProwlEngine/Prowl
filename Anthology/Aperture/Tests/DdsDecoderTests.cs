// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Aperture.Tests;

/// <summary>
/// Tests for the <see cref="Decoders.DdsDecoder"/> class, using the files that
/// TestFiles/PolyHaven, made from Poly Haven images with DirectXTex. The 8-bit files are all made from
/// Source.png; the *.texconv.* files are DirectXTex's own decodes of the compressed ones.
/// </summary>
public sealed class DdsDecoderTests
{
    [Fact]
    public void LoadRgbaF16_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("RgbaF16.dds"));

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Single(image.Frames);
        Assert.Equal(58, image.Width);
        Assert.Equal(34, image.Height);
        Assert.Equal(PixelFormat.RgbaF16, image.PixelFormat);
        Assert.False(image.IsAnimated);

        // RootFrame properties
        Assert.Equal(58, image.RootFrame.Width);
        Assert.Equal(34, image.RootFrame.Height);
        Assert.Equal(464, image.RootFrame.Stride);
        Assert.Equal(PixelFormat.RgbaF16, image.RootFrame.PixelFormat);
        Assert.Equal(0, image.RootFrame.OffsetX);
        Assert.Equal(0, image.RootFrame.OffsetY);
        Assert.Equal(TimeSpan.Zero, image.RootFrame.Delay);
        Assert.Equal(FrameDisposal.None, image.RootFrame.Disposal);
        Assert.Equal(FrameBlend.Source, image.RootFrame.Blend);
        Assert.Equal(0, image.RootFrame.MipLevel);
        Assert.Equal(0, image.RootFrame.ArraySlice);
        Assert.Equal(15776, image.RootFrame.ByteLength);

        // ImageInfo properties
        Assert.Equal(ImageFormat.Dds, image.Info.Format);
        Assert.Equal(58, image.Info.Width);
        Assert.Equal(34, image.Info.Height);
        Assert.Equal(16, image.Info.BitsPerChannel);
        Assert.Equal(4, image.Info.Channels);
        Assert.True(image.Info.HasAlpha);
        Assert.True(image.Info.IsHdr);
        Assert.Equal(ColorModel.Rgb, image.Info.ColorModel);
        Assert.Equal(PixelFormat.RgbaF16, image.Info.PreferredPixelFormat);
        Assert.Equal(1, image.Info.FrameCount);
        Assert.False(image.Info.IsAnimated);
        Assert.Equal(1, image.Info.MipmapCount);
        Assert.Equal(ExifOrientation.Unspecified, image.Info.Orientation);
        Assert.Equal(0, image.Info.HorizontalDpi);
        Assert.Equal(0, image.Info.VerticalDpi);
        Assert.Equal(RawVariant.None, image.Info.RawVariant);
        Assert.Equal(0, image.Info.DisplayWidth);
        Assert.Equal(0, image.Info.DisplayHeight);
        Assert.Equal("A16B16G16R16F", image.Info.Compression);
        Assert.Equal(58 * 34, image.Info.PixelCount);
    }

    [Fact]
    public void LoadRgbaF16_HasExpectedContent()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("RgbaF16.dds"));
        ReadOnlySpan<Half> pixels = image.RootFrame.AsSpan<Half>();

        // Assert: a sunset sky, so some colours are brighter than 1 and alpha is 1 throughout.
        float brightest = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            brightest = Math.Max(brightest, (float)pixels[i]);
            Assert.Equal((Half)1f, pixels[i + 3]);
        }
        Assert.True(brightest > 1, $"brightest red {brightest}");
    }

    [Fact]
    public void LoadRgbaF16_HandlesConversionToRgba8()
    {
        // Arrange
        var halves = Image.Load(TestFiles.PolyHaven("RgbaF16.dds"));

        // Act
        var image = Image.Load(TestFiles.PolyHaven("RgbaF16.dds"), new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8 });

        // Assert: each channel is clamped to [0, 1] and scaled, with no transfer curve applied.
        ReadOnlySpan<Half> source = halves.RootFrame.AsSpan<Half>();
        ReadOnlySpan<byte> bytes = image.RootFrame.AsSpan<byte>();
        Assert.Equal(source.Length, bytes.Length);
        for (int i = 0; i < source.Length; i++)
        {
            int expected = (int)Math.Round(Math.Clamp((float)source[i], 0f, 1f) * 255);
            Assert.InRange(bytes[i], expected - 1, expected + 1);
        }
    }

    [Fact]
    public void LoadBC6U_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("BC6U.dds"));

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Single(image.Frames);
        Assert.Equal(58, image.Width);
        Assert.Equal(34, image.Height);
        Assert.Equal(PixelFormat.RgbF16, image.PixelFormat);

        // ImageInfo properties
        Assert.Equal(16, image.Info.BitsPerChannel);
        Assert.Equal(3, image.Info.Channels);
        Assert.False(image.Info.HasAlpha);
        Assert.True(image.Info.IsHdr);
        Assert.Equal("BC6H", image.Info.Compression);
    }

    [Fact]
    public void LoadBC6U_MatchesDirectXTex()
    {
        // BC6H decoding is defined exactly, so every half must match DirectXTex's decode.
        var image = Image.Load(TestFiles.PolyHaven("BC6U.dds"));
        var reference = Image.Load(TestFiles.PolyHaven("BC6U.texconv.dds"));
        Assert.Equal(PixelFormat.RgbaF16, reference.PixelFormat);

        ReadOnlySpan<Half> rgb = image.RootFrame.AsSpan<Half>();
        ReadOnlySpan<Half> rgba = reference.RootFrame.AsSpan<Half>();
        for (int p = 0; p < image.Width * image.Height; p++)
        {
            for (int c = 0; c < 3; c++)
                Assert.Equal(rgba[p * 4 + c], rgb[p * 3 + c]);
        }
    }

    [Fact]
    public void LoadBC6U_IsCloseToTheUncompressedOriginal()
    {
        var image = Image.Load(TestFiles.PolyHaven("BC6U.dds"));
        var original = Image.Load(TestFiles.PolyHaven("RgbaF16.dds"));

        ReadOnlySpan<Half> rgb = image.RootFrame.AsSpan<Half>();
        ReadOnlySpan<Half> rgba = original.RootFrame.AsSpan<Half>();
        double total = 0;
        double magnitude = 0;
        for (int p = 0; p < image.Width * image.Height; p++)
        {
            for (int c = 0; c < 3; c++)
            {
                total += Math.Abs((float)rgb[p * 3 + c] - (float)rgba[p * 4 + c]);
                magnitude += Math.Abs((float)rgba[p * 4 + c]);
            }
        }

        // BC6H is lossy, but a decoder reading the blocks wrongly is far off.
        Assert.True(total / magnitude < 0.05, $"relative error {total / magnitude:F3}");
    }

    [Fact]
    public void LoadRgb8_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("Rgba8.dds"));

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Single(image.Frames);
        Assert.Equal(62, image.Width);
        Assert.Equal(45, image.Height);
        Assert.Equal(PixelFormat.Rgba8, image.PixelFormat);
        Assert.Equal(ColorSpace.Srgb, image.ColorSpace);

        // ImageInfo properties
        Assert.Equal(8, image.Info.BitsPerChannel);
        Assert.Equal(4, image.Info.Channels);
        Assert.True(image.Info.HasAlpha);
        Assert.False(image.Info.IsHdr);
        Assert.Equal("R8G8B8A8", image.Info.Compression);
    }

    [Fact]
    public void LoadRgb8_MatchesTheSource()
    {
        var image = Image.Load(TestFiles.PolyHaven("Rgba8.dds"));
        var source = LoadSource();

        Assert.True(image.RootFrame.AsSpan<byte>().SequenceEqual(source.RootFrame.AsSpan<byte>()));
    }

    [Fact]
    public void LoadRgba8Mips_HasExpectedProperties()
    {
        var image = Image.Load(TestFiles.PolyHaven("Rgba8-mips.dds"), new DecodeOptions { DecodeMipmaps = true });

        Assert.Equal(PixelFormat.Rgba8, image.PixelFormat);
        Assert.Collection(image.Frames,
            f => Assert.Equal((62, 45, 0), (f.Width, f.Height, f.MipLevel)),
            f => Assert.Equal((31, 22, 1), (f.Width, f.Height, f.MipLevel)),
            f => Assert.Equal((15, 11, 2), (f.Width, f.Height, f.MipLevel)),
            f => Assert.Equal((7, 5, 3), (f.Width, f.Height, f.MipLevel)),
            f => Assert.Equal((3, 2, 4), (f.Width, f.Height, f.MipLevel)),
            f => Assert.Equal((1, 1, 5), (f.Width, f.Height, f.MipLevel)));

        Assert.True(image.Info.HasAlpha);
        Assert.Equal(6, image.Info.MipmapCount);
        Assert.Equal(6, image.Info.FrameCount);
    }

    [Fact]
    public void LoadRgba8Mips_EachLevelIsReadFromTheRightPlace()
    {
        var image = Image.Load(TestFiles.PolyHaven("Rgba8-mips.dds"), new DecodeOptions { DecodeMipmaps = true });

        // The top level is the source itself.
        Assert.True(image.Frames[0].AsSpan<byte>().SequenceEqual(LoadSource().RootFrame.AsSpan<byte>()));

        // The file holds R, G, B, A bytes after its 128-byte header, each level packed straight
        // after the one before it with no row padding.
        ReadOnlySpan<byte> stored = File.ReadAllBytes(TestFiles.PolyHaven("Rgba8-mips.dds")).AsSpan(128);
        int offset = 0;
        foreach (ImageFrame frame in image.Frames)
        {
            int length = frame.Width * frame.Height * 4;
            Assert.True(frame.AsSpan<byte>().SequenceEqual(stored.Slice(offset, length)), $"level {frame.MipLevel} differs");
            offset += length;
        }
        Assert.Equal(stored.Length, offset);
    }

    [Fact]
    public void LoadBC7Mips_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("BC7-mips.dds"), new DecodeOptions { DecodeMipmaps = true });

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Equal(62, image.Width);
        Assert.Equal(45, image.Height);
        Assert.Equal(PixelFormat.Rgba8, image.PixelFormat);

        // Frames: each level halves the last, rounding down.
        Assert.Collection(image.Frames,
            f => Assert.Equal((62, 45), (f.Width, f.Height)),
            f => Assert.Equal((31, 22), (f.Width, f.Height)),
            f => Assert.Equal((15, 11), (f.Width, f.Height)),
            f => Assert.Equal((7, 5), (f.Width, f.Height)),
            f => Assert.Equal((3, 2), (f.Width, f.Height)),
            f => Assert.Equal((1, 1), (f.Width, f.Height)));

        // ImageInfo properties
        Assert.Equal(8, image.Info.BitsPerChannel);
        Assert.Equal(4, image.Info.Channels);
        Assert.True(image.Info.HasAlpha);
        Assert.False(image.Info.IsHdr);
        Assert.Equal(6, image.Info.MipmapCount);
        Assert.Equal(6, image.Info.FrameCount);
        Assert.Equal("BC7", image.Info.Compression);
    }

    [Fact]
    public void LoadBC7Mips_MatchesDirectXTex()
    {
        // BC7 decoding is defined exactly, so every byte must match DirectXTex's decode.
        var image = Image.Load(TestFiles.PolyHaven("BC7-mips.dds"));
        var reference = Image.Load(TestFiles.PolyHaven("BC7-mips.texconv.png"));

        Assert.True(image.RootFrame.AsSpan<byte>().SequenceEqual(reference.RootFrame.AsSpan<byte>()));
    }

    [Fact]
    public void LoadBC7Mips_KeepsPartialTransparency()
    {
        var image = Image.Load(TestFiles.PolyHaven("BC7-mips.dds"));

        // The source's alpha ramps from 0 at the left edge to 255 at the right.
        ReadOnlySpan<byte> row = image.RootFrame.GetRow(20);
        Assert.Equal(0, row[0 * 4 + 3]);
        Assert.InRange(row[31 * 4 + 3], 100, 160);
        Assert.Equal(255, row[61 * 4 + 3]);
    }

    [Fact]
    public void LoadBC1_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("BC1.dds"));

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Single(image.Frames);
        Assert.Equal(62, image.Width);
        Assert.Equal(45, image.Height);
        Assert.Equal(PixelFormat.Rgba8, image.PixelFormat);

        // ImageInfo properties
        Assert.Equal(8, image.Info.BitsPerChannel);
        Assert.Equal(4, image.Info.Channels);
        Assert.True(image.Info.HasAlpha);
        Assert.False(image.Info.IsHdr);
        Assert.Equal(1, image.Info.MipmapCount);
        Assert.Equal(1, image.Info.FrameCount);
        Assert.Equal("BC1", image.Info.Compression);
    }

    [Fact]
    public void LoadBC1_MatchesDirectXTex()
    {
        var image = Image.Load(TestFiles.PolyHaven("BC1.dds"));
        var reference = Image.Load(TestFiles.PolyHaven("BC1.texconv.png"));

        ReadOnlySpan<byte> actual = image.RootFrame.AsSpan<byte>();
        ReadOnlySpan<byte> expected = reference.RootFrame.AsSpan<byte>();
        Assert.Equal(expected.Length, actual.Length);

        // Decoders may round the two interpolated colours differently, so allow one step.
        // Alpha is either 0 or 255 and must match exactly.
        bool sawTransparent = false;
        for (int i = 0; i < actual.Length; i += 4)
        {
            Assert.Equal(expected[i + 3], actual[i + 3]);
            sawTransparent |= actual[i + 3] == 0;
            for (int c = 0; c < 3; c++)
                Assert.InRange(actual[i + c], expected[i + c] - 1, expected[i + c] + 1);
        }
        Assert.True(sawTransparent);
    }

    [Fact]
    public void LoadArray_HasExpectedProperties()
    {
        // Arrange / Act
        var image = Image.Load(TestFiles.PolyHaven("Array.dds"), new DecodeOptions { DecodeAllFrames = true });

        // Assert
        Assert.Equal(ImageFormat.Dds, image.Format);
        Assert.Equal(62, image.Width);
        Assert.Equal(45, image.Height);
        Assert.Equal(PixelFormat.Rgba8, image.PixelFormat);

        // The DDS file has 3 array images.
        Assert.Collection(image.Frames,
            f => Assert.Equal((62, 45, 0), (f.Width, f.Height, f.ArraySlice)),
            f => Assert.Equal((62, 45, 1), (f.Width, f.Height, f.ArraySlice)),
            f => Assert.Equal((62, 45, 2), (f.Width, f.Height, f.ArraySlice)));

        // ImageInfo properties
        Assert.Equal(8, image.Info.BitsPerChannel);
        Assert.Equal(4, image.Info.Channels);
        Assert.True(image.Info.HasAlpha);
        Assert.False(image.Info.IsHdr);
        Assert.Equal(1, image.Info.MipmapCount);
        Assert.Equal(3, image.Info.FrameCount);
        Assert.Equal("R8G8B8A8", image.Info.Compression);
    }

    [Fact]
    public void LoadArray_SlicesAreTheSourceWithItsChannelsRotated()
    {
        var image = Image.Load(TestFiles.PolyHaven("Array.dds"), new DecodeOptions { DecodeAllFrames = true });
        ReadOnlySpan<byte> source = LoadSource().RootFrame.AsSpan<byte>();

        // Slice 0 is the source; slice 1 is its BRGA swizzle; slice 2 its GBRA swizzle.
        int[][] swizzles = [[0, 1, 2, 3], [2, 0, 1, 3], [1, 2, 0, 3]];
        for (int s = 0; s < 3; s++)
        {
            ReadOnlySpan<byte> slice = image.Frames[s].AsSpan<byte>();
            for (int i = 0; i < source.Length; i += 4)
            {
                for (int c = 0; c < 4; c++)
                    Assert.Equal(source[i + swizzles[s][c]], slice[i + c]);
            }
        }
    }

    /// <summary>Loads the PNG that every 8-bit file was made from.</summary>
    private static Image LoadSource()
    {
        var source = Image.Load(TestFiles.PolyHaven("Source.png"));
        Assert.Equal(PixelFormat.Rgba8, source.PixelFormat);
        return source;
    }
}
