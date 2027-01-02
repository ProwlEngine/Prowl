// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Prowl.Aperture.Tests;

/// <summary>
/// Checks that decoders report what their files say about colour space, alpha mode and row
/// order, and that <see cref="DecodeOptions"/> overrides relabel without touching the pixels.
/// </summary>
public class PixelMeaningTests
{
    // ---- PNG -----------------------------------------------------------------------------

    [Fact]
    public void Png_WithNoColourChunks_IsUnspecifiedAndStraight()
    {
        byte[] png = MakePng();

        ImageInfo info = Image.Identify(png);
        Assert.Equal(ColorSpace.Unspecified, info.ColorSpace);
        Assert.Equal(AlphaMode.Straight, info.Alpha);

        using Image image = Image.Load(png, new DecodeOptions { FallbackColorSpace = ColorSpace.Unspecified });
        Assert.Equal(ColorSpace.Unspecified, image.ColorSpace);
        Assert.Equal(AlphaMode.Straight, image.Alpha);
        Assert.Equal(RowOrder.TopFirst, image.RowOrder);
        Assert.Equal(AlphaMode.Straight, image.RootFrame.Alpha);
    }

    [Fact]
    public void FallbackColorSpace_IsSrgbAndOnlyAppliesWhereNothingElseSays()
    {
        byte[] linearGamma = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(linearGamma, 100000);
        byte[] silent = MakePng(), linear = MakePng(Chunk("gAMA", linearGamma));

        Assert.Equal(ColorSpace.Srgb, Loaded(silent, ColorSpace.Unspecified));
        Assert.Equal(ColorSpace.LinearSrgb, Loaded(linear, ColorSpace.Unspecified));
        Assert.Equal(ColorSpace.LinearSrgb, Loaded(silent, ColorSpace.LinearSrgb));

        static ColorSpace Loaded(byte[] png, ColorSpace asked)
        {
            using Image image = Image.Load(png, new DecodeOptions { ColorSpace = asked });
            Assert.Equal(image.ColorSpace, image.RootFrame.ColorSpace);
            return image.ColorSpace;
        }
    }

    [Fact]
    public void Png_WithSrgbChunk_IsSrgb()
    {
        byte[] png = MakePng(Chunk("sRGB", [0]));
        Assert.Equal(ColorSpace.Srgb, Image.Identify(png).ColorSpace);

        using Image image = Image.Load(png);
        Assert.Equal(ColorSpace.Srgb, image.ColorSpace);
        Assert.Equal(ColorSpace.Srgb, image.RootFrame.ColorSpace);
    }

    [Theory]
    [InlineData(45455u, ColorSpace.Srgb)]
    [InlineData(45454u, ColorSpace.Srgb)]
    [InlineData(100000u, ColorSpace.LinearSrgb)]
    [InlineData(55555u, ColorSpace.Unspecified)]
    public void Png_WithGammaChunk_ReadsTheGamma(uint gamma, ColorSpace expected)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(payload, gamma);

        Assert.Equal(expected, Image.Identify(MakePng(Chunk("gAMA", payload))).ColorSpace);
    }

    [Fact]
    public void Png_WithProfile_IgnoresTheGammaItOverrides()
    {
        byte[] gamma = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(gamma, 100000);
        byte[] png = MakePng(Chunk("iCCP", "icc\0\0"u8.ToArray()), Chunk("gAMA", gamma));

        Assert.Equal(ColorSpace.Unspecified, Image.Identify(png).ColorSpace);
    }

    [Fact]
    public void Png_WithSrgbChunkAndProfile_IsSrgb()
    {
        byte[] png = MakePng(Chunk("sRGB", [0]), Chunk("iCCP", "icc\0\0"u8.ToArray()));
        Assert.Equal(ColorSpace.Srgb, Image.Identify(png).ColorSpace);
    }

    // ---- Overrides -----------------------------------------------------------------------

    [Fact]
    public void Overrides_RelabelTheFramesButNotTheInfoOrThePixels()
    {
        byte[] png = MakePng(Chunk("sRGB", [0]));

        using Image plain = Image.Load(png);
        using Image relabelled = Image.Load(png, new DecodeOptions
        {
            ColorSpace = ColorSpace.LinearSrgb,
            Alpha = AlphaMode.Premultiplied,
            TargetAlpha = AlphaMode.Unspecified,
        });

        Assert.Equal(ColorSpace.LinearSrgb, relabelled.ColorSpace);
        Assert.Equal(AlphaMode.Premultiplied, relabelled.Alpha);
        Assert.All(relabelled.Frames, f => Assert.Equal(ColorSpace.LinearSrgb, f.ColorSpace));
        Assert.All(relabelled.Frames, f => Assert.Equal(AlphaMode.Premultiplied, f.Alpha));

        // The info is what the file says, whatever the caller asked the frames to report.
        Assert.Equal(ColorSpace.Srgb, relabelled.Info.ColorSpace);
        Assert.Equal(AlphaMode.Straight, relabelled.Info.Alpha);

        Assert.True(plain.Pixels.SequenceEqual(relabelled.Pixels));
    }

    [Fact]
    public void Overrides_AlsoApplyWhenTheFileSaysNothing()
    {
        using Image image = Image.Load(MakePng(), new DecodeOptions { ColorSpace = ColorSpace.Srgb });
        Assert.Equal(ColorSpace.Srgb, image.RootFrame.ColorSpace);
    }

    // ---- Row order -----------------------------------------------------------------------

    [Fact]
    public void RowOrder_BottomFirst_ReversesTheRowsAndIsReported()
    {
        byte[] png = MakePng();

        using Image top = Image.Load(png);
        using Image bottom = Image.Load(png, new DecodeOptions { RowOrder = RowOrder.BottomFirst });

        Assert.Equal(RowOrder.BottomFirst, bottom.RowOrder);
        Assert.Equal(RowOrder.BottomFirst, bottom.RootFrame.RowOrder);
        Assert.True(top.RootFrame.GetRow(0).SequenceEqual(bottom.RootFrame.GetRow(1)));
        Assert.True(top.RootFrame.GetRow(1).SequenceEqual(bottom.RootFrame.GetRow(0)));
    }

#pragma warning disable CS0618 // The obsolete alias is what is under test.
    [Fact]
    public void FromPixels_RefusesAnUnspecifiedRowOrder()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Image.FromPixels(new byte[8], 1, 2, PixelFormat.Rgba8, rowOrder: RowOrder.Unspecified));

        using Image image = Image.FromPixels(new byte[8], 1, 2, PixelFormat.Rgba8);
        Assert.Equal(RowOrder.TopFirst, image.RowOrder);
    }

    [Fact]
    public void DecodeOptions_RefuseAnUnspecifiedRowOrder()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DecodeOptions { RowOrder = RowOrder.Unspecified });
        Assert.Equal(RowOrder.TopFirst, new DecodeOptions().RowOrder);
    }

    [Fact]
    public void FlipVertically_IsAnAliasForRowOrder()
    {
        DecodeOptions options = new() { FlipVertically = true };
        Assert.Equal(RowOrder.BottomFirst, options.RowOrder);

        options.RowOrder = RowOrder.TopFirst;
        Assert.False(options.FlipVertically);
    }
#pragma warning restore CS0618

    // ---- Radiance HDR and OpenEXR --------------------------------------------------------

    [Fact]
    public void Hdr_IsLinear()
    {
        byte[] hdr = MakeHdr(128, 128, 128, 128);
        Assert.Equal(ColorSpace.LinearSrgb, Image.Identify(hdr).ColorSpace);

        using Image image = Image.Load(hdr);
        Assert.Equal(ColorSpace.LinearSrgb, image.RootFrame.ColorSpace);
    }

    // ---- Target alpha --------------------------------------------------------------------

    [Theory]
    [InlineData(ColorSpace.Srgb, 164)]        // the default: divided in linear light
    [InlineData(ColorSpace.Unspecified, 230)] // divided as stored
    public void TargetAlpha_ByDefault_DividesPremultipliedColourOut(ColorSpace fallback, int expected)
    {
        // Half-transparent grey of 123, stored premultiplied in a DDS that names no colour space.
        DecodeOptions options = new() { TargetPixelFormat = PixelFormat.Rgba8 };
        Assert.Equal(ColorSpace.Srgb, options.FallbackColorSpace);
        options.FallbackColorSpace = fallback;
        using Image image = Image.Load(MakeDxt2(alphaNibble: 8, colour565: 0x7BEF), options);

        Assert.Equal(AlphaMode.Straight, image.Alpha);
        Assert.Equal(AlphaMode.Straight, image.RootFrame.Alpha);
        Assert.Equal(AlphaMode.Premultiplied, image.Info.Alpha);
        Assert.InRange(image.Pixels[0], expected - 3, expected + 3);
        Assert.Equal(0x88, image.Pixels[3]);
    }

    [Fact]
    public void TargetAlpha_ByDefault_AppliesWithoutOptions()
    {
        using Image image = Image.Load(MakeDx10Dds(29, 2));

        Assert.Equal(AlphaMode.Straight, image.Alpha);
        Assert.InRange(image.Pixels[0], 222, 224);
    }

    [Fact]
    public void TargetAlpha_AppliesWhenADecoderIsCalledDirectly()
    {
        IImageDecoder decoder = ImageDecoderRegistry.Get(ImageFormat.Dds)!;
        Assert.True(decoder.TryDecode(MakeDx10Dds(29, 2), new DecodeOptions(), out Image? image, out _));
        using (image)
        {
            Assert.Equal(AlphaMode.Straight, image.Alpha);
            Assert.Equal(AlphaMode.Straight, image.RootFrame.Alpha);
            Assert.InRange(image.Pixels[0], 222, 224);
        }
    }

    [Fact]
    public void TargetAlpha_ConvertsSrgbColourInLinearLight()
    {
        // sRGB 200 at alpha 200 is 0.578 of light over 0.784 of coverage: 0.737 of light, sRGB 223. Dividing the stored
        // value would give 255.
        using Image image = Image.Load(MakeDx10Dds(29, 2), new DecodeOptions { TargetAlpha = AlphaMode.Straight });

        Assert.InRange(image.Pixels[0], 222, 224);
        Assert.Equal(200, image.Pixels[3]);
    }

    [Fact]
    public void TargetAlpha_Premultiplied_MultipliesStraightColour()
    {
        using Image source = Image.FromPixels([128, 64, 0, 200], 1, 1, PixelFormat.Rgba8);
        byte[] png = source.Encode(new EncodeOptions { Format = ImageFormat.Png });

        using Image image = Image.Load(png, new DecodeOptions
        {
            ColorSpace = ColorSpace.LinearSrgb,
            TargetAlpha = AlphaMode.Premultiplied,
        });

        Assert.Equal(AlphaMode.Premultiplied, image.Alpha);
        Assert.Equal([100, 50, 0, 200], image.Pixels.ToArray());
    }

    [Fact]
    public void TargetAlpha_ConvertsFromWhatAlphaSays()
    {
        // Told the premultiplied DDS is straight, there is nothing to convert.
        using Image plain = Image.Load(MakeDxt2(alphaNibble: 8, colour565: 0x7BEF), new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8, TargetAlpha = AlphaMode.Unspecified });
        using Image image = Image.Load(MakeDxt2(alphaNibble: 8, colour565: 0x7BEF), new DecodeOptions
        {
            TargetPixelFormat = PixelFormat.Rgba8,
            Alpha = AlphaMode.Straight,
            TargetAlpha = AlphaMode.Straight,
        });

        Assert.Equal(plain.Pixels.ToArray(), image.Pixels.ToArray());
    }

    [Fact]
    public void TargetAlpha_OnlyRelabelsAnImageWithoutAlpha()
    {
        using Image source = Image.FromPixels([10, 20, 30], 1, 1, PixelFormat.Rgb8);
        byte[] png = source.Encode(new EncodeOptions { Format = ImageFormat.Png });

        using Image image = Image.Load(png, new DecodeOptions { TargetAlpha = AlphaMode.Premultiplied });

        Assert.Equal(AlphaMode.Premultiplied, image.RootFrame.Alpha);
        Assert.Equal([10, 20, 30], image.Pixels.ToArray());
    }

    [Fact]
    public void Exr_IsLinearAndPremultiplied()
    {
        ImageInfo info = Image.Identify(MakeExr(0.25f));
        Assert.Equal(ColorSpace.LinearSrgb, info.ColorSpace);
        Assert.Equal(AlphaMode.Premultiplied, info.Alpha);
    }

    // ---- DDS -----------------------------------------------------------------------------

    [Theory]
    [InlineData("BC6U.dds")]
    [InlineData("RgbaF16.dds")]
    public void Dds_FloatFormats_AreLinear(string file)
    {
        Assert.Equal(ColorSpace.LinearSrgb, Image.Identify(TestFiles.PolyHaven(file)).ColorSpace);
    }

    [Theory]
    [InlineData(28u, 0u, ColorSpace.Unspecified, AlphaMode.Unspecified)]
    [InlineData(29u, 1u, ColorSpace.Srgb, AlphaMode.Straight)]
    [InlineData(29u, 2u, ColorSpace.Srgb, AlphaMode.Premultiplied)]
    [InlineData(28u, 3u, ColorSpace.Unspecified, AlphaMode.Unspecified)]
    public void Dds_ExtendedHeader_ReadsSrgbAndAlphaMode(uint dxgi, uint alphaMode, ColorSpace space, AlphaMode alpha)
    {
        byte[] dds = MakeDx10Dds(dxgi, alphaMode);

        ImageInfo info = Image.Identify(dds);
        Assert.Equal(space, info.ColorSpace);
        Assert.Equal(alpha, info.Alpha);

        using Image image = Image.Load(dds, new DecodeOptions
        {
            FallbackColorSpace = ColorSpace.Unspecified,
            TargetAlpha = AlphaMode.Unspecified,
        });
        Assert.Equal(space, image.RootFrame.ColorSpace);
        Assert.Equal(alpha, image.RootFrame.Alpha);
    }

    [Fact]
    public void Dds_Dxt2_KeepsPremultipliedColour()
    {
        // Half-transparent mid grey, stored premultiplied. Dividing the alpha back out would
        // brighten the grey to well over 200.
        using Image image = Image.Load(MakeDxt2(alphaNibble: 8, colour565: 0x7BEF),
                                       new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8, TargetAlpha = AlphaMode.Unspecified });

        Assert.Equal(AlphaMode.Premultiplied, image.Alpha);
        ReadOnlySpan<byte> pixel = image.Pixels[..4];
        Assert.InRange(pixel[0], 118, 128);
        Assert.Equal(0x88, pixel[3]);
    }

    // ---- TIFF ----------------------------------------------------------------------------

    [Theory]
    [InlineData(1, AlphaMode.Premultiplied)]
    [InlineData(2, AlphaMode.Straight)]
    public void Tiff_ReadsExtraSamples_AndKeepsTheColourAsStored(ushort extraSample, AlphaMode expected)
    {
        byte[] tiff = MakeTiff(extraSample, [64, 64, 64, 128]);
        Assert.Equal(expected, Image.Identify(tiff).Alpha);

        using Image image = Image.Load(tiff, new DecodeOptions { TargetAlpha = AlphaMode.Unspecified });
        Assert.Equal(expected, image.RootFrame.Alpha);
        Assert.Equal([64, 64, 64, 128], image.Pixels[..4].ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatFiles_ThatSayNothing_AreLinear(bool psd)
    {
        byte[] file = psd ? MakeFloatPsd(0.25f) : MakeFloatTiff(0.25f);
        Assert.Equal(ColorSpace.LinearSrgb, Image.Identify(file).ColorSpace);

        using Image image = Image.Load(file);
        Assert.Equal(ColorSpace.LinearSrgb, image.RootFrame.ColorSpace);
        Assert.Equal(0.25f, image.RootFrame.AsSpan<float>()[0]);
    }

    // ---- Saving --------------------------------------------------------------------------

    [Fact]
    public void Save_LinearFloatToPng_EncodesTheSrgbCurve()
    {
        using Image hdr = Image.Load(MakeHdr(128, 64, 16, 128));
        ReadOnlySpan<float> linear = MemoryMarshal.Cast<byte, float>(hdr.Pixels);

        using MemoryStream stream = new();
        Assert.True(hdr.TrySave(stream, new EncodeOptions { Format = ImageFormat.Png }, out _));

        using Image png = Image.Load(stream.ToArray(), new DecodeOptions { TargetPixelFormat = PixelFormat.Rgb8 });
        for (int c = 0; c < 3; c++)
            Assert.Equal(ReferenceSrgbByte(linear[c]), png.Pixels[c]);
    }

    [Fact]
    public void Save_BottomFirstFrame_WritesTheTopRowFirst()
    {
        byte[] png = MakePng();
        using Image top = Image.Load(png);
        using Image bottom = Image.Load(png, new DecodeOptions { RowOrder = RowOrder.BottomFirst });

        using MemoryStream stream = new();
        Assert.True(bottom.TrySave(stream, new EncodeOptions { Format = ImageFormat.Png }, out _));

        using Image reloaded = Image.Load(stream.ToArray());
        Assert.True(top.Pixels.SequenceEqual(reloaded.Pixels));
    }

    [Theory]
    [InlineData(ColorSpace.LinearSrgb, 128)]
    [InlineData(ColorSpace.Srgb, 90)]
    public void Save_Png_WritesPremultipliedColourStraight(ColorSpace colorSpace, int expected)
    {
        // 64 at alpha 128 is half covered: 128 as stored values, and in linear light sRGB 90.
        byte[] pixels = [64, 0, 0, 128];
        using Image image = Image.FromPixels(pixels, 1, 1, PixelFormat.Rgba8, colorSpace: colorSpace,
                                            alpha: AlphaMode.Premultiplied);

        using Image reloaded = Image.Load(image.Encode(new EncodeOptions { Format = ImageFormat.Png }));

        Assert.InRange(reloaded.Pixels[0], expected - 1, expected + 1);
        Assert.Equal(128, reloaded.Pixels[3]);
        Assert.Equal(pixels, image.Pixels.ToArray());
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(1024, 2)]
    public void Load_AnimatedPng_AlwaysReadsTheFirstFrame(int maxFrames, int expected)
    {
        using Image image = Image.Load(MakeAnimatedPng(), new DecodeOptions { DecodeAllFrames = true, MaxFrames = maxFrames });

        Assert.Equal(expected, image.Frames.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Load_Stream_ReadsFromTheCurrentPositionToTheEnd(bool exposesItsBuffer)
    {
        byte[] file = [9, 9, 9, 9, .. MakePng()];
        using MemoryStream stream = new(file, 0, file.Length, writable: false, publiclyVisible: exposesItsBuffer);
        stream.Position = 4;

        using Image image = Image.Load(stream);

        Assert.Equal(ImageFormat.Png, image.Format);
        Assert.Equal(stream.Length, stream.Position);
        Assert.False(Image.TryLoad(stream, null, out _, out _));
    }

    [Theory]
    [InlineData(PixelFormat.Rgb8)]
    [InlineData(PixelFormat.L8)]
    public void Save_Png_StraightensPremultipliedColourBeforeDroppingAlpha(PixelFormat target)
    {
        byte[] pixels = [64, 64, 64, 128];
        using Image image = Image.FromPixels(pixels, 1, 1, PixelFormat.Rgba8, colorSpace: ColorSpace.LinearSrgb,
                                            alpha: AlphaMode.Premultiplied);

        using Image reloaded = Image.Load(image.Encode(new EncodeOptions { Format = ImageFormat.Png, TargetPixelFormat = target }));

        // Half in linear light, which is 188 in sRGB.
        Assert.InRange(reloaded.Pixels[0], 187, 189);
        Assert.Equal(pixels, image.Pixels.ToArray());
    }

#pragma warning disable CS0618 // The obsolete option is what is under test.
    [Theory]
    [InlineData(RowOrder.TopFirst, false, false)]
    [InlineData(RowOrder.TopFirst, true, true)]
    [InlineData(RowOrder.BottomFirst, false, false)]
    [InlineData(RowOrder.BottomFirst, true, true)]
    public void Save_FlipVertically_FlipsOnTopOfTheRowOrder(RowOrder rowOrder, bool flip, bool expectUpsideDown)
    {
        byte[] png = MakePng();
        using Image top = Image.Load(png);
        using Image image = Image.Load(png, new DecodeOptions { RowOrder = rowOrder });

        using MemoryStream stream = new();
        Assert.True(image.TrySave(stream, new EncodeOptions { Format = ImageFormat.Png, FlipVertically = flip }, out _));

        using Image reloaded = Image.Load(stream.ToArray());
        using Image expected = Image.Load(png, new DecodeOptions { RowOrder = expectUpsideDown ? RowOrder.BottomFirst : RowOrder.TopFirst });
        Assert.True(expected.Pixels.SequenceEqual(reloaded.Pixels));
        Assert.Equal(expectUpsideDown, !top.Pixels.SequenceEqual(reloaded.Pixels));
    }

    [Fact]
    public void EncodeOptions_Clone_CopiesFlipVertically()
    {
        Assert.True(new EncodeOptions { FlipVertically = true }.Clone().FlipVertically);
    }
#pragma warning restore CS0618

    [Fact]
    public void FromPixels_LabelsTheImageFramesAndInfo()
    {
        byte[] pixels = [1, 2, 3, 4, 5, 6, 7, 8];
        using Image image = Image.FromPixels(pixels, 1, 2, PixelFormat.Rgba8, colorSpace: ColorSpace.Srgb,
                                            alpha: AlphaMode.Premultiplied, rowOrder: RowOrder.BottomFirst);

        Assert.Equal(ColorSpace.Srgb, image.ColorSpace);
        Assert.Equal(AlphaMode.Premultiplied, image.Alpha);
        Assert.Equal(RowOrder.BottomFirst, image.RowOrder);
        Assert.Equal(ColorSpace.Srgb, image.RootFrame.ColorSpace);
        Assert.Equal(AlphaMode.Premultiplied, image.RootFrame.Alpha);
        Assert.Equal(RowOrder.BottomFirst, image.RootFrame.RowOrder);
        Assert.Equal(ColorSpace.Srgb, image.Info.ColorSpace);
        Assert.Equal(AlphaMode.Premultiplied, image.Info.Alpha);
    }

    [Fact]
    public void Save_BottomFirstPixels_WritesTheTopRowFirst()
    {
        byte[] png = MakePng();
        using Image top = Image.Load(png);
        using Image bottom = Image.Load(png, new DecodeOptions { RowOrder = RowOrder.BottomFirst });

        using Image wrapped = Image.FromPixels(bottom.Pixels, 2, 2, PixelFormat.Rgba8, rowOrder: RowOrder.BottomFirst);
        using MemoryStream stream = new();
        Assert.True(wrapped.TrySave(stream, new EncodeOptions { Format = ImageFormat.Png }, out _));

        using Image reloaded = Image.Load(stream.ToArray());
        Assert.True(top.Pixels.SequenceEqual(reloaded.Pixels));
    }

    // ---- Builders ------------------------------------------------------------------------

    /// <summary>A PNG with two animation frames, the first of which is also its still image.</summary>
    private static byte[] MakeAnimatedPng()
    {
        byte[] first = MakePng(Chunk("acTL", [0, 0, 0, 2, 0, 0, 0, 0]), Chunk("fcTL", FrameControl(0)));
        int imageData = first.AsSpan().IndexOf("IDAT"u8);
        int length = BinaryPrimitives.ReadInt32BigEndian(first.AsSpan(imageData - 4));

        // The second frame repeats the first's pixels, and goes before the 12 byte end chunk.
        byte[] second = Chunk("fdAT", [0, 0, 0, 2, .. first.AsSpan(imageData + 4, length)]);
        return [.. first[..^12], .. Chunk("fcTL", FrameControl(1)), .. second, .. first[^12..]];

        // Sequence number, width, height, x, y, a 1/10 s delay, then no disposal or blending.
        static byte[] FrameControl(byte sequence) =>
            [0, 0, 0, sequence, 0, 0, 0, 2, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 10, 0, 0];
    }

    /// <summary>A 2x2 RGBA PNG with distinct rows and the given chunks placed after IHDR.</summary>
    private static byte[] MakePng(params byte[][] chunks)
    {
        byte[] pixels =
        [
            255, 0, 0, 255,   0, 255, 0, 128,
            0, 0, 255, 64,    10, 20, 30, 0,
        ];

        using Image source = Image.FromPixels(pixels, 2, 2, PixelFormat.Rgba8);
        using MemoryStream stream = new();
        Assert.True(source.TrySave(stream, new EncodeOptions { Format = ImageFormat.Png }, out _));
        byte[] encoded = stream.ToArray();

        // Signature and IHDR take the first 33 bytes; every colour chunk belongs straight after.
        const int AfterHeader = 8 + 25;
        List<byte> result = [.. encoded.AsSpan(0, AfterHeader)];
        foreach (byte[] chunk in chunks)
            result.AddRange(chunk);
        result.AddRange(encoded.AsSpan(AfterHeader).ToArray());
        return [.. result];
    }

    /// <summary>One PNG chunk with its length and CRC.</summary>
    private static byte[] Chunk(string type, byte[] payload)
    {
        byte[] chunk = new byte[12 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)payload.Length);
        Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
        payload.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + payload.Length), Crc(chunk.AsSpan(4, 4 + payload.Length)));
        return chunk;
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>A 1x1 flat Radiance file holding one RGBE pixel.</summary>
    private static byte[] MakeHdr(byte r, byte g, byte b, byte e)
    {
        byte[] header = Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 1 +X 1\n");
        return [.. header, r, g, b, e];
    }

    /// <summary>A 1x1 uncompressed scanline OpenEXR file with one float channel.</summary>
    private static byte[] MakeExr(float value)
    {
        List<byte> data = [0x76, 0x2F, 0x31, 0x01, 2, 0, 0, 0];

        void Attribute(string name, string type, byte[] payload)
        {
            data.AddRange(Encoding.ASCII.GetBytes(name + "\0" + type + "\0"));
            data.AddRange(BitConverter.GetBytes(payload.Length));
            data.AddRange(payload);
        }

        // One channel, "R": float samples, not perceptually linear, sampled every pixel.
        byte[] channels = [(byte)'R', 0, 2, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0];
        Attribute("channels", "chlist", channels);
        Attribute("compression", "compression", [0]);
        Attribute("dataWindow", "box2i", new byte[16]);
        Attribute("displayWindow", "box2i", new byte[16]);
        Attribute("lineOrder", "lineOrder", [0]);
        Attribute("pixelAspectRatio", "float", BitConverter.GetBytes(1f));
        Attribute("screenWindowCenter", "v2f", new byte[8]);
        Attribute("screenWindowWidth", "float", BitConverter.GetBytes(1f));
        data.Add(0);

        long blockOffset = data.Count + 8;
        data.AddRange(BitConverter.GetBytes(blockOffset));
        data.AddRange(BitConverter.GetBytes(0));
        data.AddRange(BitConverter.GetBytes(4));
        data.AddRange(BitConverter.GetBytes(value));
        return [.. data];
    }

    /// <summary>The 128-byte DDS header for a 4x4 single-level surface with the given pixel format block.</summary>
    private static byte[] DdsHeader(uint pixelFormatFlags, string fourCc)
    {
        byte[] header = new byte[128];
        Encoding.ASCII.GetBytes("DDS ", header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), 124);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 0x1007);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 4);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(76), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80), pixelFormatFlags);
        Encoding.ASCII.GetBytes(fourCc, header.AsSpan(84));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(108), 0x1000);
        return header;
    }

    /// <summary>A 4x4 DDS with an extended header naming an 8-bit RGBA format and an alpha mode.</summary>
    private static byte[] MakeDx10Dds(uint dxgi, uint alphaMode)
    {
        byte[] extended = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(extended, dxgi);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(extended.AsSpan(16), alphaMode);

        byte[] pixels = new byte[4 * 4 * 4];
        pixels.AsSpan().Fill(200);
        return [.. DdsHeader(4, "DX10"), .. extended, .. pixels];
    }

    /// <summary>A 4x4 DXT2 file of one BC2 block filled with a single colour and alpha.</summary>
    private static byte[] MakeDxt2(int alphaNibble, ushort colour565)
    {
        byte[] block = new byte[16];
        block.AsSpan(0, 8).Fill((byte)((alphaNibble << 4) | alphaNibble));
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(8), colour565);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(10), colour565);
        return [.. DdsHeader(4, "DXT2"), .. block];
    }

    /// <summary>A 1x1 uncompressed little-endian greyscale TIFF holding one 32 bit float.</summary>
    private static byte[] MakeFloatTiff(float value)
    {
        (ushort Tag, ushort Type, uint Value)[] entries =
        [
            (256, 3, 1),   // ImageWidth
            (257, 3, 1),   // ImageLength
            (258, 3, 32),  // BitsPerSample
            (259, 3, 1),   // Compression: none
            (262, 3, 1),   // Photometric: black is zero
            (273, 4, 134), // StripOffsets: after the 8 byte header and this directory
            (277, 3, 1),   // SamplesPerPixel
            (278, 3, 1),   // RowsPerStrip
            (279, 4, 4),   // StripByteCounts
            (339, 3, 3),   // SampleFormat: floating point
        ];

        byte[] file = new byte[138];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (ushort)entries.Length);
        for (int i = 0; i < entries.Length; i++)
        {
            Span<byte> entry = file.AsSpan(10 + (i * 12), 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], 1);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], entries[i].Value);
        }

        BinaryPrimitives.WriteSingleLittleEndian(file.AsSpan(134), value);
        return file;
    }

    /// <summary>A 1x1 uncompressed greyscale PSD holding one 32 bit float.</summary>
    private static byte[] MakeFloatPsd(float value)
    {
        // The header, three empty sections, the compression and the pixel.
        byte[] file = new byte[26 + 12 + 2 + 4];
        "8BPS"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(4), 1);   // version
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(12), 1);  // channels
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(14), 1);  // height
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(18), 1);  // width
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(22), 32); // depth
        BinaryPrimitives.WriteUInt16BigEndian(file.AsSpan(24), 1);  // greyscale
        BinaryPrimitives.WriteSingleBigEndian(file.AsSpan(40), value);
        return file;
    }

    /// <summary>A 1x1 uncompressed little-endian RGBA TIFF with the given ExtraSamples value.</summary>
    private static byte[] MakeTiff(ushort extraSample, byte[] pixel)
    {
        (ushort Tag, ushort Type, uint Count, uint Value)[] entries =
        [
            (256, 3, 1, 1),            // ImageWidth
            (257, 3, 1, 1),            // ImageLength
            (258, 3, 4, 0),            // BitsPerSample, at an offset filled in below
            (259, 3, 1, 1),            // Compression: none
            (262, 3, 1, 2),            // Photometric: RGB
            (273, 4, 1, 0),            // StripOffsets, filled in below
            (277, 3, 1, 4),            // SamplesPerPixel
            (278, 3, 1, 1),            // RowsPerStrip
            (279, 4, 1, 4),            // StripByteCounts
            (338, 3, 1, extraSample),  // ExtraSamples
        ];

        int ifdSize = 2 + (entries.Length * 12) + 4;
        uint bitsOffset = (uint)(8 + ifdSize);
        uint stripOffset = bitsOffset + 8;
        entries[2].Value = bitsOffset;
        entries[5].Value = stripOffset;

        byte[] file = new byte[stripOffset + 4];
        "II*\0"u8.CopyTo(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(8), (ushort)entries.Length);

        for (int i = 0; i < entries.Length; i++)
        {
            Span<byte> entry = file.AsSpan(10 + (i * 12), 12);
            BinaryPrimitives.WriteUInt16LittleEndian(entry, entries[i].Tag);
            BinaryPrimitives.WriteUInt16LittleEndian(entry[2..], entries[i].Type);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], entries[i].Count);
            if (entries[i].Type == 3 && entries[i].Count == 1)
                BinaryPrimitives.WriteUInt16LittleEndian(entry[8..], (ushort)entries[i].Value);
            else
                BinaryPrimitives.WriteUInt32LittleEndian(entry[8..], entries[i].Value);
        }

        for (int i = 0; i < 4; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan((int)bitsOffset + (i * 2)), 8);

        pixel.CopyTo(file, (int)stripOffset);
        return file;
    }

    /// <summary>The sRGB byte for a linear value, worked out in double precision.</summary>
    internal static byte ReferenceSrgbByte(double linear)
    {
        linear = Math.Clamp(linear, 0, 1);
        double encoded = linear <= 0.0031308 ? linear * 12.92 : (1.055 * Math.Pow(linear, 1 / 2.4)) - 0.055;
        return (byte)Math.Round(encoded * 255, MidpointRounding.AwayFromZero);
    }
}
