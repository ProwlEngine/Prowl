// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>
/// Runs the DDS decoder over the media from Microsoft's DirectXTex test suite. The expected
/// geometry of each file is taken from that suite's dds/dds.cpp.
/// </summary>
public class DirectXTexDdsTests
{
    /// <summary>What dds.cpp says about one file.</summary>
    public sealed record Spec(string File, int Width, int Height, int Depth, int ArraySize, int MipLevels,
                              bool Cube, string? Compression, bool HasAlpha)
    {
        /// <summary>Frames a full decode produces: every face or slice, every level, every depth slice.</summary>
        public int FrameCount
        {
            get
            {
                int planes = 0;
                for (int level = 0; level < MipLevels; level++)
                    planes += Math.Max(1, Depth >> level);
                return planes * ArraySize;
            }
        }

        public override string ToString() => File;
    }

    private static readonly Spec[] s_specs =
    [
        new("test8888.dds",              32,  32,  1, 1, 1, false, null,  true),
        new("test8888mip.dds",           32,  32,  1, 1, 6, false, null,  true),
        new("testcube8888.dds",          32,  32,  1, 6, 1, true,  null,  true),
        new("testcube8888mip.dds",       32,  32,  1, 6, 6, true,  null,  true),
        new("testcubedxt5.dds",          32,  32,  1, 6, 1, true,  "BC3", true),
        new("testcubedxt5mip.dds",       32,  32,  1, 6, 6, true,  "BC3", true),
        new("testdxt1.dds",              32,  32,  1, 1, 1, false, "BC1", true),
        new("testdxt1mip.dds",           32,  32,  1, 1, 6, false, "BC1", true),
        new("testvol8888.dds",           32,  32,  4, 1, 1, false, null,  true),
        new("testvol8888mip.dds",        32,  32,  4, 1, 6, false, null,  true),
        new("testvol888x.dds",           32,  32,  4, 1, 1, false, null,  false),
        new("testvol888xmip.dds",        32,  32,  4, 1, 6, false, null,  false),
        new("testvoldxt1mip.dds",        32,  32,  4, 1, 6, false, "BC1", true),
        new("test555.dds",              200, 150,  1, 1, 1, false, null,  false),   // X1R5G5B5
        new("windowslogo_L8.dds",       256, 256,  1, 1, 1, false, null,  false),
        new("windowslogo_X8R8G8B8.dds", 256, 256,  1, 1, 1, false, null,  false),
        new("bump_NM_height.DDS",       128, 128,  1, 1, 1, false, null,  true),
    ];

    public static TheoryData<Spec> Specs => [.. s_specs];

    [Theory]
    [MemberData(nameof(Specs))]
    public void Identify_MatchesTheSpec(Spec spec)
    {
        ImageInfo info = Image.Identify(TestFiles.DirectXTex(spec.File));

        Assert.Equal(ImageFormat.Dds, info.Format);
        Assert.Equal(spec.Width, info.Width);
        Assert.Equal(spec.Height, info.Height);
        Assert.Equal(spec.MipLevels, info.MipmapCount);
        Assert.Equal(spec.FrameCount, info.FrameCount);
        Assert.Equal(spec.HasAlpha, info.HasAlpha);
        if (spec.Compression is not null)
            Assert.Equal(spec.Compression, info.Compression);

        // Legacy headers carry no _SRGB format number and no alpha mode.
        Assert.Equal(ColorSpace.Unspecified, info.ColorSpace);
        Assert.Equal(AlphaMode.Unspecified, info.Alpha);
    }

    [Theory]
    [MemberData(nameof(Specs))]
    public void Load_ProducesEveryFrameAtItsSize(Spec spec)
    {
        using Image image = Image.Load(TestFiles.DirectXTex(spec.File),
                                       new DecodeOptions { DecodeMipmaps = true, DecodeAllFrames = true });

        Assert.Equal(spec.Width, image.Width);
        Assert.Equal(spec.Height, image.Height);
        Assert.Equal(spec.FrameCount, image.Frames.Count);

        foreach (ImageFrame frame in image.Frames)
        {
            Assert.InRange(frame.MipLevel, 0, spec.MipLevels - 1);
            Assert.Equal(Math.Max(1, spec.Width >> frame.MipLevel), frame.Width);
            Assert.Equal(Math.Max(1, spec.Height >> frame.MipLevel), frame.Height);
            Assert.Equal(image.PixelFormat, frame.PixelFormat);
        }

        // Every level holds every face or slice once.
        for (int level = 0; level < spec.MipLevels; level++)
        {
            int expected = Math.Max(1, spec.Depth >> level) * spec.ArraySize;
            Assert.Equal(expected, image.Frames.Count(f => f.MipLevel == level));
        }
    }

    [Theory]
    [MemberData(nameof(Specs))]
    public void Load_ByDefault_ProducesOnlyTheFirstImage(Spec spec)
    {
        using Image image = Image.Load(TestFiles.DirectXTex(spec.File));

        ImageFrame frame = Assert.Single(image.Frames);
        Assert.Equal(0, frame.MipLevel);
        Assert.Equal(0, frame.ArraySlice);
        Assert.Equal(spec.Width, frame.Width);
        Assert.Equal(spec.Height, frame.Height);
    }

    [Theory]
    [InlineData("test8888.dds", "test8888mip.dds")]
    [InlineData("testcube8888.dds", "testcube8888mip.dds")]
    [InlineData("testcubedxt5.dds", "testcubedxt5mip.dds")]
    [InlineData("testdxt1.dds", "testdxt1mip.dds")]
    [InlineData("testvol8888.dds", "testvol8888mip.dds")]
    [InlineData("testvol888x.dds", "testvol888xmip.dds")]
    public void MipChain_TopLevelMatchesTheSingleLevelFile(string single, string chained)
    {
        DecodeOptions everything = new() { DecodeMipmaps = true, DecodeAllFrames = true };
        using Image a = Image.Load(TestFiles.DirectXTex(single), everything);
        using Image b = Image.Load(TestFiles.DirectXTex(chained), everything);

        ImageFrame[] top = [.. b.Frames.Where(f => f.MipLevel == 0)];
        Assert.Equal(a.Frames.Count, top.Length);
        for (int i = 0; i < top.Length; i++)
            Assert.True(a.Frames[i].Pixels.SequenceEqual(top[i].Pixels), $"frame {i} differs");
    }

    [Fact]
    public void Volume_WithoutAlpha_HasTheSameColourAsWithAlpha()
    {
        DecodeOptions everything = new() { DecodeAllFrames = true, TargetPixelFormat = PixelFormat.Rgb8 };
        using Image withAlpha = Image.Load(TestFiles.DirectXTex("testvol8888.dds"), everything);
        using Image without = Image.Load(TestFiles.DirectXTex("testvol888x.dds"), everything);

        Assert.Equal(withAlpha.Frames.Count, without.Frames.Count);
        for (int i = 0; i < withAlpha.Frames.Count; i++)
            Assert.True(withAlpha.Frames[i].Pixels.SequenceEqual(without.Frames[i].Pixels), $"slice {i} differs");
    }

    [Theory]
    [InlineData("testdxt1.dds", "test8888.dds")]
    [InlineData("testcubedxt5.dds", "testcube8888.dds")]
    public void BlockCompressed_IsCloseToTheUncompressedOriginal(string compressed, string original)
    {
        DecodeOptions everything = new() { DecodeAllFrames = true, TargetPixelFormat = PixelFormat.Rgb8 };
        using Image a = Image.Load(TestFiles.DirectXTex(compressed), everything);
        using Image b = Image.Load(TestFiles.DirectXTex(original), everything);

        Assert.Equal(a.Frames.Count, b.Frames.Count);
        long total = 0;
        long count = 0;
        for (int i = 0; i < a.Frames.Count; i++)
        {
            ReadOnlySpan<byte> x = a.Frames[i].Pixels;
            ReadOnlySpan<byte> y = b.Frames[i].Pixels;
            for (int j = 0; j < x.Length; j++)
                total += Math.Abs(x[j] - y[j]);
            count += x.Length;
        }

        // Block compression is lossy, but a decoder reading the blocks wrongly is far off.
        double mean = (double)total / count;
        Assert.True(mean < 8, $"mean difference {mean:F2}");
    }

    [Fact]
    public void X1R5G5B5_ExpandsFiveBitChannelsToTheNearestByte()
    {
        using Image image = Image.Load(TestFiles.DirectXTex("test555.dds"), new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8 });

        ReadOnlySpan<byte> pixels = image.Pixels;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            for (int c = 0; c < 3; c++)
            {
                // Every byte must be one of the 32 a five-bit level widens to: k * 255 / 31, rounded.
                int value = pixels[i + c];
                int level = (int)Math.Round(value * 31 / 255.0);
                Assert.Equal((int)Math.Round(level * 255 / 31.0), value);
            }
            Assert.Equal(255, pixels[i + 3]);
        }
    }

    [Fact]
    public void Luminance_IsGrey()
    {
        using Image image = Image.Load(TestFiles.DirectXTex("windowslogo_L8.dds"));
        Assert.Equal(1, image.PixelFormat.ChannelCount());
    }

    [Fact]
    public void Alpha_IsDecodedFromTheMaskedChannel()
    {
        // The file stores B, G, R, A bytes straight after its 128-byte header; its alpha takes
        // almost every value from 0 to 255.
        string path = TestFiles.DirectXTex("bump_NM_height.DDS");
        ReadOnlySpan<byte> stored = File.ReadAllBytes(path).AsSpan(128);
        using Image image = Image.Load(path, new DecodeOptions { TargetPixelFormat = PixelFormat.Rgba8 });

        ReadOnlySpan<byte> pixels = image.Pixels;
        Assert.Equal(stored.Length, pixels.Length);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(stored[i + 2], pixels[i]);
            Assert.Equal(stored[i + 1], pixels[i + 1]);
            Assert.Equal(stored[i], pixels[i + 2]);
            Assert.Equal(stored[i + 3], pixels[i + 3]);
        }
    }
}
