// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Echo;
using Prowl.Editor.Importers;
using Prowl.Runtime;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

public class TextureImportFormatTests
{
    [Theory]
    [InlineData(TextureImportType.Default, TextureFormat.BC7)]
    [InlineData(TextureImportType.Sprite, TextureFormat.BC7)]
    [InlineData(TextureImportType.Cookie, TextureFormat.BC7)]
    [InlineData(TextureImportType.NormalMap, TextureFormat.BC5)]
    [InlineData(TextureImportType.SingleChannel, TextureFormat.BC4)]
    [InlineData(TextureImportType.LookupTable, TextureFormat.RGBA8)]
    public void Automatic_PicksFromType(TextureImportType type, TextureFormat expected)
        => Assert.Equal(expected, TextureImporter.FormatFor(TextureImportFormat.Automatic, TextureCompression.Balanced, type));

    [Theory]
    [InlineData(TextureImportType.Default, TextureFormat.RGBA8)]
    [InlineData(TextureImportType.SingleChannel, TextureFormat.R8)]
    public void NoCompression_StoresUncompressed(TextureImportType type, TextureFormat expected)
        => Assert.Equal(expected, TextureImporter.FormatFor(TextureImportFormat.ASTC4x4, TextureCompression.None, type));

    [Fact]
    public void AnExplicitFormatIsKept()
        => Assert.Equal(TextureFormat.ASTC8x8, TextureImporter.FormatFor(TextureImportFormat.ASTC8x8, TextureCompression.Fast, TextureImportType.NormalMap));

    [Fact]
    public void NewTexturesDefaultToBalancedAutomaticCompressionAt2048()
    {
        EchoObject settings = new TextureImporter().DefaultSettings()!;
        TextureImportSettings s = TextureImportSettings.Read(settings, "Bricks.png");
        Assert.Equal(TextureCompression.Balanced, s.Compression);
        Assert.Equal(TextureImportFormat.Automatic, s.Format);
        Assert.Equal(2048, s.MaxSize);
    }

    [Theory]
    [InlineData(TextureImportType.Default, true, true, WrapMode.Repeat, false)]
    [InlineData(TextureImportType.NormalMap, false, true, WrapMode.Repeat, false)]
    [InlineData(TextureImportType.Sprite, true, false, WrapMode.Clamp, true)]
    [InlineData(TextureImportType.Cookie, true, false, WrapMode.Clamp, false)]
    [InlineData(TextureImportType.SingleChannel, false, true, WrapMode.Repeat, false)]
    [InlineData(TextureImportType.LookupTable, false, false, WrapMode.Clamp, false)]
    public void UntouchedSettingsFollowTheType(TextureImportType type, bool srgb, bool mipmaps, WrapMode wrap, bool bleed)
    {
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)type);
        TextureImportSettings s = TextureImportSettings.Read(settings, "Texture.png");

        Assert.Equal(srgb, s.Srgb);
        Assert.Equal(mipmaps, s.Mipmaps);
        Assert.Equal(mipmaps ? FilterMode.Trilinear : FilterMode.Bilinear, s.Filter);
        Assert.Equal(wrap, s.WrapU);
        Assert.Equal(bleed, s.AlphaIsTransparency);
    }

    [Fact]
    public void TheFileNameSuggestsNormalMapsAndLinearData()
    {
        Assert.Equal(TextureImportType.NormalMap, TextureImportSettings.Read(null, "Bricks Normal.png").Type);
        TextureImportSettings mask = TextureImportSettings.Read(null, "Panel Mask.png");
        Assert.Equal(TextureImportType.Default, mask.Type);
        Assert.False(mask.Srgb);
    }

    [Fact]
    public void TheRetiredMaskTypeReadsAsLinearDefault()
    {
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Type] = new EchoObject(2);
        TextureImportSettings s = TextureImportSettings.Read(settings, "Texture.png");
        Assert.Equal(TextureImportType.Default, s.Type);
        Assert.False(s.Srgb);
    }

    [Theory]
    [InlineData(TextureImportType.LookupTable)]
    [InlineData(TextureImportType.Lightmap)]
    public void ExactTypesAreNeverResizedOrCompressedByDefault(TextureImportType type)
    {
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)type);
        TextureImportSettings s = TextureImportSettings.Read(settings, "Lightmap-0.png");
        Assert.Equal(16384, s.MaxSize);
        Assert.Equal(TextureCompression.None, s.Compression);
        Assert.Equal(WrapMode.Clamp, s.WrapU);
        Assert.Equal(TextureFormat.RGBA8, TextureImporter.FormatFor(TextureImportFormat.Automatic, TextureCompression.Balanced, type));
    }

    [Fact]
    public void SpriteSheetsDefaultToNoCompression_SingleSpritesStayCompressed()
    {
        EchoObject sheet = SpriteSettings(SpriteMode.Multiple);
        EchoObject single = SpriteSettings(SpriteMode.Single);
        Assert.Equal(TextureCompression.None, TextureImportSettings.Read(sheet, "Sheet.png").Compression);
        Assert.Equal(TextureCompression.Balanced, TextureImportSettings.Read(single, "Icon.png").Compression);
    }

    [Fact]
    public void AnOldMetaSlicingSpritesWithoutAType_IsASprite()
    {
        EchoObject settings = EchoObject.NewCompound();
        EchoObject sprite = EchoObject.NewCompound();
        sprite["Mode"] = new EchoObject(2L);
        settings["sprite"] = sprite;
        Assert.Equal(TextureImportType.Sprite, TextureImportSettings.Read(settings, "Sheet.png").Type);
    }

    [Fact]
    public void ASpriteTextureSavedWithoutAMode_KeepsMakingASprite()
    {
        EchoObject settings = SpriteSettings(SpriteMode.None);
        Assert.Equal(SpriteMode.Single, TextureSpriteMeta.ReadFrom(settings).Mode);

        TextureSpriteMeta.WriteInto(settings, TextureSpriteMeta.ReadFrom(settings));
        Assert.Equal((int)TextureImportType.Sprite, settings[TextureImportSettings.Keys.Type].IntValue);
    }

    [Fact]
    public void SlicesAreAuthoredInSourcePixels_AndKeepTheirWorldSizeWhenDownscaled()
    {
        var texture = new Texture2D(64, 32);
        var settings = new SpriteImportSettings { Mode = SpriteMode.Multiple, PixelsPerUnit = 100f };
        settings.Slices.Add(new SpriteSliceData { Id = System.Guid.NewGuid(), Name = "a", Rect = new SpriteRect(16, 16, 32, 32), Border = new Prowl.Vector.Float4(4, 8, 4, 8) });

        Sprite sprite = Assert.Single(SpriteBuilder.Build(texture, settings, 128, 64, null)).sprite;

        Assert.Equal((8, 8, 16, 16), (sprite.Rect.X, sprite.Rect.Y, sprite.Rect.Width, sprite.Rect.Height));
        Assert.Equal(50f, sprite.PixelsPerUnit);
        Assert.Equal(2f, sprite.Border.X);
        Assert.Equal(4f, sprite.Border.Y);
    }

    [Fact]
    public void ASingleSpriteAlwaysCoversTheWholeTexture()
    {
        var texture = new Texture2D(32, 32);
        var settings = new SpriteImportSettings { Mode = SpriteMode.Single };
        settings.Slices.Add(new SpriteSliceData { Id = System.Guid.NewGuid(), Name = "stale", Rect = new SpriteRect(0, 0, 8, 8) });

        Sprite sprite = Assert.Single(SpriteBuilder.Build(texture, settings, 64, 64, null)).sprite;

        Assert.Equal((0, 0, 32, 32), (sprite.Rect.X, sprite.Rect.Y, sprite.Rect.Width, sprite.Rect.Height));
        Assert.Equal("stale", sprite.Name);
    }

    [Theory]
    [InlineData(Prowl.Aperture.RowOrder.BottomFirst)]
    [InlineData(Prowl.Aperture.RowOrder.TopFirst)]
    public void SpriteAlpha_IsTheRectsOwnStoredAlpha(Prowl.Aperture.RowOrder rowOrder)
    {
        // Alpha counts up from the picture's bottom left, on a colour texture so an sRGB curve would show.
        byte[] pixels = new byte[4 * 3 * 4];
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 4; x++)
                pixels[((((rowOrder == Prowl.Aperture.RowOrder.BottomFirst ? y : 2 - y) * 4) + x) * 4) + 3] = (byte)((y * 40) + (x * 10) + 5);
        using Prowl.Aperture.Image image = Prowl.Aperture.Image.FromPixels(pixels, 4, 3, Prowl.Aperture.PixelFormat.Rgba8,
            colorSpace: Prowl.Aperture.ColorSpace.Srgb, alpha: Prowl.Aperture.AlphaMode.Straight, rowOrder: rowOrder);

        Assert.Equal([55, 65, 95, 105], SpriteBuilder.AlphaOf(image.RootFrame, new SpriteRect(1, 1, 2, 2)));
    }

    private static EchoObject SpriteSettings(SpriteMode mode)
    {
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)TextureImportType.Sprite);
        EchoObject sprite = EchoObject.NewCompound();
        sprite["Mode"] = new EchoObject((long)mode);
        settings["sprite"] = sprite;
        return settings;
    }

    private static Aperture.ImageInfo Source(Aperture.PixelFormat pixels, bool hdr = false)
        => new() { Format = Aperture.ImageFormat.Png, Width = 4, Height = 4, PreferredPixelFormat = pixels, IsHdr = hdr };

    [Theory]
    [InlineData(TextureImportType.Default, TextureCompression.Balanced, TextureFormat.RGBA16Float)]
    [InlineData(TextureImportType.Default, TextureCompression.None, TextureFormat.RGBA16Float)]
    [InlineData(TextureImportType.LookupTable, TextureCompression.None, TextureFormat.RGBA16Float)]
    [InlineData(TextureImportType.SingleChannel, TextureCompression.Balanced, TextureFormat.R32Float)]
    [InlineData(TextureImportType.Heightmap, TextureCompression.Balanced, TextureFormat.R32Float)]
    [InlineData(TextureImportType.NormalMap, TextureCompression.Balanced, TextureFormat.BC5)]
    [InlineData(TextureImportType.Lightmap, TextureCompression.None, TextureFormat.RGBA8)]
    public void HighDynamicRangeSources_GetFloats(TextureImportType type, TextureCompression compression, TextureFormat expected)
        => Assert.Equal(expected, TextureImporter.FormatFor(TextureImportFormat.Automatic, compression, type, Source(Aperture.PixelFormat.RgbF32, hdr: true)));

    [Theory]
    [InlineData(TextureImportType.Default, TextureCompression.Balanced, TextureFormat.BC6H)]
    [InlineData(TextureImportType.Cookie, TextureCompression.Fast, TextureFormat.BC6H)]
    [InlineData(TextureImportType.Default, TextureCompression.None, TextureFormat.RGBA16Float)]
    [InlineData(TextureImportType.LookupTable, TextureCompression.Balanced, TextureFormat.RGBA16Float)]
    [InlineData(TextureImportType.SingleChannel, TextureCompression.Balanced, TextureFormat.R32Float)]
    [InlineData(TextureImportType.Heightmap, TextureCompression.Balanced, TextureFormat.R32Float)]
    [InlineData(TextureImportType.NormalMap, TextureCompression.Balanced, TextureFormat.BC5)]
    public void HighDynamicRangeColourWithoutAlpha_IsCompressedToBC6H(TextureImportType type, TextureCompression compression, TextureFormat expected)
        => Assert.Equal(expected, TextureImporter.FormatFor(TextureImportFormat.Automatic, compression, type, Source(Aperture.PixelFormat.RgbF32, hdr: true), opaqueColour: true));

    [Theory]
    [InlineData(true, false, TextureAlphaSource.Input, true)]
    [InlineData(true, true, TextureAlphaSource.Input, false)]
    [InlineData(true, true, TextureAlphaSource.None, true)]
    [InlineData(true, false, TextureAlphaSource.FromGrayscale, false)]
    [InlineData(false, false, TextureAlphaSource.Input, false)]  // data, which may go below zero
    public void OpaqueColour_IsColourThatEndsUpWithoutAlpha(bool srgb, bool sourceHasAlpha, TextureAlphaSource alpha, bool expected)
    {
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Srgb] = new EchoObject(srgb);
        settings[TextureImportSettings.Keys.AlphaSource] = new EchoObject((int)alpha);
        Aperture.ImageInfo source = new() { Format = Aperture.ImageFormat.Exr, Width = 4, Height = 4, HasAlpha = sourceHasAlpha, IsHdr = true };

        Assert.Equal(expected, TextureImporter.IsOpaqueColour(TextureImportSettings.Read(settings, "Sky.exr"), source));
    }

    [Theory]
    [InlineData(TextureImportType.Default, TextureCompression.Balanced, TextureFormat.BC7)]
    [InlineData(TextureImportType.Default, TextureCompression.None, TextureFormat.RGBA8)]
    [InlineData(TextureImportType.LookupTable, TextureCompression.None, TextureFormat.RGBA16)]
    [InlineData(TextureImportType.SingleChannel, TextureCompression.None, TextureFormat.R16)]
    [InlineData(TextureImportType.SingleChannel, TextureCompression.Balanced, TextureFormat.BC4)]
    [InlineData(TextureImportType.Heightmap, TextureCompression.Balanced, TextureFormat.R16)]
    public void SixteenBitSources_AreKeptWhereItMatters(TextureImportType type, TextureCompression compression, TextureFormat expected)
        => Assert.Equal(expected, TextureImporter.FormatFor(TextureImportFormat.Automatic, compression, type, Source(Aperture.PixelFormat.Rgb16)));

    [Theory]
    [InlineData(false, false, 1)]  // BC7
    [InlineData(true, false, 1)]   // BC6H
    [InlineData(true, true, 0)]    // RGBA16Float, which has no blocks to straddle
    public void MisalignedSlices_FollowTheFormatTheSourceGets(bool hdr, bool hasAlpha, int expected)
    {
        Aperture.ImageInfo source = new() { Format = Aperture.ImageFormat.Exr, Width = 16, Height = 16, HasAlpha = hasAlpha, IsHdr = hdr };
        SpriteImportSettings sprite = new() { Mode = SpriteMode.Multiple };
        sprite.Slices.Add(new SpriteSliceData { Rect = new SpriteRect(1, 0, 4, 4) });
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.Type] = new EchoObject((int)TextureImportType.Sprite);
        settings[TextureImportSettings.Keys.Compression] = new EchoObject((int)TextureCompression.Balanced);

        Assert.Equal(expected, Inspector.TextureAssetEditor.MisalignedSlices(sprite, TextureImportSettings.Read(settings, "Sheet.exr"), source));
    }

    [Fact]
    public void AnExplicitFormatBeatsTheSource()
        => Assert.Equal(TextureFormat.BC7, TextureImporter.FormatFor(TextureImportFormat.BC7, TextureCompression.Balanced, TextureImportType.Default, Source(Aperture.PixelFormat.RgbF32, hdr: true)));

    [Fact]
    public void HighDynamicRangePixels_ReachEveryLevelUnclippedAndLinear()
    {
        byte[] file = [.. "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 2\n"u8, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132];
        TextureImportSettings settings = TextureImportSettings.Read(null, "Sky.hdr");
        Assert.True(settings.Srgb);

        using Aperture.Image levels = TextureImportProcessing.Process(file, settings, TextureFormat.RGBA16Float);

        Assert.Equal(2, levels.Frames.Count);
        foreach (Aperture.ImageFrame level in levels.Frames)
        {
            Assert.Equal(Aperture.ColorSpace.LinearSrgb, level.ColorSpace);
            System.Half[] texel = level.AsSpan<System.Half>()[..4].ToArray();
            Assert.Equal(8f, (float)texel[0], 0.1f);
            Assert.Equal(4f, (float)texel[1], 0.1f);
            Assert.Equal(2f, (float)texel[2], 0.1f);
            Assert.Equal(1f, (float)texel[3]);
        }
    }

    [Fact]
    public void HighDynamicRangePixels_SurviveBC6HInEveryLevel()
    {
        byte[] file = [.. "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 2\n"u8, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132, 128, 64, 32, 132];

        using Aperture.Image levels = TextureImportProcessing.Process(file, TextureImportSettings.Read(null, "Sky.hdr"), TextureFormat.BC6H);

        Assert.Equal(2, levels.Frames.Count);
        foreach (Aperture.ImageFrame level in levels.Frames)
        {
            byte[] blocks = Aperture.TextureEncoder.Encode(level, Aperture.TextureFormat.Bc6hUf16);
            byte[] back = Aperture.TextureDecoder.Decode(blocks, level.Width, level.Height, Aperture.TextureFormat.Bc6hUf16, Aperture.PixelFormat.RgbF32);
            float[] texel = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(back)[..3].ToArray();
            Assert.Equal(8f, texel[0], 0.1f);
            Assert.Equal(4f, texel[1], 0.1f);
            Assert.Equal(2f, texel[2], 0.1f);
        }
    }

    [Theory]
    [InlineData(TextureFormat.RGBA16Float, 65504f)]
    [InlineData(TextureFormat.RGBA32Float, 524288f)]  // may be data, so it is kept
    public void ValuesPastHalfFloat_AreLimitedBeforeTheMipsUnlessTheFormatHoldsThem(TextureFormat format, float expected)
    {
        // One texel of 524288 among three black ones.
        byte[] file = [.. "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 2 +X 2\n"u8, 128, 128, 128, 148, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

        using Aperture.Image levels = TextureImportProcessing.Process(file, TextureImportSettings.Read(null, "Sky.hdr"), format);

        float smallest = format == TextureFormat.RGBA16Float
            ? (float)levels.Frames[1].AsSpan<System.Half>()[0] : levels.Frames[1].AsSpan<float>()[0];
        Assert.Equal(expected / 4f, smallest, expected / 100f);
    }

    [Theory]
    [InlineData(TextureFormat.RGBA8, 188)]  // the GPU decodes it
    [InlineData(TextureFormat.BC4, 128)]    // the GPU does not, so it holds light
    [InlineData(TextureFormat.R8, 128)]
    public void Colour_IsLinearInFormatsTheGpuDoesNotDecode(TextureFormat format, byte expected)
    {
        using Aperture.Image grey = Aperture.Image.FromPixels(new byte[] { 188, 188, 188, 255 }, 1, 1, Aperture.PixelFormat.Rgba8);
        byte[] png = grey.Encode(new Aperture.EncodeOptions { Format = Aperture.ImageFormat.Png });

        using Aperture.Image levels = TextureImportProcessing.Process(png, TextureImportSettings.Read(null, "Bricks.png"), format);

        Assert.InRange(levels.RootFrame.Pixels[0], expected - 1, expected + 1);
    }

    [Theory]
    [InlineData(TextureFormat.RGBA8)]
    [InlineData(TextureFormat.BC4)]  // linear, but the mask is still the grey the artist painted
    [InlineData(TextureFormat.RGBA16)]
    [InlineData(TextureFormat.RGBA16Float)]
    public void AlphaFromGrayscale_IsTheSrgbGreyInEveryFormat(TextureFormat format)
    {
        using Aperture.Image grey = Aperture.Image.FromPixels(new byte[] { 128, 128, 128, 255 }, 1, 1, Aperture.PixelFormat.Rgba8);
        byte[] png = grey.Encode(new Aperture.EncodeOptions { Format = Aperture.ImageFormat.Png });
        EchoObject settings = EchoObject.NewCompound();
        settings[TextureImportSettings.Keys.AlphaSource] = new EchoObject((int)TextureAlphaSource.FromGrayscale);

        using Aperture.Image levels = TextureImportProcessing.Process(png, TextureImportSettings.Read(settings, "Mask.png"), format);

        float alpha = levels.PixelFormat switch
        {
            Aperture.PixelFormat.Rgba8 => levels.RootFrame.Pixels[3] / 255f,
            Aperture.PixelFormat.Rgba16 => levels.RootFrame.AsSpan<ushort>()[3] / 65535f,
            _ => (float)levels.RootFrame.AsSpan<System.Half>()[3],
        };
        Assert.Equal(128 / 255f, alpha, 0.002f);
    }

    [Fact]
    public void Heightmap_IgnoresStaleOverrides_AndNeverResizesOrAddsMips()
    {
        EchoObject stale = EchoObject.NewCompound();
        stale[TextureImportSettings.Keys.Type] = new EchoObject((int)TextureImportType.Heightmap);
        stale[TextureImportSettings.Keys.Srgb] = new EchoObject(true);
        stale[TextureImportSettings.Keys.Mipmaps] = new EchoObject(true);
        stale[TextureImportSettings.Keys.WrapU] = new EchoObject((int)WrapMode.Repeat);
        stale[TextureImportSettings.Keys.Compression] = new EchoObject((int)TextureCompression.Balanced);
        stale[TextureImportSettings.Keys.Format] = new EchoObject((int)TextureImportFormat.BC7);
        stale[TextureImportSettings.Keys.MaxSize] = new EchoObject(32);

        // Before ResetTypeDefaults: locked Heightmap overrides ignore stale Srgb/Compression/Format/MaxSize.
        TextureImportSettings settings = TextureImportSettings.Read(stale, "Albedo.png");
        Assert.False(settings.Srgb);
        Assert.Equal(TextureCompression.None, settings.Compression);
        Assert.Equal(TextureImportFormat.Automatic, settings.Format);

        byte[] pixels = new byte[64 * 64 * 4];
        using Aperture.Image img = Aperture.Image.FromPixels(pixels, 64, 64, Aperture.PixelFormat.Rgba8);
        byte[] png = img.Encode(new Aperture.EncodeOptions { Format = Aperture.ImageFormat.Png });
        using Aperture.Image beforeReset = TextureImportProcessing.Process(png, settings, TextureFormat.R8);
        Assert.Equal((64, 64), (beforeReset.Width, beforeReset.Height));

        // After ResetTypeDefaults: editable Advanced defaults clear, while MaxSize/Compression/Format stay preserved.
        TextureImportSettings.ResetTypeDefaults(stale, TextureImportType.Heightmap);
        Assert.False(stale.Contains(TextureImportSettings.Keys.Mipmaps));
        Assert.False(stale.Contains(TextureImportSettings.Keys.WrapU));
        Assert.True(stale.Contains(TextureImportSettings.Keys.MaxSize));
        Assert.True(stale.Contains(TextureImportSettings.Keys.Compression));
        Assert.True(stale.Contains(TextureImportSettings.Keys.Format));

        settings = TextureImportSettings.Read(stale, "Albedo.png");
        Assert.False(settings.Mipmaps);
        Assert.Equal((WrapMode.Clamp, WrapMode.Clamp), (settings.WrapU, settings.WrapV));
        using Aperture.Image levels = TextureImportProcessing.Process(png, settings, TextureFormat.R8);
        Assert.Single(levels.Frames);
        Assert.Equal((64, 64), (levels.Width, levels.Height));
    }
}
