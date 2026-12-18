// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>
/// Tests for the <see cref="TextureDecoder"/> class, and for the <see cref="PixelFormat"/> aware
/// overloads of <see cref="TextureEncoder"/>.
/// </summary>
public sealed class TextureDecoderTests
{
    [Theory]
    [InlineData(TextureFormat.Bc1Unorm, PixelFormat.Rgba8)]
    [InlineData(TextureFormat.Bc2UnormSrgb, PixelFormat.Rgba8)]
    [InlineData(TextureFormat.Bc4Unorm, PixelFormat.L8)]
    [InlineData(TextureFormat.Bc4Snorm, PixelFormat.L8)]
    [InlineData(TextureFormat.Bc5Unorm, PixelFormat.Rgb8)]
    [InlineData(TextureFormat.Bc6hUf16, PixelFormat.RgbF16)]
    [InlineData(TextureFormat.Bc6hSf16, PixelFormat.RgbF16)]
    [InlineData(TextureFormat.Bc7Unorm, PixelFormat.Rgba8)]
    [InlineData(TextureFormat.Astc6x5Unorm, PixelFormat.Rgba8)]
    [InlineData(TextureFormat.R8G8B8A8Unorm, PixelFormat.Unknown)]
    [InlineData(TextureFormat.Unknown, PixelFormat.Unknown)]
    public void GetDecodedFormat_ReportsNaturalLayout(TextureFormat format, PixelFormat expected)
    {
        Assert.Equal(expected, TextureDecoder.GetDecodedFormat(format));
        Assert.Equal(expected != PixelFormat.Unknown, TextureDecoder.CanDecode(format));
    }

    [Fact]
    public void DecodeBc6h_MatchesDdsDecoder()
    {
        // The DDS decoder and TextureDecoder share one block decoder, so a BC6H surface expanded
        // either way must produce the same half floats.
        string path = TestFiles.PolyHaven("BC6U.dds");
        using Image image = Image.Load(path);
        TextureData texture = TextureData.Load(path);

        Assert.Equal(TextureFormat.Bc6hUf16, texture.Format);
        Assert.Equal(PixelFormat.RgbF16, image.PixelFormat);

        TextureLevel level = texture.Level(0)!;
        byte[] decoded = TextureDecoder.Decode(level.Bytes.Span, level.Width, level.Height, texture.Format,
                                               TextureDecoder.GetDecodedFormat(texture.Format));

        ImageFrame frame = image.RootFrame;
        for (int y = 0; y < frame.Height; y++)
        {
            int rowBytes = frame.Width * 6;
            Assert.True(frame.GetRow(y)[..rowBytes].SequenceEqual(decoded.AsSpan(y * rowBytes, rowBytes)), $"Row {y} differs.");
        }
    }

    [Fact]
    public void DecodeBc6h_ToRgba8_ClampsHalves()
    {
        TextureData texture = TextureData.Load(TestFiles.PolyHaven("BC6U.dds"));
        TextureLevel level = texture.Level(0)!;

        byte[] halves = TextureDecoder.Decode(level.Bytes.Span, level.Width, level.Height, texture.Format, PixelFormat.RgbF16);
        byte[] rgba = TextureDecoder.Decode(level.Bytes.Span, level.Width, level.Height, texture.Format);

        byte[] expected = new byte[rgba.Length];
        PixelConverter.ConvertRow(halves, PixelFormat.RgbF16, expected, PixelFormat.Rgba8, level.Width * level.Height);
        Assert.Equal(expected, rgba);
    }

    [Fact]
    public void DecodeBc4_ExpandsToGrey()
    {
        // A BC4 block with both endpoints at 200 decodes to 200 everywhere.
        byte[] block = [200, 200, 0, 0, 0, 0, 0, 0];

        byte[] grey = TextureDecoder.Decode(block, 4, 4, TextureFormat.Bc4Unorm, PixelFormat.L8);
        Assert.All(grey, value => Assert.Equal(200, value));

        byte[] rgba = TextureDecoder.Decode(block, 4, 4, TextureFormat.Bc4Unorm);
        for (int i = 0; i < 16; i++)
            Assert.Equal(new byte[] { 200, 200, 200, 255 }, rgba.AsSpan(i * 4, 4).ToArray());
    }

    [Fact]
    public void Decode_WithStride_LeavesPaddingUntouched()
    {
        byte[] source = Pixels(5, 7);
        byte[] encoded = TextureEncoder.Encode(source, 5, 7, TextureFormat.Bc1Unorm);
        byte[] tight = TextureDecoder.Decode(encoded, 5, 7, TextureFormat.Bc1Unorm, PixelFormat.Rgb8);

        const int stride = 20;
        byte[] padded = new byte[stride * 7];
        Array.Fill(padded, (byte)0xAB);
        TextureDecoder.Decode(encoded, 5, 7, TextureFormat.Bc1Unorm, padded, stride, PixelFormat.Rgb8);

        for (int y = 0; y < 7; y++)
        {
            Assert.Equal(tight.AsSpan(y * 15, 15).ToArray(), padded.AsSpan(y * stride, 15).ToArray());
            Assert.All(padded.AsSpan((y * stride) + 15, 5).ToArray(), value => Assert.Equal(0xAB, value));
        }
    }

    [Theory]
    [InlineData(PixelFormat.Rgb8, TextureFormat.Bc1Unorm)]
    [InlineData(PixelFormat.L8, TextureFormat.Bc4Unorm)]
    [InlineData(PixelFormat.Rgba16, TextureFormat.Bc7Unorm)]
    [InlineData(PixelFormat.RgbaF32, TextureFormat.Bc3Unorm)]
    [InlineData(PixelFormat.Rgb8, TextureFormat.Astc6x5Unorm)]
    public void Encode_FromOtherLayout_MatchesConvertingFirst(PixelFormat sourceFormat, TextureFormat format)
    {
        // Odd sizes exercise the clamped edge rows and columns of the converted strip.
        const int width = 13;
        const int height = 11;

        byte[] rgba = Pixels(width, height);
        byte[] source = new byte[width * height * sourceFormat.BytesPerPixel()];
        PixelConverter.ConvertRow(rgba, PixelFormat.Rgba8, source, sourceFormat, width * height);

        // The reference: convert the whole image to RGBA8 up front, then encode.
        byte[] converted = new byte[width * height * 4];
        PixelConverter.ConvertRow(source, sourceFormat, converted, PixelFormat.Rgba8, width * height);
        byte[] expected = TextureEncoder.Encode(converted, width, height, format);

        byte[] actual = TextureEncoder.Encode(source, width, height, sourceFormat, format);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Encode_FromPaddedOtherLayout_MatchesTightRows()
    {
        const int width = 9;
        const int height = 6;
        const int rowBytes = width * 3;
        const int stride = rowBytes + 7;

        byte[] tight = new byte[rowBytes * height];
        new Random(42).NextBytes(tight);

        byte[] padded = new byte[stride * height];
        for (int y = 0; y < height; y++)
            tight.AsSpan(y * rowBytes, rowBytes).CopyTo(padded.AsSpan(y * stride));

        byte[] expected = TextureEncoder.Encode(tight, width, height, PixelFormat.Rgb8, TextureFormat.Bc7Unorm);
        byte[] actual = new byte[expected.Length];
        TextureEncoder.Encode(padded, width, height, stride, PixelFormat.Rgb8, TextureFormat.Bc7Unorm, actual);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Encode_RejectsUnknownSourceFormat()
    {
        Assert.Throws<ArgumentException>(() =>
            TextureEncoder.Encode(new byte[64], 4, 4, PixelFormat.Unknown, TextureFormat.Bc1Unorm));
    }

    // Returns smooth, opaque-ish RGBA8 pixels so every block encoder has structure to work with.
    private static byte[] Pixels(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = ((y * width) + x) * 4;
                pixels[at] = (byte)(x * 255 / width);
                pixels[at + 1] = (byte)(y * 255 / height);
                pixels[at + 2] = (byte)((x + y) * 7);
                pixels[at + 3] = (byte)(255 - (x * 3));
            }
        }

        return pixels;
    }
}
