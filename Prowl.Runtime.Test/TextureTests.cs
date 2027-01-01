// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Runtime.Resources;

using Xunit;

using GAddress = Prowl.Graphite.SamplerAddressMode;
using GFilter = Prowl.Graphite.FilterMode;

namespace Prowl.Runtime.Test;

public class TextureTests
{
    [Theory]
    [InlineData(FilterMode.Point, GFilter.Point, GFilter.Point)]
    [InlineData(FilterMode.Bilinear, GFilter.Linear, GFilter.Point)]
    [InlineData(FilterMode.Trilinear, GFilter.Linear, GFilter.Linear)]
    public void Sampler_FilterMapsOntoGraphite(FilterMode filter, GFilter texel, GFilter mip)
    {
        Graphite.SamplerDescription sampler = GraphicsFormats.ToSampler(filter, WrapMode.Repeat, WrapMode.Repeat, WrapMode.Repeat, 5, 8);
        Assert.Equal(texel, sampler.MinFilter);
        Assert.Equal(texel, sampler.MagFilter);
        Assert.Equal(mip, sampler.MipFilter);
        Assert.Equal(4f, sampler.MaximumLod);
        Assert.Equal(filter == FilterMode.Point ? 0u : 8u, sampler.MaximumAnisotropy);
    }

    [Fact]
    public void Sampler_WrapIsPerAxis()
    {
        Graphite.SamplerDescription sampler = GraphicsFormats.ToSampler(FilterMode.Bilinear, WrapMode.Clamp, WrapMode.Mirror, WrapMode.Border, 1,
            border: TextureBorderColor.OpaqueWhite);
        Assert.Equal(GAddress.Clamp, sampler.AddressModeU);
        Assert.Equal(GAddress.Mirror, sampler.AddressModeV);
        Assert.Equal(GAddress.Border, sampler.AddressModeW);
        Assert.Equal(Graphite.SamplerBorderColor.OpaqueWhite, sampler.BorderColor);
        Assert.Equal(0f, sampler.MaximumLod);
    }

    [Fact]
    public void Srgb_OnlyAppliesToColourFormats()
    {
        Assert.Equal(Graphite.PixelFormat.R8_G8_B8_A8_UNorm_SRgb, GraphicsFormats.ToPixelFormat(TextureFormat.RGBA8, true));
        Assert.Equal(Graphite.PixelFormat.BC1_Rgba_UNorm_SRgb, GraphicsFormats.ToPixelFormat(TextureFormat.BC1, true));
        Assert.Equal(Graphite.PixelFormat.BC7_UNorm_SRgb, GraphicsFormats.ToPixelFormat(TextureFormat.BC7, true));
        Assert.Equal(Graphite.PixelFormat.ASTC_6x6_UNorm_SRgb, GraphicsFormats.ToPixelFormat(TextureFormat.ASTC6x6, true));
        Assert.True(new Texture2D(4, 4, TextureFormat.RGBA8, srgb: true).Srgb);
        Assert.True(new Texture2D(4, 4, TextureFormat.BC3, srgb: true).Srgb);
        Assert.False(new Texture2D(4, 4, TextureFormat.RGBA16Float, srgb: true).Srgb);
        Assert.False(new Texture2D(4, 4, TextureFormat.BC5, srgb: true).Srgb);
        Assert.False(new Texture2D(4, 4, TextureFormat.BC6H, srgb: true).Srgb);
    }

    [Theory]
    [InlineData(TextureFormat.RGBA8, 13u, 7u, 13 * 7 * 4)]
    [InlineData(TextureFormat.BC1, 13u, 7u, 4 * 2 * 8)]
    [InlineData(TextureFormat.BC5, 1u, 1u, 16)]
    [InlineData(TextureFormat.BC6H, 13u, 7u, 4 * 2 * 16)]
    [InlineData(TextureFormat.BC7, 13u, 7u, 4 * 2 * 16)]
    [InlineData(TextureFormat.ASTC6x6, 13u, 7u, 3 * 2 * 16)]
    [InlineData(TextureFormat.ASTC12x12, 1u, 1u, 16)]
    public void DataSize_CountsPartialEdgeBlocks(TextureFormat format, uint width, uint height, long expected)
        => Assert.Equal(expected, GraphicsFormats.DataSize(format, width, height));

    [Fact]
    public void CompressedImage_KeepsItsFormatAndEveryMipThroughSerialization()
    {
        byte[] pixels = new byte[37 * 21 * 4];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7);
        using Aperture.Image image = Aperture.Image.FromPixels(pixels, 37, 21, Aperture.PixelFormat.Rgba8);

        Texture2D texture = Texture2D.FromImage(image, mipmaps: true, srgb: true, TextureFormat.ASTC6x6, Aperture.TextureEncodeQuality.Fast);
        Assert.Equal(TextureFormat.ASTC6x6, texture.Format);
        Assert.True(texture.Srgb);
        Assert.Equal(6u, texture.MipCount);
        Assert.Equal(FilterMode.Trilinear, texture.Filter);

        EchoObject saved = Serializer.Serialize(texture);
        Assert.Equal(6, saved["Mips"].Count);
        Assert.Equal(7 * 4 * 16, saved["Mips"][0].ByteArrayValue.Length);
        Assert.Equal(16, saved["Mips"][5].ByteArrayValue.Length);

        Texture2D loaded = Serializer.Deserialize<Texture2D>(saved)!;
        Assert.Equal(TextureFormat.ASTC6x6, loaded.Format);
        Assert.Equal(6u, loaded.MipCount);
    }

    [Fact]
    public void CompressedSetData_MustStartAndEndOnABlock()
    {
        var texture = new Texture2D(10, 8, TextureFormat.BC1);
        Assert.Throws<System.ArgumentException>(() => texture.SetData(new byte[64], 2, 0, 4, 4));
        Assert.Throws<System.ArgumentException>(() => texture.SetData(new byte[64], 0, 0, 3, 4));
        texture.SetData(new byte[16], 8, 4, 2, 4);
    }

    [Fact]
    public void CompressedFormats_CannotBeWrittenOrRenderedInto()
    {
        Assert.Throws<System.ArgumentException>(() => new Texture2D(8, 8, TextureFormat.BC3, randomWrite: true));
        Assert.Throws<System.ArgumentException>(() => new RenderTexture(8, 8, false, [TextureFormat.ASTC4x4]));
    }

    [Fact]
    public void SingleChannelTextures_ReadBackAsGrey()
    {
        byte[]? rgba = new Texture2D(4, 2, TextureFormat.R8).GetMipRgba8();
        Assert.NotNull(rgba);
        Assert.Equal(4 * 2 * 4, rgba!.Length);
        Assert.Equal(255, rgba[3]);
    }

    [Fact]
    public void CompressedTexture_RefusesToFilterItsOwnMips()
        => Assert.Throws<System.InvalidOperationException>(() => new Texture2D(8, 8, TextureFormat.BC1).GenerateMipmaps());

    [Fact]
    public void SingleChannelMipChain_StoresL8LevelsAsR8()
    {
        using Aperture.Image top = Aperture.Image.FromPixels(new byte[] { 30, 40, 50, 60 }, 2, 2, Aperture.PixelFormat.L8);
        using Aperture.Image bottom = Aperture.Image.FromPixels(new byte[] { 45 }, 1, 1, Aperture.PixelFormat.L8);

        Texture2D texture = Texture2D.FromMipChain([top.RootFrame, bottom.RootFrame], false, TextureFormat.R8);
        Assert.Equal(TextureFormat.R8, texture.Format);
        Assert.Equal(2u, texture.MipCount);
    }

    [Fact]
    public void MipChain_RefusesLevelsTheFormatDoesNotStore()
    {
        using Aperture.Image rgba = Aperture.Image.FromPixels(new byte[16], 2, 2, Aperture.PixelFormat.Rgba8);
        Assert.Throws<System.ArgumentException>(() => Texture2D.FromMipChain([rgba.RootFrame], false, TextureFormat.R8));
    }

    [Fact]
    public void FromImage_TakesAnyPixelFormat()
    {
        // Headless, a texture reads back as zeros, so only the shape is checked here; Aperture's tests check the pixels.
        using Aperture.Image image = Aperture.Image.FromPixels(new byte[8 * 8 * 6], 8, 8, Aperture.PixelFormat.Rgb16);

        Texture2D texture = Texture2D.FromImage(image, mipmaps: true, srgb: false, TextureFormat.BC1, Aperture.TextureEncodeQuality.Fast);

        Assert.Equal(TextureFormat.BC1, texture.Format);
        Assert.Equal(4u, texture.MipCount);
    }

    [Fact]
    public void Texture2D_RoundTripKeepsSettingsAndMips()
    {
        var texture = new Texture2D(8, 4, TextureFormat.RGBA8, mipmaps: true, srgb: true)
        {
            Filter = FilterMode.Point,
            WrapU = WrapMode.Clamp,
            WrapV = WrapMode.Mirror,
            Anisotropy = 4,
        };
        Assert.Equal(4u, texture.MipCount);

        EchoObject saved = Serializer.Serialize(texture);
        Assert.Equal(4, saved["Mips"].Count);
        Assert.Equal(8 * 4 * 4, saved["Mips"][0].ByteArrayValue.Length);
        Assert.Equal(4, saved["Mips"][3].ByteArrayValue.Length);

        Texture2D loaded = Serializer.Deserialize<Texture2D>(saved)!;
        Assert.Equal(4u, loaded.MipCount);
        Assert.True(loaded.Srgb);
        Assert.Equal(FilterMode.Point, loaded.Filter);
        Assert.Equal(WrapMode.Clamp, loaded.WrapU);
        Assert.Equal(WrapMode.Mirror, loaded.WrapV);
        Assert.Equal(4u, loaded.Anisotropy);
    }

    [Fact]
    public void GenerateMipmaps_GivesAFullChain()
    {
        var texture = new Texture2D(16, 4);
        Assert.Equal(1u, texture.MipCount);
        texture.GenerateMipmaps();
        Assert.Equal(5u, texture.MipCount);
        texture.RecreateImage(2, 2);
        Assert.Equal(2u, texture.MipCount);
    }

    [Theory]
    [InlineData("Textures/Bricks Normal.png", false)]
    [InlineData("Textures/Worn Panel Surface.png", false)]
    [InlineData("Textures/Bricks Height.png", false)]
    [InlineData("Textures/Circuit Emission.png", true)]
    [InlineData("Textures/Checker.png", true)]
    public void RuntimeImporter_ColourUnlessTheNameNamesData(string path, bool colour)
        => Assert.Equal(colour, !TextureRuntimeImporter.NamesData(path));

    [Theory]
    [InlineData(Aperture.AlphaMode.Premultiplied, Aperture.PixelFormat.Rgba8, TextureFormat.RGBA8, true)]
    [InlineData(Aperture.AlphaMode.Premultiplied, Aperture.PixelFormat.Rgba16, TextureFormat.RGBA8, true)]
    [InlineData(Aperture.AlphaMode.Premultiplied, Aperture.PixelFormat.Rgba8, TextureFormat.BC7, true)]
    [InlineData(Aperture.AlphaMode.Straight, Aperture.PixelFormat.Rgba8, TextureFormat.RGBA8, false)]
    [InlineData(Aperture.AlphaMode.Unspecified, Aperture.PixelFormat.Rgba16, TextureFormat.BC7, false)]
    public void FromImage_SaysWhetherItsAlphaIsPremultiplied(Aperture.AlphaMode alpha, Aperture.PixelFormat pixels, TextureFormat format, bool premultiplied)
    {
        // RGBA8 goes up as it is, RGBA16 is converted first, and BC7 is compressed: every path keeps the image's alpha.
        using Aperture.Image image = Aperture.Image.FromPixels(new byte[4 * 4 * (pixels == Aperture.PixelFormat.Rgba16 ? 8 : 4)], 4, 4, pixels, alpha: alpha);

        Texture2D texture = Texture2D.FromImage(image, mipmaps: true, srgb: true, format, Aperture.TextureEncodeQuality.Fast);

        Assert.Equal(premultiplied, texture.IsPremultiplied);
    }

    [Theory]
    [InlineData(Aperture.AlphaMode.Premultiplied, true)]
    [InlineData(Aperture.AlphaMode.Straight, false)]
    public void MipChain_SaysWhetherItsAlphaIsPremultiplied(Aperture.AlphaMode alpha, bool premultiplied)
    {
        using Aperture.Image level = Aperture.Image.FromPixels(new byte[16], 2, 2, Aperture.PixelFormat.Rgba8, alpha: alpha);

        Texture2D texture = Texture2D.FromMipChain([level.RootFrame], true, TextureFormat.RGBA8);

        Assert.Equal(premultiplied, texture.IsPremultiplied);
    }

    /// <summary>A 2 by 2 Radiance file whose every pixel is 8, 4 and 2.</summary>
    private static byte[] HdrFile()
        => [.. "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 2\n"u8, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132];

    [Fact]
    public void FromStream_KeepsHighDynamicRangeAsLinearHalfFloats()
    {
        Texture2D texture = Texture2D.FromStream(new System.IO.MemoryStream(HdrFile()), mipmaps: true, srgb: true);

        Assert.Equal(TextureFormat.RGBA16Float, texture.Format);
        Assert.False(texture.Srgb);
        Assert.Equal(2u, texture.MipCount);
    }

    [Theory]
    [InlineData(TextureFormat.RGBA8, true, false)]
    [InlineData(TextureFormat.BC7, true, false)]
    [InlineData(TextureFormat.BC6H, true, true)]
    [InlineData(TextureFormat.RGBA16Float, true, true)]
    [InlineData(TextureFormat.RGBA16Float, false, false)]
    public void HoldsLinearColour_OnlyForColourWithoutAnSrgbForm(TextureFormat format, bool srgb, bool expected)
    {
        using Aperture.Image image = Aperture.Image.FromPixels(new byte[4 * 4 * 8], 4, 4, Aperture.PixelFormat.Rgba16);
        Texture2D texture = Texture2D.FromImage(image, srgb: srgb, format: format);

        Assert.Equal(expected, texture.HoldsLinearColour);

        Texture2D loaded = Serializer.Deserialize<Texture2D>(Serializer.Serialize(texture))!;
        Assert.Equal(expected, loaded.HoldsLinearColour);
        Assert.Equal(texture.Srgb, loaded.Srgb);
    }

    [Theory]
    [InlineData(TextureFormat.R16, Aperture.PixelFormat.L16)]
    [InlineData(TextureFormat.RGBA16, Aperture.PixelFormat.Rgba16)]
    [InlineData(TextureFormat.RGBA16Float, Aperture.PixelFormat.RgbaF16)]
    [InlineData(TextureFormat.R32Float, Aperture.PixelFormat.LF32)]
    [InlineData(TextureFormat.RGBA32Float, Aperture.PixelFormat.RgbaF32)]
    [InlineData(TextureFormat.BC6H, Aperture.PixelFormat.RgbF16)]
    public void WideFormats_TakeImagesAndReadBackAtTheirPrecision(TextureFormat format, Aperture.PixelFormat pixels)
    {
        using Aperture.Image image = Aperture.Image.FromPixels(new byte[8 * 4 * 6], 8, 4, Aperture.PixelFormat.Rgb16);

        Texture2D texture = Texture2D.FromImage(image, mipmaps: true, srgb: true, format);
        Assert.Equal(format, texture.Format);
        Assert.False(texture.Srgb);
        Assert.Equal(4u, texture.MipCount);

        using Aperture.Image read = texture.GetMipImage(1)!;
        Assert.Equal((4, 2, pixels), (read.Width, read.Height, read.PixelFormat));
        Assert.Equal(Aperture.ColorSpace.LinearSrgb, read.ColorSpace);
        Assert.Equal(8 * 4 * 4, texture.GetMipRgba8(colour: true)!.Length);
    }

    [Theory]
    [InlineData(TextureFormat.RGBA8, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.RGBA8, false, true, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.R8, false, true, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.R8, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.R8, true, false, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.BC4, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.BC4, false, true, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.BC5, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.BC7, true, false, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.BC7, false, true, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.BC6H, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.BC6H, true, false, Aperture.ColorSpace.LinearSrgb)]
    [InlineData(TextureFormat.RGBA16Float, true, true, Aperture.ColorSpace.Srgb)]
    [InlineData(TextureFormat.RGBA16Float, true, false, Aperture.ColorSpace.LinearSrgb)]
    public void Rgba8Readback_SaysHowItsBytesHoldColour(TextureFormat format, bool srgb, bool colour, Aperture.ColorSpace expected)
    {
        new Texture2D(4, 4, format, srgb: srgb).GetMipRgba8(out Aperture.ColorSpace colorSpace, colour: colour);

        Assert.Equal(expected, colorSpace);
    }

    [Fact]
    public void UNorm16_SurvivesHalfFloatsToWithinTheirPrecision()
    {
        ushort[] values = [0, 1, 1000, 32768, 65534, 65535];
        byte[] half = GraphicsFormats.UNorm16ToHalf(System.Runtime.InteropServices.MemoryMarshal.AsBytes<ushort>(values));
        ushort[] back = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(GraphicsFormats.HalfToUNorm16(half)).ToArray();

        Assert.Equal(0, back[0]);
        Assert.Equal(65535, back[5]);
        for (int i = 0; i < values.Length; i++) Assert.InRange(back[i], values[i] - 16, values[i] + 16);
    }
}
