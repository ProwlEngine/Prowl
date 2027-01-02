// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

using Prowl.Aperture.Processing;

namespace Prowl.Aperture.Tests;

/// <summary>What each operation and the mip chain do, and the checks the pipeline makes before it runs.</summary>
public class ImageProcessorTests
{
    // ---- Resize ------------------------------------------------------------------------

    [Fact]
    public void Resize_KeepsASolidColorAndItsAlpha()
    {
        byte[] solid = Filled(300, 300, (_, _) => [200, 100, 50, 128]);

        byte[] small = Run(solid, 300, 300, ColorSpace.Srgb, new ResizeOperation { Width = 128, Height = 128 });

        Assert.Equal(128 * 128 * 4, small.Length);
        for (int i = 0; i < small.Length; i += 4)
        {
            Assert.InRange(small[i], 199, 201);
            Assert.InRange(small[i + 1], 99, 101);
            Assert.InRange(small[i + 2], 49, 51);
            Assert.Equal(128, small[i + 3]);
        }
    }

    [Fact]
    public void Resize_TransparentPixelsDoNotDarkenTheEdge()
    {
        byte[] disc = Filled(8, 8, (x, y) => x is >= 2 and < 6 && y is >= 2 and < 6 ? [255, 255, 255, 255] : [0, 0, 0, 0]);

        byte[] small = Run(disc, 8, 8, ColorSpace.Srgb, new ResizeOperation { Width = 2, Height = 2 });

        Assert.InRange(small[3], 60, 68);
        Assert.InRange(small[0], 253, 255);
    }

    [Theory]
    [InlineData(ResizeFilter.Area)]
    [InlineData(ResizeFilter.Box)]
    [InlineData(ResizeFilter.Lanczos)]
    public void Resize_FullyTransparentPixelsKeepTheirColour(ResizeFilter filter)
    {
        // Visible red on the left, invisible green on the right. The right half shrinks to pixels with nothing visible,
        // which keep the green rather than turning black, so mips and filtering cannot pull black into the edge.
        byte[] pixels = Filled(16, 4, (x, y) => x < 8 ? [255, 0, 0, 255] : [0, 255, 0, 0]);

        byte[] small = Run(pixels, 16, 4, ColorSpace.Srgb, new ResizeOperation { Width = 4, Height = 1, Filter = filter });

        Assert.Equal([0, 255, 0, 0], small[12..16]);
        Assert.Equal([255, 0, 0, 255], small[0..4]);
    }

    [Fact]
    public void FitMaxSize_FullyTransparentPixelsKeepTheirColour()
    {
        byte[] pixels = Filled(16, 16, (x, y) => x < 8 ? [255, 0, 0, 255] : [0, 255, 0, 0]);

        byte[] small = Run(pixels, 16, 16, ColorSpace.Srgb, new FitMaxSizeOperation { MaxSize = 4 });

        Assert.Equal([0, 255, 0, 0], small[12..16]);
    }

    [Fact]
    public void Resize_ShrinksAnOddSizedFrameSymmetrically()
    {
        byte[] frame = Filled(33, 33, (x, y) => x is 0 or 32 || y is 0 or 32 ? [255, 0, 0, 255] : [0, 0, 0, 0]);

        byte[] small = Run(frame, 33, 33, ColorSpace.Srgb, new ResizeOperation { Width = 16, Height = 16 });

        int left = (8 * 16) * 4, right = ((8 * 16) + 15) * 4;
        Assert.InRange(small[left + 3], 1, 255);
        Assert.InRange(small[right + 3], small[left + 3] - 1, small[left + 3] + 1);
    }

    [Fact]
    public void Resize_AveragesEveryPixelWhenOnlyOneAxisShrinks()
    {
        byte[] stripes = Filled(1024, 8, (x, _) => x % 2 == 0 ? [255, 255, 255, 255] : [0, 0, 0, 255]);

        byte[] small = Run(stripes, 1024, 8, ColorSpace.LinearSrgb, new ResizeOperation { Width = 16, Height = 8 });

        for (int i = 0; i < small.Length; i += 4)
            Assert.InRange(small[i], 127, 128);
    }

    [Fact]
    public void Resize_WeighsPartiallyCoveredPixelsByTheirCoverage()
    {
        byte[] row = Filled(3, 2, (x, _) => x == 0 ? [255, 255, 255, 255] : [0, 0, 0, 255]);

        byte[] one = Run(row, 3, 2, ColorSpace.LinearSrgb, new ResizeOperation { Width = 1, Height = 1 });

        Assert.InRange(one[0], 84, 86);
    }

    [Fact]
    public void Resize_BoxCountsWholePixels()
    {
        // Two pixels into three: each new pixel copies one whole source pixel rather than blending two.
        byte[] pair = Filled(2, 1, (x, _) => x == 0 ? [255, 255, 255, 255] : [0, 0, 0, 255]);

        byte[] wide = Run(pair, 2, 1, ColorSpace.LinearSrgb, new ResizeOperation { Width = 3, Height = 1, Filter = ResizeFilter.Box });

        Assert.Equal([255, 255, 0], new[] { wide[0], wide[4], wide[8] });
    }

    [Fact]
    public void Resize_RefusesAnEmptyTarget()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Srgb);
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageProcessor.Run(image, new(), new ResizeOperation { Width = 0, Height = 1 }));
    }

    [Fact]
    public void Resize_RefusesAnUnknownColorSpace()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Unspecified);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(image, new(), new ResizeOperation { Width = 1, Height = 1 }));
    }

    [Fact]
    public void Resize_RefusesAnUnknownAlphaMode()
    {
        using Image image = Image.FromPixels(new byte[16], 2, 2, PixelFormat.Rgba8, colorSpace: ColorSpace.Srgb);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(image, new(), new ResizeOperation { Width = 1, Height = 1 }));
    }

    [Theory]
    [InlineData(ResizeFilter.Area)]
    [InlineData(ResizeFilter.Box)]
    [InlineData(ResizeFilter.Lanczos)]
    public void Resize_ToTheSameSizeKeepsEveryPixel(ResizeFilter filter)
    {
        byte[] pixels = Pattern(20, 10, seed: 3);
        ResizeOperation resize = new() { Width = 20, Height = 10, Filter = filter };

        // Through the byte path, then the float path.
        Assert.Equal(pixels, Run(pixels, 20, 10, ColorSpace.Srgb, resize));
        Assert.Equal(pixels, Run(pixels, 20, 10, ColorSpace.Srgb, Identity, resize));
    }

    // ---- Fit max size ------------------------------------------------------------------

    [Fact]
    public void FitMaxSize_HalvesUntilBothSidesFit()
    {
        using Image image = Rgba8(new byte[100 * 30 * 4], 100, 30, ColorSpace.LinearSrgb);
        using Image fitted = ImageProcessor.Run(image, new(), new FitMaxSizeOperation { MaxSize = 32 });

        Assert.Equal((25, 7), (fitted.Width, fitted.Height));
    }

    [Fact]
    public void FitMaxSize_LeavesAnImageThatFits()
    {
        byte[] pixels = Pattern(20, 10, seed: 3);
        byte[] fitted = Run(pixels, 20, 10, ColorSpace.Srgb, new FitMaxSizeOperation { MaxSize = 32 });
        Assert.Equal(pixels, fitted);
    }

    [Fact]
    public void FitMaxSize_KeepsTheEdgeOfAnOddSizedImage()
    {
        // Halving five columns to two would drop the white one; resampling counts it.
        byte[] pixels = Filled(5, 1, (x, _) => x == 4 ? [255, 255, 255, 255] : [0, 0, 0, 255]);

        byte[] fitted = Run(pixels, 5, 1, ColorSpace.LinearSrgb, new FitMaxSizeOperation { MaxSize = 2 });

        Assert.Equal(2 * 4, fitted.Length);
        Assert.Equal(0, fitted[0]);
        Assert.InRange(fitted[4], 101, 103);
    }

    // ---- Clamp -------------------------------------------------------------------------

    [Fact]
    public void Clamp_KeepsExtremeValuesAndNaNsOutOfTheMips()
    {
        // Wide enough for whole vectors and a remainder, with bad values in both.
        const int Width = 13;
        float[] pixels = new float[Width * 4];
        Array.Fill(pixels, 1f);
        (pixels[0], pixels[5], pixels[10], pixels[14]) = (float.PositiveInfinity, float.NegativeInfinity, float.NaN, 1e6f);
        pixels[^2] = float.NaN;
        using Image image = Image.FromPixels(MemoryMarshal.AsBytes<float>(pixels), Width, 1, PixelFormat.RgbaF32,
                                             colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);

        using Image result = ImageProcessor.Run(image, new(), new ClampOperation(), new BuildMipChainOperation());

        float[] expected = [.. pixels];
        (expected[0], expected[5], expected[10], expected[14], expected[^2]) = (65504f, -65504f, 0f, 65504f, 0f);
        Assert.Equal(expected, result.RootFrame.AsSpan<float>().ToArray());
        foreach (ImageFrame level in result.Frames)
            Assert.All(level.AsSpan<float>().ToArray(), value => Assert.True(float.IsFinite(value)));
    }

    [Fact]
    public void Clamp_LetsInfinitiesFadeDownTheMips()
    {
        // A whole block of them, whose sum would overflow if they became the largest float.
        const int Size = 64;
        float[] pixels = new float[Size * Size];
        pixels[0] = pixels[1] = pixels[Size] = pixels[Size + 1] = float.PositiveInfinity;
        using Image image = Image.FromPixels(MemoryMarshal.AsBytes<float>(pixels), Size, Size, PixelFormat.LF32,
                                             colorSpace: ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new(), new ClampOperation(), new BuildMipChainOperation());

        Assert.Equal(65504f * 4 / (Size * Size), result.Frames[^1].AsSpan<float>()[0], 0.01f);
    }

    [Fact]
    public void Clamp_LimitsEveryValueToTheMagnitude()
    {
        float[] pixels = [float.PositiveInfinity, float.NegativeInfinity, float.NaN, 5f, -5f, 1.5f];
        using Image image = Image.FromPixels(MemoryMarshal.AsBytes<float>(pixels), 6, 1, PixelFormat.LF32, colorSpace: ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new(), new ClampOperation { MaxMagnitude = 2f });

        Assert.Equal([2f, -2f, 0f, 2f, -2f, 1.5f], result.RootFrame.AsSpan<float>().ToArray());
    }

    [Theory]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void Clamp_RefusesAMagnitudeThatIsNegativeOrNotFinite(float value)
    {
        using Image image = Image.FromPixels(new byte[4], 1, 1, PixelFormat.Rgba8, colorSpace: ColorSpace.Srgb);

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageProcessor.Run(image, new(), new ClampOperation { MaxMagnitude = value }));
    }

    [Theory]
    [InlineData(PixelFormat.Rgba8)]
    [InlineData(PixelFormat.Rgb8)]
    public void Clamp_LeavesBytesOnTheirFastPath(PixelFormat format)
    {
        using Image image = Image.FromPixels(new byte[8 * 8 * format.BytesPerPixel()], 8, 8, format, colorSpace: ColorSpace.Srgb, alpha: AlphaMode.Straight);

        Assert.True(TakesFastPath(image, [new ClampOperation(), new BuildMipChainOperation()]));
    }

    [Fact]
    public void Clamp_RunsOnBytesThatCanPassTheLimit()
    {
        // Below one, after a mix that brightens, and after dividing colour by a smaller alpha.
        ChannelMatrix brighten = new(System.Numerics.Matrix4x4.CreateScale(4f), System.Numerics.Vector4.Zero);
        using Image white = Image.FromPixels(new byte[] { 255, 255, 255, 51 }, 1, 1, PixelFormat.Rgba8,
                                             colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Premultiplied);

        Assert.Equal(0.5f, Red(new ClampOperation { MaxMagnitude = 0.5f }));
        Assert.Equal(2f, Red(new MixChannelsOperation { Matrix = brighten }, new ClampOperation { MaxMagnitude = 2f }));
        Assert.Equal(2f, Red(new ComputeAlphaFromLuminanceOperation(), new ClampOperation { MaxMagnitude = 2f }));

        float Red(params ImageOperation[] operations)
        {
            using Image result = ImageProcessor.Run(white, new OutputSpecification { PixelFormat = PixelFormat.RgbaF32 }, operations);
            return result.RootFrame.AsSpan<float>()[0];
        }
    }

    [Fact]
    public void Clamp_LimitsWhatLanczosOvershootsFromBytes()
    {
        // A hard edge between black and white, which Lanczos rings on either side of.
        byte[] edge = new byte[64];
        Array.Fill(edge, (byte)255, 32, 32);
        using Image image = Image.FromPixels(edge, 64, 1, PixelFormat.L8, colorSpace: ColorSpace.LinearSrgb);

        foreach (ImageOperation shrink in new ImageOperation[]
                 {
                     new ResizeOperation { Width = 32, Height = 1, Filter = ResizeFilter.Lanczos },
                     new FitMaxSizeOperation { MaxSize = 32, Filter = ResizeFilter.Lanczos },
                 })
        {
            Assert.True(Brightest(shrink) > 1f);
            Assert.Equal(1f, Brightest(shrink, new ClampOperation { MaxMagnitude = 1f }));
        }

        float Brightest(params ImageOperation[] operations)
        {
            using Image result = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = PixelFormat.LF32 }, operations);
            return result.RootFrame.AsSpan<float>().ToArray().Max();
        }
    }

    // ---- Lanczos -----------------------------------------------------------------------

    [Theory]
    [InlineData(10, 7)]
    [InlineData(70, 45)]
    public void Lanczos_KeepsASolidColorAndItsAlpha(int width, int height)
    {
        byte[] solid = Filled(30, 20, (_, _) => [200, 100, 50, 128]);

        byte[] resized = Run(solid, 30, 20, ColorSpace.Srgb, new ResizeOperation { Width = width, Height = height, Filter = ResizeFilter.Lanczos });

        for (int i = 0; i < resized.Length; i += 4)
            Assert.Equal([200, 100, 50, 128], resized.AsSpan(i, 4).ToArray());
    }

    [Fact]
    public void Lanczos_FollowsARamp()
    {
        // A straight line is something a Lanczos kernel reproduces exactly, away from the edges.
        byte[] ramp = Filled(64, 1, (x, _) => [(byte)(x * 4), 0, 0, 255]);

        byte[] small = Run(ramp, 64, 1, ColorSpace.LinearSrgb, new ResizeOperation { Width = 16, Height = 1, Filter = ResizeFilter.Lanczos });

        for (int x = 3; x < 13; x++)
            Assert.InRange(small[x * 4], (16 * x) + 5, (16 * x) + 7);
    }

    [Fact]
    public void Lanczos_KeepsOvershootWithinRange()
    {
        // A hard step, enlarged, rings on both sides of the edge.
        float[] step = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1, 1, 1];
        using Image image = Image.FromPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(step.AsSpan()), 4, 1,
            PixelFormat.RgbaF32, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Premultiplied);

        using Image result = ImageProcessor.Run(image, new(), new ResizeOperation { Width = 32, Height = 1, Filter = ResizeFilter.Lanczos });

        float[] pixels = result.RootFrame.AsSpan<float>().ToArray();
        for (int i = 0; i < pixels.Length; i += 4)
        {
            Assert.True(pixels[i] >= 0f);
            Assert.InRange(pixels[i + 3], 0f, 1f);
        }

        Assert.Contains(true, Enumerable.Range(0, 32).Select(x => pixels[x * 4] > 1f));
    }

    [Fact]
    public void Lanczos_FitsToAMaximumSize()
    {
        using Image image = Rgba8(Pattern(100, 30, seed: 7), 100, 30, ColorSpace.Srgb);
        using Image fitted = ImageProcessor.Run(image, new(), new FitMaxSizeOperation { MaxSize = 32, Filter = ResizeFilter.Lanczos });

        Assert.Equal((25, 7), (fitted.Width, fitted.Height));
    }

    [Fact]
    public void LanczosMips_GoDownToOnePixelAndKeepASolidColor()
    {
        byte[] solid = Filled(13, 5, (_, _) => [200, 100, 50, 128]);

        List<byte[]> levels = Mips(solid, 13, 5, ColorSpace.Srgb, new BuildMipChainOperation { Filter = MipmapFilter.Lanczos }, fast: true);

        Assert.Equal([13 * 5, 6 * 2, 3, 1], levels.Select(level => level.Length / 4));
        foreach (byte[] level in levels)
            for (int i = 0; i < level.Length; i += 4)
                Assert.Equal([200, 100, 50, 128], level.AsSpan(i, 4).ToArray());
    }

    [Fact]
    public void LanczosMips_AreSharperThanBoxMips()
    {
        // A soft-edged bright square: the Lanczos chain keeps more of its contrast at the second level.
        byte[] square = Filled(32, 32, (x, y) =>
        {
            float distance = MathF.Max(MathF.Abs(x - 15.5f), MathF.Abs(y - 15.5f));
            byte value = (byte)Math.Clamp((int)((10.5f - distance) * 64), 0, 255);
            return [value, value, value, 255];
        });

        byte[] box = Mips(square, 32, 32, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast: false)[2];
        byte[] lanczos = Mips(square, 32, 32, ColorSpace.LinearSrgb, new BuildMipChainOperation { Filter = MipmapFilter.Lanczos }, fast: false)[2];

        Assert.True(Contrast(lanczos) > Contrast(box), $"Lanczos {Contrast(lanczos)}, box {Contrast(box)}.");

        // The steepest step between neighbouring texels along the middle row, which a blurrier chain makes gentler.
        static int Contrast(byte[] level)
        {
            int steepest = 0;
            for (int x = 1; x < 8; x++)
                steepest = Math.Max(steepest, Math.Abs(level[((4 * 8) + x) * 4] - level[((4 * 8) + x - 1) * 4]));
            return steepest;
        }
    }

    // ---- Normal maps -------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NormalMapMips_StayUnitLength(bool fast)
    {
        byte[][] normals = [[255, 128, 128], [128, 255, 128], [0, 128, 128], [128, 0, 128]];
        byte[] pixels = Filled(2, 2, (x, y) => [.. normals[(y * 2) + x], 255]);

        byte[] top = Mips(pixels, 2, 2, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast, normals: true)[1];
        byte[] plain = Mips(pixels, 2, 2, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast)[1];

        Assert.InRange(UnsignedLength(top), 0.98f, 1.02f);
        Assert.InRange((top[2] / 127.5f) - 1, 0.98f, 1f);
        Assert.True(UnsignedLength(plain) < 0.9f, "Without a renormalize first, the mips are averaged like colour.");

        static float UnsignedLength(byte[] pixel)
        {
            float nx = (pixel[0] / 127.5f) - 1, ny = (pixel[1] / 127.5f) - 1, nz = (pixel[2] / 127.5f) - 1;
            return MathF.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
        }
    }

    [Fact]
    public void NormalMapMips_FollowTheRenormalizeEncoding()
    {
        // Signed normals pointing four ways, whose average is straight up but a quarter of unit length.
        float[] normals = [1, 0, 0, 1, 0, 1, 0, 1, -1, 0, 0, 1, 0, -1, 0, 1];
        using Image image = Image.FromPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes(normals.AsSpan()), 2, 2,
            PixelFormat.RgbaF32, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);

        using Image result = ImageProcessor.Run(image, new(), new RenormalizeOperation { Encoding = NormalEncoding.Signed }, new BuildMipChainOperation());

        Span<float> top = result.Frames[1].AsSpan<float>();
        Assert.Equal(1f, top[2], 0.001f);
    }

    [Fact]
    public void NormalMapMips_FollowNormalsFromHeight()
    {
        byte[] pixels = Filled(8, 8, (x, y) => [(byte)((x * x * 4) + (y * 9)), 0, 0, 255]);
        using Image image = Rgba8(pixels, 8, 8, ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = PixelFormat.RgbaF32 }, new ComputeNormalsFromHeightOperation { Strength = 16f }, new BuildMipChainOperation());

        foreach (ImageFrame frame in result.Frames)
        {
            Span<float> pixel = frame.AsSpan<float>();
            float nx = (pixel[0] * 2) - 1, ny = (pixel[1] * 2) - 1, nz = (pixel[2] * 2) - 1;
            Assert.Equal(1f, MathF.Sqrt((nx * nx) + (ny * ny) + (nz * nz)), 0.001f);
        }
    }

    [Theory]
    [InlineData(RowOrder.BottomFirst)]
    [InlineData(RowOrder.TopFirst)]
    public void NormalsFromHeight_TiltAwayFromRisingGround(RowOrder rowOrder)
    {
        // Height rises to the right and towards the top of the picture.
        byte[] pixels = Filled(8, 8, (x, y) =>
        {
            int up = rowOrder == RowOrder.BottomFirst ? y : 7 - y;
            byte height = (byte)((x * 20) + (up * 5));
            return [height, height, height, 255];
        });

        using Image image = Image.FromPixels(pixels, 8, 8, PixelFormat.Rgba8,
            colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight, rowOrder: rowOrder);
        using Image normals = ImageProcessor.Run(image, Store8, new ComputeNormalsFromHeightOperation { Strength = 8f });
        byte[] result = normals.RootFrame.Pixels.ToArray();

        int middle = ((4 * 8) + 4) * 4;
        Assert.True(result[middle] < 128, "Height rising to the right tilts the normal to the left.");
        Assert.True(result[middle + 1] < 128, "Height rising upwards tilts the normal down.");
        Assert.Equal(255, result[middle + 3]);
        Assert.Equal(ColorSpace.LinearSrgb, normals.ColorSpace);
    }

    [Fact]
    public void Renormalize_RebuildsZAndLabelsTheResultLinear()
    {
        byte[] flat = Filled(1, 1, (_, _) => [128, 128, 0, 77]);

        using Image image = Rgba8(flat, 1, 1, ColorSpace.Unspecified);
        using Image result = ImageProcessor.Run(image, Store8, new RenormalizeOperation());

        Assert.Equal(ColorSpace.LinearSrgb, result.ColorSpace);
        Assert.Equal(255, result.RootFrame.Pixels[2]);
        Assert.Equal(77, result.RootFrame.Pixels[3]);
    }

    // ---- Mip chains --------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mips_AverageSrgbAsLight(bool fast)
    {
        byte[] pixels = [0, 0, 0, 0, 255, 255, 255, 255, 0, 0, 0, 0, 255, 255, 255, 255];

        byte[] srgb = Mips(pixels, 2, 2, ColorSpace.Srgb, new BuildMipChainOperation(), fast)[1];
        byte[] linear = Mips(pixels, 2, 2, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast)[1];

        Assert.Equal(188, srgb[0]);
        Assert.Equal(128, srgb[3]);
        Assert.Equal(128, linear[0]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mips_GoDownToOnePixel(bool fast)
    {
        List<byte[]> levels = Mips(Pattern(13, 5, seed: 1), 13, 5, ColorSpace.Srgb, new BuildMipChainOperation(), fast);

        Assert.Equal([13 * 5, 6 * 2, 3, 1], levels.Select(level => level.Length / 4));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservedCoverage_LeavesOpaqueAlphaAlone(bool fast)
    {
        byte[] pixels = Pattern(16, 16, seed: 3);
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;

        List<byte[]> levels = Mips(pixels, 16, 16, ColorSpace.Srgb, new BuildMipChainOperation { CoverageCutoff = 0.5f }, fast);

        Assert.All(levels, level => Assert.All(level.Where((_, i) => i % 4 == 3), alpha => Assert.Equal(255, alpha)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PreservedCoverage_KeepsTheAlphaTestedAreaInEveryMip(bool fast)
    {
        // A checker of half opaque, half clear texels: plain averaging leaves every mip at half alpha, under a 0.6 cutoff.
        byte[] pixels = Filled(8, 8, (x, y) => [0, 0, 0, (byte)(((x + y) & 1) == 0 ? 255 : 0)]);

        byte[] plain = Mips(pixels, 8, 8, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast)[1];
        byte[] kept = Mips(pixels, 8, 8, ColorSpace.LinearSrgb, new BuildMipChainOperation { CoverageCutoff = 0.6f }, fast)[1];

        Assert.True(plain[3] < 153);
        Assert.True(kept[3] >= 153);
    }

    [Fact]
    public void Mips_RefuseAnUnknownColorSpace()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Unspecified);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(image, new(), new BuildMipChainOperation()));
    }

    [Fact]
    public void Mips_MustComeLast()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Srgb);
        Assert.Throws<ArgumentException>(() =>
            ImageProcessor.Run(image, new(), new BuildMipChainOperation(), new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha }));
        Assert.Throws<ArgumentException>(() => ImageProcessor.Run(image, new(), new BuildMipChainOperation(), new BuildMipChainOperation()));
    }

    [Fact]
    public void Output_RefusesInvalidValues()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Srgb);

        Refused(new OutputSpecification { PixelFormat = (PixelFormat)999 });
        Refused(new OutputSpecification { ColorSpace = (ColorSpace)7 });
        Refused(new OutputSpecification { Alpha = (AlphaMode)7 });
        Refused(new OutputSpecification { BlendSpace = ColorSpace.Unspecified });
        Refused(new OutputSpecification { RowOrder = (RowOrder)7 });

        void Refused(OutputSpecification output) =>
            Assert.Throws<ArgumentOutOfRangeException>(() => ImageProcessor.Run(image, output));
    }

    [Fact]
    public void Format_AppliesToEveryMipLevel()
    {
        using Image image = Rgba8(Pattern(8, 4, seed: 5), 8, 4, ColorSpace.Srgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = PixelFormat.Rgba16 }, new BuildMipChainOperation());

        Assert.Equal(PixelFormat.Rgba16, result.PixelFormat);
        Assert.Equal(4, result.Frames.Count);
        Assert.All(result.Frames, frame => Assert.Equal(PixelFormat.Rgba16, frame.PixelFormat));
    }

    [Fact]
    public void FastPath_KeepsTheSourceFormat()
    {
        using Image image = Image.FromPixels(Pattern(8, 4, seed: 2), 8, 4, PixelFormat.Rgba8,
            colorSpace: ColorSpace.Srgb, alpha: AlphaMode.Straight, rowOrder: RowOrder.BottomFirst);
        using Image result = ImageProcessor.Run(image, new(), new BuildMipChainOperation());

        Assert.Equal(PixelFormat.Rgba8, result.PixelFormat);
        Assert.Equal(4, result.Info.MipmapCount);
        Assert.All(result.Frames, frame =>
        {
            Assert.Equal(PixelFormat.Rgba8, frame.PixelFormat);
            Assert.Equal(ColorSpace.Srgb, frame.ColorSpace);
            Assert.Equal(RowOrder.BottomFirst, frame.RowOrder);
        });
        Assert.Equal([0, 1, 2, 3], result.Frames.Select(frame => frame.MipLevel));
    }

    [Theory]
    [InlineData(PixelFormat.L8)]
    [InlineData(PixelFormat.La8)]
    [InlineData(PixelFormat.Rgb8)]
    [InlineData(PixelFormat.Rgba8)]
    public void FastPath_AgreesWithTheFloatPath(PixelFormat format)
    {
        int channels = format.ChannelCount();
        byte[] pixels = Pattern(37, 23, seed: 4, channels);

        foreach (ColorSpace colorSpace in new[] { ColorSpace.Srgb, ColorSpace.LinearSrgb })
        {
            foreach (BuildMipChainOperation mips in new[] { new BuildMipChainOperation(), new BuildMipChainOperation { CoverageCutoff = 0.5f } })
            {
                using Image image = Image.FromPixels(pixels, 37, 23, format, colorSpace: colorSpace, alpha: AlphaMode.Straight);
                using Image fast = ImageProcessor.Run(image, new(), mips);
                using Image slow = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = format }, Identity, mips);

                Assert.Equal(slow.Frames.Count, fast.Frames.Count);
                for (int level = 0; level < fast.Frames.Count; level++)
                    AssertClose(slow.Frames[level].Pixels.ToArray(), fast.Frames[level].Pixels.ToArray(), 1, $"{colorSpace}, {mips}, level {level}");
            }
        }
    }

    [Fact]
    public void FastPath_AgreesWithTheFloatPathForNormalMaps()
    {
        byte[] pixels = NormalPattern(37, 23);
        RenormalizeOperation renormalize = new();
        BuildMipChainOperation mips = new();

        using Image image = Rgba8(pixels, 37, 23, ColorSpace.LinearSrgb);
        using Image fast = ImageProcessor.Run(image, new(), renormalize, mips);
        using Image slow = ImageProcessor.Run(image, Store8, Identity, renormalize, mips);

        // Only the fast path keeps the source format when the output is unset.
        Assert.Equal(PixelFormat.Rgba8, fast.PixelFormat);

        for (int level = 0; level < fast.Frames.Count; level++)
            AssertClose(slow.Frames[level].Pixels.ToArray(), fast.Frames[level].Pixels.ToArray(), 1, $"level {level}");
    }

    /// <summary>
    /// Pipelines an importer builds, on the sources it sees: a format, its colour space and alpha mode, the
    /// operations, how the result is stored, and whether the byte path takes them.
    /// </summary>
    private static readonly (PixelFormat Format, ColorSpace ColorSpace, AlphaMode Alpha, ImageOperation[] Operations, OutputSpecification Output, bool Fast)[] s_pathCases =
    [
        // PNG with alpha, JPEG and grey PNG through the usual importer pipeline, conversions that change nothing included.
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation { CoverageCutoff = 0.5f }], ImporterOutput, true),
        (PixelFormat.Rgb8, ColorSpace.Srgb, AlphaMode.Unspecified, [new BuildMipChainOperation { CoverageCutoff = 0.5f }], ImporterOutput, true),
        (PixelFormat.L8, ColorSpace.Srgb, AlphaMode.Unspecified, [new BuildMipChainOperation { CoverageCutoff = 0.5f }], ImporterOutput, true),
        (PixelFormat.La8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation { CoverageCutoff = 0.5f }], ImporterOutput, true),

        // A size limit the image already fits, and one it does not.
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new FitMaxSizeOperation { MaxSize = 2048 }, new BuildMipChainOperation()], new(), true),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new FitMaxSizeOperation { MaxSize = 16 }, new BuildMipChainOperation()], new(), false),

        // A resize to the size the image already is, and one to another size.
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new ResizeOperation { Width = 37, Height = 23 }, new BuildMipChainOperation()], new(), true),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new ResizeOperation { Width = 37, Height = 22 }, new BuildMipChainOperation()], new(), false),

        // No mip chain: a copy, or a widening.
        (PixelFormat.Rgb8, ColorSpace.Srgb, AlphaMode.Unspecified, [], new(), true),
        (PixelFormat.Rgb8, ColorSpace.Srgb, AlphaMode.Unspecified, [], new OutputSpecification { PixelFormat = PixelFormat.Rgba8 }, true),
        (PixelFormat.L8, ColorSpace.LinearSrgb, AlphaMode.Unspecified, [], new OutputSpecification { PixelFormat = PixelFormat.Rgb8, ColorSpace = ColorSpace.LinearSrgb }, true),

        // A normal map, with and without mips.
        (PixelFormat.Rgb8, ColorSpace.LinearSrgb, AlphaMode.Unspecified,
            [new RenormalizeOperation(), new BuildMipChainOperation()], new OutputSpecification { PixelFormat = PixelFormat.Rgba8, Alpha = AlphaMode.Straight }, true),
        (PixelFormat.Rgba8, ColorSpace.Unspecified, AlphaMode.Straight, [new RenormalizeOperation()], new(), true),

        // Rows stored in the other order, and alpha the source has already.
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation()], new OutputSpecification { RowOrder = RowOrder.BottomFirst }, true),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Premultiplied, [new BuildMipChainOperation()], new OutputSpecification { Alpha = AlphaMode.Premultiplied }, true),
        (PixelFormat.Rgb8, ColorSpace.Srgb, AlphaMode.Unspecified, [], new OutputSpecification { Alpha = AlphaMode.Premultiplied, BlendSpace = ColorSpace.Srgb }, true),

        // Conversions that change the stored values, filters and formats the byte path lacks.
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation()], new OutputSpecification { ColorSpace = ColorSpace.LinearSrgb }, false),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Premultiplied, [new BuildMipChainOperation()], new OutputSpecification { Alpha = AlphaMode.Straight }, false),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation()], new OutputSpecification { PixelFormat = PixelFormat.Rgb8 }, false),
        (PixelFormat.La8, ColorSpace.Srgb, AlphaMode.Straight, [], new OutputSpecification { PixelFormat = PixelFormat.Rgb8 }, false),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation { Filter = MipmapFilter.Lanczos }], new(), false),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Premultiplied, [new BuildMipChainOperation { CoverageCutoff = 0.5f }], new(), false),
        (PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Premultiplied, [], new OutputSpecification { Alpha = AlphaMode.Premultiplied, BlendSpace = ColorSpace.Srgb }, false),
        (PixelFormat.Rgba16, ColorSpace.Srgb, AlphaMode.Straight, [new BuildMipChainOperation()], new(), false),
    ];

    /// <summary>Packed RGBA8 pixels in another eight-bit format.</summary>
    private static byte[] ToFormat(byte[] rgba, PixelFormat format)
    {
        int count = rgba.Length / 4;
        byte[] pixels = new byte[count * format.BytesPerPixel()];
        PixelConverter.ConvertRow(rgba, PixelFormat.Rgba8, pixels, format, count);
        return pixels;
    }

    private static OutputSpecification ImporterOutput => new() { PixelFormat = PixelFormat.Rgba8, ColorSpace = ColorSpace.Srgb, Alpha = AlphaMode.Straight };

    public static TheoryData<int> PathCases => [.. Enumerable.Range(0, s_pathCases.Length)];

    [Theory]
    [MemberData(nameof(PathCases))]
    public void FastPath_TakesTheImporterPipelines(int index)
    {
        (PixelFormat format, ColorSpace colorSpace, AlphaMode alpha, ImageOperation[] operations, OutputSpecification output, bool expected) = s_pathCases[index];
        using Image image = Image.FromPixels(new byte[37 * 23 * format.BytesPerPixel()], 37, 23, format, colorSpace: colorSpace, alpha: alpha);

        Assert.Equal(expected, TakesFastPath(image, operations, output));
    }

    [Theory]
    [MemberData(nameof(PathCases))]
    public void FastPath_AgreesWithTheFloatPathForImporterPipelines(int index)
    {
        (PixelFormat format, ColorSpace colorSpace, AlphaMode alpha, ImageOperation[] operations, OutputSpecification output, bool expected) = s_pathCases[index];
        if (!expected || format.BytesPerChannel() != 1)
            return;

        byte[] pixels = operations.Any(operation => operation is RenormalizeOperation)
            ? ToFormat(NormalPattern(37, 23), format)
            : Pattern(37, 23, seed: 9, format.ChannelCount());
        using Image image = Image.FromPixels(pixels, 37, 23, format, colorSpace: colorSpace, alpha: alpha);
        using Image fast = ImageProcessor.Run(image, output, operations);
        using Image slow = ImageProcessor.Run(image, output, [Identity, .. operations]);

        // Keeping coverage scales alpha, and with it the rounding each byte level carries into the next.
        int tolerance = operations.Any(operation => operation is BuildMipChainOperation { CoverageCutoff: not null }) ? 2 : 1;

        Assert.Equal(slow.PixelFormat, fast.PixelFormat);
        Assert.Equal(slow.ColorSpace, fast.ColorSpace);
        Assert.Equal(slow.Alpha, fast.Alpha);
        Assert.Equal(slow.RowOrder, fast.RowOrder);
        Assert.Equal(slow.Frames.Count, fast.Frames.Count);
        for (int level = 0; level < fast.Frames.Count; level++)
        {
            Assert.Equal(slow.Frames[level].ColorSpace, fast.Frames[level].ColorSpace);
            Assert.Equal(slow.Frames[level].Alpha, fast.Frames[level].Alpha);
            AssertClose(slow.Frames[level].Pixels.ToArray(), fast.Frames[level].Pixels.ToArray(), tolerance, $"level {level}");
        }
    }

    // ---- Alpha and channels ------------------------------------------------------------

    [Fact]
    public void DilateTransparent_BleedsColourWithoutTouchingAlpha()
    {
        byte[] pixels = new byte[3 * 1 * 4];
        pixels[0] = 200; pixels[1] = 100; pixels[2] = 50; pixels[3] = 255;

        byte[] result = Run(pixels, 3, 1, ColorSpace.Srgb, new DilateTransparentOperation());

        Assert.Equal(200, result[8]);
        Assert.Equal(0, result[11]);
    }

    [Fact]
    public void DilateTransparent_FillsAPremultipliedImageStoredStraight()
    {
        using Image image = Premultiplied8([200, 100, 50, 255, 0, 0, 0, 0], 2, 1);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { Alpha = AlphaMode.Straight }, new DilateTransparentOperation());

        Assert.Equal([200, 100, 50, 255, 200, 100, 50, 0], result.RootFrame.Pixels.ToArray());
    }

    // ---- Alpha mode --------------------------------------------------------------------

    [Fact]
    public void AlphaMode_ConvertsPremultipliedToStraight()
    {
        using Image image = Premultiplied8([100, 50, 0, 200, 0, 0, 0, 0], 2, 1);

        using Image result = ImageProcessor.Run(image, Store8 with { Alpha = AlphaMode.Straight });

        Assert.Equal(AlphaMode.Straight, result.Alpha);
        Assert.Equal(AlphaMode.Straight, result.RootFrame.Alpha);
        Assert.Equal([128, 64, 0, 200, 0, 0, 0, 0], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void AlphaMode_ConvertsStraightToPremultiplied()
    {
        using Image image = Rgba8([128, 64, 0, 200], 1, 1, ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, Store8 with { Alpha = AlphaMode.Premultiplied });

        Assert.Equal(AlphaMode.Premultiplied, result.Alpha);
        Assert.Equal([100, 50, 0, 200], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void AlphaMode_OnlyRelabelsAnImageWithoutAlpha()
    {
        byte[] pixels = [10, 20, 30, 40, 50, 60];
        using Image image = Image.FromPixels(pixels, 2, 1, PixelFormat.Rgb8, colorSpace: ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { Alpha = AlphaMode.Premultiplied });

        Assert.Equal(AlphaMode.Premultiplied, result.Alpha);
        Assert.Equal(pixels, result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void AlphaMode_RefusesAnUnknownAlphaMode()
    {
        using Image unknown = Image.FromPixels(new byte[4], 1, 1, PixelFormat.Rgba8, colorSpace: ColorSpace.LinearSrgb);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(unknown, new OutputSpecification { Alpha = AlphaMode.Straight }));
    }

    [Theory]
    [InlineData(ColorSpace.Srgb, 128)]        // white at half alpha is half of 255 as stored
    [InlineData(ColorSpace.LinearSrgb, 188)]  // or half the light, which sRGB stores as 188
    public void BlendSpace_DecidesWhichValuesAlphaMultiplies(ColorSpace blend, byte expected)
    {
        using Image image = Rgba8([255, 255, 255, 128], 1, 1, ColorSpace.Srgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { Alpha = AlphaMode.Premultiplied, BlendSpace = blend });

        Assert.Equal([expected, expected, expected, 128], result.RootFrame.Pixels.ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.5f)]
    public void AlphaMode_PremultipliesEveryMip(float? cutoff)
    {
        // However each level is made, premultiplied colour cannot be brighter than its alpha.
        byte[] pixels = Filled(4, 4, (x, _) => x < 2 ? [255, 0, 0, 128] : [0, 0, 0, 0]);
        using Image image = Rgba8(pixels, 4, 4, ColorSpace.LinearSrgb);

        foreach (ColorSpace blend in new[] { ColorSpace.Srgb, ColorSpace.LinearSrgb })
        {
            using Image result = ImageProcessor.Run(image, new OutputSpecification { Alpha = AlphaMode.Premultiplied, BlendSpace = blend }, new BuildMipChainOperation { CoverageCutoff = cutoff });

            Assert.All(result.Frames, frame =>
            {
                Assert.Equal(AlphaMode.Premultiplied, frame.Alpha);
                byte[] level = frame.Pixels.ToArray();
                for (int i = 0; i < level.Length; i += 4)
                    Assert.True(level[i] <= level[i + 3], $"{blend}: red {level[i]} is past alpha {level[i + 3]}.");
            });
        }
    }

    [Fact]
    public void AlphaMode_AdditivePixelsSurviveOperationsThatDoNotNeedStraightAlpha()
    {
        // Colour with no alpha, which only premultiplied pixels can hold.
        using Image image = Premultiplied8([200, 100, 40, 0], 1, 1);
        ChannelMatrix halve = new(System.Numerics.Matrix4x4.CreateScale(0.5f), System.Numerics.Vector4.Zero);

        using Image result = ImageProcessor.Run(image, new(), new MixChannelsOperation { Matrix = halve }, new ClampOperation { MaxMagnitude = 0.9f });

        Assert.Equal([100, 50, 20, 0], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void ChannelMix_GivesTheSamePictureHoweverAlphaIsStored()
    {
        using Image straight = Rgba8([128, 64, 0, 200], 1, 1, ColorSpace.LinearSrgb);
        using Image premultiplied = Premultiplied8([100, 50, 0, 200], 1, 1);

        foreach (ChannelMatrix matrix in new[] { ChannelMatrix.OpaqueAlpha, ChannelMatrix.InvertGreen, ChannelMatrix.RedFrom(0), ChannelMatrix.RedFrom(3) })
        {
            OutputSpecification output = new() { Alpha = AlphaMode.Straight };
            using Image one = ImageProcessor.Run(straight, output, new MixChannelsOperation { Matrix = matrix });
            using Image other = ImageProcessor.Run(premultiplied, output, new MixChannelsOperation { Matrix = matrix });
            AssertClose(one.RootFrame.Pixels.ToArray(), other.RootFrame.Pixels.ToArray(), 1, $"{matrix}");
        }
    }

    [Fact]
    public void Output_KeepsWhatTheSourceHasWhenUnspecified()
    {
        using Image image = Image.FromPixels(new byte[] { 10, 20, 30, 40 }, 1, 1, PixelFormat.Rgba8, colorSpace: ColorSpace.Srgb,
                                             alpha: AlphaMode.Premultiplied, rowOrder: RowOrder.BottomFirst);

        using Image result = ImageProcessor.Run(image, new OutputSpecification
        {
            PixelFormat = PixelFormat.Unknown,
            ColorSpace = ColorSpace.Unspecified,
            Alpha = AlphaMode.Unspecified,
            RowOrder = RowOrder.Unspecified,
        });

        Assert.Equal((PixelFormat.Rgba8, ColorSpace.Srgb, AlphaMode.Premultiplied, RowOrder.BottomFirst),
                     (result.PixelFormat, result.ColorSpace, result.Alpha, result.RowOrder));
        Assert.Equal([10, 20, 30, 40], result.RootFrame.Pixels.ToArray());
    }

    // ---- Crop --------------------------------------------------------------------------

    [Theory]
    [InlineData(RowOrder.TopFirst, true)]
    [InlineData(RowOrder.TopFirst, false)]
    [InlineData(RowOrder.BottomFirst, true)]
    [InlineData(RowOrder.BottomFirst, false)]
    public void Crop_TrimsTheSidesOfThePictureWhicheverRowIsStoredFirst(RowOrder rowOrder, bool first)
    {
        // Four columns and three rows, with padding at the end of each row that must not be read.
        byte[] rows = rowOrder == RowOrder.TopFirst
            ? [11, 12, 13, 14, 99, 21, 22, 23, 24, 99, 31, 32, 33, 34, 99]
            : [31, 32, 33, 34, 99, 21, 22, 23, 24, 99, 11, 12, 13, 14, 99];
        using Image image = Image.FromPixels(rows, 4, 3, PixelFormat.L8, 5, colorSpace: ColorSpace.Srgb, rowOrder: rowOrder);
        CropOperation crop = new() { Left = 1, Bottom = 1 };
        // A crop that comes first reads only its own pixels from the image, which takes a path of its own.

        using Image result = ImageProcessor.Run(image, new OutputSpecification { RowOrder = RowOrder.TopFirst }, first ? [crop] : [Identity, crop]);

        Assert.Equal((3, 2), (result.Width, result.Height));
        Assert.Equal([12, 13, 14, 22, 23, 24], result.RootFrame.Pixels.ToArray());
    }

    [Theory]
    [InlineData(RowOrder.TopFirst)]
    [InlineData(RowOrder.BottomFirst)]
    public void Crop_PadsWithTransparencyWhereNegative(RowOrder rowOrder)
    {
        using Image image = Image.FromPixels(new byte[] { 9, 8, 7 }, 1, 1, PixelFormat.Rgb8, colorSpace: ColorSpace.Srgb, rowOrder: rowOrder);

        using Image result = ImageProcessor.Run(image, Store8 with { RowOrder = RowOrder.TopFirst }, new CropOperation { Left = -1, Right = -1, Top = -2, Bottom = -1 });

        Assert.Equal(Filled(3, 4, (x, y) => (x, y) == (1, 2) ? [9, 8, 7, 255] : [0, 0, 0, 0]), result.RootFrame.Pixels.ToArray());
    }

    [Theory]
    [InlineData(10, -8, 1, 1)]
    [InlineData(-8, 10, 1, 1)]
    [InlineData(1, 1, 10, -8)]
    [InlineData(int.MaxValue, -int.MaxValue, 1, 1)]
    public void Crop_IsAllTransparentWhereItMissesTheImage(int left, int right, int top, int bottom)
    {
        byte[] solid = Filled(4, 4, (_, _) => [1, 2, 3, 255]);

        byte[] result = Run(solid, 4, 4, ColorSpace.Srgb, new CropOperation { Left = left, Right = right, Top = top, Bottom = bottom });

        Assert.NotEmpty(result);
        Assert.All(result, value => Assert.Equal(0, value));
    }

    [Fact]
    public void Crop_RefusesToPadAFormatWithoutAlpha()
    {
        using Image image = Image.FromPixels(new byte[] { 9, 8, 7 }, 1, 1, PixelFormat.Rgb8, colorSpace: ColorSpace.Srgb);

        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(image, new(), new CropOperation { Right = -1 }));
    }

    [Theory]
    [InlineData(2, 2, 0, 0)]
    [InlineData(0, 0, 0, 5)]
    [InlineData(int.MinValue, 0, 0, 0)]
    public void Crop_RefusesToLeaveNothingOrTooMuch(int left, int right, int top, int bottom)
    {
        using Image image = Rgba8(new byte[4 * 4 * 4], 4, 4, ColorSpace.Srgb);

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageProcessor.Run(image, new(), new CropOperation { Left = left, Right = right, Top = top, Bottom = bottom }));
    }

    [Fact]
    public void Crop_OfNothingStaysOnTheFastPath()
    {
        using Image image = Rgba8(new byte[4 * 4 * 4], 4, 4, ColorSpace.Srgb);

        Assert.True(TakesFastPath(image, [new CropOperation()]));
        Assert.False(TakesFastPath(image, [new CropOperation { Left = 1 }]));
    }

    // ---- Row order ---------------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RowOrder_ReversesTheRowsAndSaysSo(bool fast)
    {
        using Image image = Image.FromPixels(new byte[] { 1, 2, 3, 4, 5, 6 }, 2, 3, PixelFormat.L8, colorSpace: ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { RowOrder = RowOrder.BottomFirst }, fast ? [] : [Identity]);

        Assert.Equal([5, 6, 3, 4, 1, 2], result.RootFrame.Pixels.ToArray());
        Assert.Equal(RowOrder.BottomFirst, result.RowOrder);
        Assert.Equal(RowOrder.BottomFirst, result.RootFrame.RowOrder);
    }

    [Fact]
    public void RowOrder_DoesNotTiltNormalsFromHeight()
    {
        byte[] pixels = Filled(8, 8, (x, y) => [(byte)(y * 20), (byte)(y * 20), (byte)(y * 20), 255]);
        using Image image = Rgba8(pixels, 8, 8, ColorSpace.LinearSrgb);
        ImageOperation[] operations = [new ComputeNormalsFromHeightOperation { Strength = 8f }];

        using Image bottom = ImageProcessor.Run(image, new(), operations);
        using Image top = ImageProcessor.Run(image, new OutputSpecification { RowOrder = RowOrder.TopFirst }, operations);

        for (int y = 0; y < 8; y++)
            Assert.Equal(bottom.RootFrame.GetRow(y).ToArray(), top.RootFrame.GetRow(7 - y).ToArray());
    }

    [Fact]
    public void GreyOutput_StoresTheRedChannelRatherThanLuminance()
    {
        using Image image = Image.FromPixels([10, 200, 90], 1, 1, PixelFormat.Rgb8, colorSpace: ColorSpace.LinearSrgb);
        using Image result = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = PixelFormat.L8 });

        Assert.Equal(10, result.Pixels[0]);
    }

    [Fact]
    public void SingleChannel_StoresTheChosenChannelInL8()
    {
        byte[] pixels = [10, 1, 2, 30, 20, 1, 2, 40, 30, 1, 2, 50, 40, 1, 2, 60];
        using Image image = Rgba8(pixels, 2, 2, ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, new OutputSpecification { PixelFormat = PixelFormat.L8 }, new MixChannelsOperation { Matrix = ChannelMatrix.RedFrom(3) });

        Assert.Equal(PixelFormat.L8, result.PixelFormat);
        Assert.Equal([30, 40, 50, 60], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void ChannelMix_PresetsDoWhatTheySay()
    {
        byte[] pixel = [255, 64, 0, 10];

        Assert.Equal([255, 64, 0, 255], Run(pixel, 1, 1, ColorSpace.LinearSrgb, new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha }));
        Assert.Equal([255, 191, 0, 10], Run(pixel, 1, 1, ColorSpace.LinearSrgb, new MixChannelsOperation { Matrix = ChannelMatrix.InvertGreen }));
        Assert.Equal([64, 0, 0, 255], Run(pixel, 1, 1, ColorSpace.LinearSrgb, new MixChannelsOperation { Matrix = ChannelMatrix.RedFrom(1) }));
    }

    // ---- Alpha from luminance ----------------------------------------------------------

    [Fact]
    public void AlphaFromLuminance_GivesAnSrgbGreyItsStoredValue()
    {
        byte[] result = Run([128, 128, 128, 10, 200, 200, 200, 255], 2, 1, ColorSpace.Srgb, new ComputeAlphaFromLuminanceOperation());

        Assert.Equal([128, 128, 128, 128, 200, 200, 200, 200], result);
    }

    [Fact]
    public void AlphaFromLuminance_GivesAColourTheAlphaOfAnEquallyBrightGrey()
    {
        // Linear luminance 0.2126 + 0.7152 * 0.571 + 0.0722 * 0.007 = 0.622, which sRGB encodes as 207.
        byte[] result = Run([255, 199, 20, 0], 1, 1, ColorSpace.Srgb, new ComputeAlphaFromLuminanceOperation());

        Assert.Equal([255, 199, 20], result[..3]);
        Assert.InRange(result[3], 206, 208);
    }

    [Fact]
    public void AlphaFromLuminance_UsesTheStoredValuesOfALinearImage()
    {
        // 0.2126 + 0.7152 * 64 / 255 = 0.392, or 100.
        Assert.Equal([255, 64, 0, 100], Run([255, 64, 0, 10], 1, 1, ColorSpace.LinearSrgb, new ComputeAlphaFromLuminanceOperation()));
    }

    [Fact]
    public void AlphaFromLuminance_GivesAnOpaqueImageAlpha()
    {
        using Image rgb = Image.FromPixels(new byte[] { 128, 128, 128 }, 1, 1, PixelFormat.Rgb8, colorSpace: ColorSpace.Srgb);
        using Image result = ImageProcessor.Run(rgb, Store8, new ComputeAlphaFromLuminanceOperation());

        Assert.Equal([128, 128, 128, 128], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void AlphaFromLuminance_ReadsThePictureOfAPremultipliedImage()
    {
        using Image image = Premultiplied8([64, 64, 64, 128], 1, 1);

        // Straight, the grey is 127.5, which is its new alpha. The result stays premultiplied, as the source is.
        using Image result = ImageProcessor.Run(image, new(), new ComputeAlphaFromLuminanceOperation());

        Assert.Equal(AlphaMode.Premultiplied, result.Alpha);
        Assert.Equal([64, 64, 64, 128], result.RootFrame.Pixels.ToArray());
    }

    [Theory]
    [InlineData(ColorSpace.Srgb)]
    [InlineData(ColorSpace.LinearSrgb)]
    public void AlphaFromLuminance_DoesNotDependOnHowTheResultIsStored(ColorSpace stored)
    {
        using Image image = Rgba8([128, 128, 128, 255], 1, 1, ColorSpace.Srgb);
        OutputSpecification output = new() { ColorSpace = stored };

        using Image own = ImageProcessor.Run(image, output, new ComputeAlphaFromLuminanceOperation());
        using Image linear = ImageProcessor.Run(image, output, new ComputeAlphaFromLuminanceOperation { ColorSpace = ColorSpace.LinearSrgb });

        Assert.Equal(128, own.RootFrame.Pixels[3]);
        Assert.Equal(55, linear.RootFrame.Pixels[3]);
    }

    // ---- Colour space ------------------------------------------------------------------

    [Fact]
    public void ColorSpace_ConvertsSrgbToLinear()
    {
        using Image image = Rgba8([128, 128, 128, 200], 1, 1, ColorSpace.Srgb);

        using Image result = ImageProcessor.Run(image, Store8 with { ColorSpace = ColorSpace.LinearSrgb });

        Assert.Equal(ColorSpace.LinearSrgb, result.ColorSpace);
        Assert.Equal(ColorSpace.LinearSrgb, result.RootFrame.ColorSpace);
        Assert.Equal([55, 55, 55, 200], result.RootFrame.Pixels.ToArray());
    }

    [Fact]
    public void ColorSpace_ConvertsLinearToSrgb()
    {
        using Image image = Rgba8([55, 55, 55, 200], 1, 1, ColorSpace.LinearSrgb);

        using Image result = ImageProcessor.Run(image, Store8 with { ColorSpace = ColorSpace.Srgb });

        Assert.Equal(ColorSpace.Srgb, result.ColorSpace);
        byte[] pixel = result.RootFrame.Pixels.ToArray();
        Assert.All(pixel.AsSpan(0, 3).ToArray(), value => Assert.InRange(value, 127, 128));
        Assert.Equal(200, pixel[3]);
    }

    [Fact]
    public void ColorSpace_DoesNotChangeHowMipsAreAveraged()
    {
        // Black and white average to half the light, which is 128 when stored linear and 188 when stored as sRGB.
        byte[] pixels = Filled(2, 1, (x, _) => x == 0 ? [0, 0, 0, 255] : [255, 255, 255, 255]);

        byte[] linear = Mips(pixels, 2, 1, ColorSpace.Srgb, new BuildMipChainOperation(), fast: false, convertTo: ColorSpace.LinearSrgb)[1];
        byte[] srgb = Mips(pixels, 2, 1, ColorSpace.Srgb, new BuildMipChainOperation(), fast: false)[1];

        Assert.InRange(linear[0], 127, 128);
        Assert.InRange(srgb[0], 187, 188);
    }

    [Fact]
    public void ColorSpace_RefusesAnUnknownColorSpace()
    {
        using Image unknown = Rgba8(new byte[4], 1, 1, ColorSpace.Unspecified);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(unknown, new OutputSpecification { ColorSpace = ColorSpace.Srgb }));
    }

    [Fact]
    public void Normals_RefuseToBeStoredAsSrgb()
    {
        using Image image = Rgba8([128, 128, 255, 255], 1, 1, ColorSpace.LinearSrgb);
        Assert.Throws<InvalidOperationException>(() =>
            ImageProcessor.Run(image, new OutputSpecification { ColorSpace = ColorSpace.Srgb }, new RenormalizeOperation()));
    }

    [Fact]
    public void Normals_RefuseAnSrgbImage()
    {
        // The sRGB curve would bend the stored values before they are read as normals or heights.
        using Image srgb = Rgba8([128, 128, 255, 255], 1, 1, ColorSpace.Srgb);
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(srgb, Store8, new RenormalizeOperation()));
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(srgb, Store8, new ComputeNormalsFromHeightOperation { Strength = 1f }));
    }

    [Fact]
    public void Normals_ReadAnUnlabelledImageAsStored()
    {
        using Image unknown = Rgba8([128, 128, 255, 255], 1, 1, ColorSpace.Unspecified);

        using Image result = ImageProcessor.Run(unknown, Store8, new RenormalizeOperation());

        Assert.Equal(ColorSpace.LinearSrgb, result.ColorSpace);
        byte[] pixel = result.RootFrame.Pixels.ToArray();
        Assert.InRange(pixel[0], 127, 128);
        Assert.InRange(pixel[1], 127, 128);
        Assert.Equal(255, pixel[2]);
    }

    // ---- The pipeline ------------------------------------------------------------------

    [Fact]
    public void Format_IsTheSourceFormatWhenUnset()
    {
        using Image image = Rgba8(Pattern(4, 4, seed: 6), 4, 4, ColorSpace.Srgb);
        using Image result = ImageProcessor.Run(image, new(), new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha }, new BuildMipChainOperation());

        Assert.Equal(PixelFormat.Rgba8, result.PixelFormat);
        Assert.All(result.Frames, frame => Assert.Equal(PixelFormat.Rgba8, frame.PixelFormat));
        Assert.Equal(ColorSpace.Srgb, result.ColorSpace);
    }

    [Fact]
    public void Format_RefusesToDropChannelsTheOperationsFilled()
    {
        using Image grey = Image.FromPixels(new byte[16], 4, 4, PixelFormat.L8, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);
        using Image rgb = Image.FromPixels(new byte[48], 4, 4, PixelFormat.Rgb8, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);

        // Normals have colour, and alpha from luminance is not opaque.
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(grey, new(), new ComputeNormalsFromHeightOperation { Strength = 1f }));
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(grey, new(), new RenormalizeOperation()));
        Assert.Throws<InvalidOperationException>(() => ImageProcessor.Run(rgb, new(), new ComputeAlphaFromLuminanceOperation()));

        // Asking for a format that holds them is fine.
        using Image normals = ImageProcessor.Run(grey, new OutputSpecification { PixelFormat = PixelFormat.Rgb8 }, new ComputeNormalsFromHeightOperation { Strength = 1f });
        Assert.Equal(PixelFormat.Rgb8, normals.PixelFormat);
    }

    [Fact]
    public void Format_KeepsMixesThatFitTheSource()
    {
        using Image grey = Image.FromPixels(new byte[] { 10, 20, 30, 40 }, 2, 2, PixelFormat.L8, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);
        using Image rgb = Image.FromPixels(new byte[12], 2, 2, PixelFormat.Rgb8, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);

        // Scaling all three colour channels alike keeps grey grey, and nothing here makes an opaque image see-through.
        ChannelMatrix halve = new(System.Numerics.Matrix4x4.CreateScale(0.5f, 0.5f, 0.5f), System.Numerics.Vector4.Zero);
        using Image halved = ImageProcessor.Run(grey, new(), new MixChannelsOperation { Matrix = halve });
        using Image opaque = ImageProcessor.Run(rgb, new(), new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha }, new MixChannelsOperation { Matrix = ChannelMatrix.Identity });

        Assert.Equal([5, 10, 15, 20], halved.RootFrame.Pixels.ToArray());
        Assert.Equal(PixelFormat.Rgb8, opaque.PixelFormat);
    }

    [Fact]
    public void Run_ProcessesEveryArraySlice()
    {
        using Image array = Image.Load(TestFiles.PolyHaven("Array.dds"), new DecodeOptions { Alpha = AlphaMode.Straight, DecodeAllFrames = true });
        using Image result = ImageProcessor.Run(array, Store8, new FitMaxSizeOperation { MaxSize = 16 }, new BuildMipChainOperation());

        // 62x45 halves to 15x11, whose chain is 15x11, 7x5, 3x2, 1x1.
        Assert.Equal(3 * 4, result.Frames.Count);
        Assert.Equal(4, result.Info.MipmapCount);
        Assert.Equal(
            [(0, 0), (0, 1), (0, 2), (0, 3), (1, 0), (1, 1), (1, 2), (1, 3), (2, 0), (2, 1), (2, 2), (2, 3)],
            result.Frames.Select(frame => (frame.ArraySlice, frame.MipLevel)));
        Assert.Equal((15, 11), (result.Width, result.Height));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Run_OnAFrame_ProcessesThatSurfaceAlone(bool fast)
    {
        using Image array = Image.Load(TestFiles.PolyHaven("Array.dds"), new DecodeOptions { Alpha = AlphaMode.Straight, DecodeAllFrames = true });
        ImageOperation[] operations = fast
            ? [new BuildMipChainOperation()]
            : [Identity, new BuildMipChainOperation()];
        ImageFrame slice = array.Frames.Single(frame => frame.ArraySlice == 1 && frame.MipLevel == 0);
        byte[] before = slice.Pixels.ToArray();

        using Image whole = ImageProcessor.Run(array, Store8, operations);
        using Image result = ImageProcessor.Run(slice, Store8, operations);

        // The result is a one-surface image: slice zero, with the same levels the slice gets in the whole run.
        ImageFrame[] expected = [.. whole.Frames.Where(frame => frame.ArraySlice == 1)];
        Assert.Equal(expected.Length, result.Frames.Count);
        Assert.Equal(expected.Length, result.Info.MipmapCount);
        for (int level = 0; level < expected.Length; level++)
        {
            Assert.Equal((0, level), (result.Frames[level].ArraySlice, result.Frames[level].MipLevel));
            Assert.Equal(expected[level].Pixels.ToArray(), result.Frames[level].Pixels.ToArray());
        }

        Assert.Equal(before, slice.Pixels.ToArray());
    }

    [Fact]
    public void Run_OnAFrame_RefusesBeforeTouchingPixels()
    {
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Srgb);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImageProcessor.Run(image.RootFrame, new(), new ResizeOperation { Width = 1, Height = 1 }, new FitMaxSizeOperation { MaxSize = 0 }));
    }

    [Fact]
    public void Run_RefusesBeforeTouchingPixels()
    {
        // The second operation is invalid, so the first never runs.
        using Image image = Rgba8(new byte[16], 2, 2, ColorSpace.Srgb);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ImageProcessor.Run(image, new(), new ResizeOperation { Width = 1, Height = 1 }, new FitMaxSizeOperation { MaxSize = 0 }));
    }

    [Fact]
    public void Operations_CompareByValue()
    {
        Assert.Equal(new ResizeOperation { Width = 4, Height = 4 }, new ResizeOperation { Width = 4, Height = 4 });
        Assert.Equal(new MixChannelsOperation { Matrix = ChannelMatrix.InvertGreen }, new MixChannelsOperation { Matrix = ChannelMatrix.InvertGreen });
        Assert.NotEqual(new MixChannelsOperation { Matrix = ChannelMatrix.InvertGreen }, new MixChannelsOperation { Matrix = ChannelMatrix.OpaqueAlpha });
    }

    // ---- Helpers -----------------------------------------------------------------------

    /// <summary>An operation that changes nothing, which forces the float path.</summary>
    internal static MixChannelsOperation Identity => new() { Matrix = ChannelMatrix.Identity };

    /// <summary>Stores the result as RGBA8.</summary>
    internal static OutputSpecification Store8 => new() { PixelFormat = PixelFormat.Rgba8 };

    /// <summary>Whether a run would stay in bytes.</summary>
    private static bool TakesFastPath(Image image, ImageOperation[] operations, OutputSpecification? output = null)
    {
        WorkingSurfaceInfo info = ImageProcessor.InfoOf(image.RootFrame);
        OutputSpecification resolved = (output ?? new()).Resolve(image.RootFrame, ImageProcessor.Plan(info, operations));
        return ByteMipChain.Match(operations, info, image.PixelFormat, resolved) is not null;
    }

    internal static Image Rgba8(byte[] pixels, int width, int height, ColorSpace colorSpace) =>
        Image.FromPixels(pixels, width, height, PixelFormat.Rgba8, colorSpace: colorSpace,
                         alpha: AlphaMode.Straight, rowOrder: RowOrder.BottomFirst);

    internal static Image Premultiplied8(byte[] pixels, int width, int height) =>
        Image.FromPixels(pixels, width, height, PixelFormat.Rgba8, colorSpace: ColorSpace.LinearSrgb,
                         alpha: AlphaMode.Premultiplied, rowOrder: RowOrder.BottomFirst);

    /// <summary>Runs the operations on straight-alpha RGBA8 pixels, bottom row first, and returns RGBA8.</summary>
    internal static byte[] Run(byte[] pixels, int width, int height, ColorSpace colorSpace, params ImageOperation[] operations)
    {
        using Image image = Rgba8(pixels, width, height, colorSpace);
        using Image result = ImageProcessor.Run(image, Store8, operations);
        return result.RootFrame.Pixels.ToArray();
    }

    /// <summary>
    /// The RGBA8 mip chain of straight-alpha pixels, through the fast path or the float path, with
    /// <paramref name="normals"/> renormalized first, stored in <paramref name="convertTo"/> when it is given.
    /// </summary>
    internal static List<byte[]> Mips(byte[] pixels, int width, int height, ColorSpace colorSpace, BuildMipChainOperation mips,
                                      bool fast, bool normals = false, ColorSpace convertTo = ColorSpace.Unspecified)
    {
        using Image image = Rgba8(pixels, width, height, colorSpace);
        List<ImageOperation> operations = [];
        if (!fast)
            operations.Add(Identity);
        if (normals)
            operations.Add(new RenormalizeOperation());
        operations.Add(mips);
        using Image result = ImageProcessor.Run(image, Store8 with { ColorSpace = convertTo }, operations);
        return [.. result.Frames.Select(frame => frame.Pixels.ToArray())];
    }

    internal static byte[] Filled(int width, int height, Func<int, int, byte[]> pixel)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                pixel(x, y).CopyTo(pixels, ((y * width) + x) * 4);
        return pixels;
    }

    /// <summary>
    /// Repeatable test content: smooth gradients with noise on top, and alpha that is fully transparent in one
    /// corner, opaque in another and in between elsewhere.
    /// </summary>
    internal static byte[] Pattern(int width, int height, int seed, int channels = 4)
    {
        Random random = new(seed);
        byte[] pixels = new byte[width * height * channels];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int at = ((y * width) + x) * channels;
                for (int c = 0; c < channels; c++)
                {
                    bool alpha = channels is 2 or 4 && c == channels - 1;
                    int value = alpha
                        ? Math.Clamp(((x - (width / 4)) * 400 / width) + random.Next(-20, 20), 0, 255)
                        : Math.Clamp((((x * (c + 1)) + (y * (3 - c))) * 255 / (width + height)) + random.Next(-40, 40), 0, 255);
                    pixels[at + c] = (byte)value;
                }
            }
        }

        return pixels;
    }

    /// <summary>
    /// A repeatable normal map of smoothly varying unit normals, none tilted further than about 60 degrees: past that
    /// Z is so sensitive to X and Y that a rounding step in either moves it by several.
    /// </summary>
    internal static byte[] NormalPattern(int width, int height) => Filled(width, height, (x, y) =>
    {
        float nx = 0.6f * MathF.Sin((x * 0.7f) + (y * 0.3f)), ny = 0.6f * MathF.Cos((x * 0.4f) - (y * 0.9f));
        float nz = MathF.Sqrt(1f - (nx * nx) - (ny * ny));
        return [Encode(nx), Encode(ny), Encode(nz), 255];

        static byte Encode(float value) => (byte)MathF.Round(((value * 0.5f) + 0.5f) * 255f);
    });

    internal static void AssertClose(byte[] expected, byte[] actual, int tolerance, string what)
    {
        Assert.Equal(expected.Length, actual.Length);
        int worst = 0, at = -1;
        for (int i = 0; i < expected.Length; i++)
        {
            int difference = Math.Abs(expected[i] - actual[i]);
            if (difference > worst)
                (worst, at) = (difference, i);
        }

        Assert.True(worst <= tolerance, $"{what}: byte {at} differs by {worst} ({expected[Math.Max(at, 0)]} against {actual[Math.Max(at, 0)]}).");
    }
}
