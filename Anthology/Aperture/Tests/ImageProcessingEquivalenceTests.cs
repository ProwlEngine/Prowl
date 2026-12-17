// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Aperture.Processing;

using static Prowl.Aperture.Tests.ImageProcessingTests;

namespace Prowl.Aperture.Tests;

/// <summary>
/// Checks the processing pipeline against the eight-bit functions it replaces, kept in
/// <see cref="LegacyTextureProcessing"/>, to within one step a channel. Where the old function worked on stored values
/// and the new one works on light, the comparison uses linear images, whose stored values are light.
/// </summary>
public class ImageProcessingEquivalenceTests
{
    private const int Width = 37, Height = 23;

    [Theory]
    [InlineData(ColorSpace.Srgb)]
    [InlineData(ColorSpace.LinearSrgb)]
    public void FitMaxSize_MatchesTheOldFunction(ColorSpace colorSpace)
    {
        // The old function halved repeatedly, which agrees with one resample only where every halving is exact, and
        // ignored alpha, which agrees only where the image is opaque.
        byte[] pixels = Pattern(64, 32, seed: 10);
        for (int i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;

        int width = 64, height = 32;
        byte[] expected = LegacyTextureProcessing.FitMaxSize((byte[])pixels.Clone(), ref width, ref height, 8, colorSpace == ColorSpace.Srgb);

        byte[] actual = Run(pixels, 64, 32, colorSpace, new FitMaxSizeOperation(8));

        AssertClose(expected, actual, 1, "fitted");
    }

    [Theory]
    [InlineData(ColorSpace.Srgb, 16, 9)]
    [InlineData(ColorSpace.Srgb, 50, 40)]
    [InlineData(ColorSpace.LinearSrgb, 16, 9)]
    [InlineData(ColorSpace.LinearSrgb, 50, 40)]
    public void Resize_MatchesTheOldFunction(ColorSpace colorSpace, int targetWidth, int targetHeight)
    {
        byte[] pixels = Pattern(Width, Height, seed: 11);
        byte[] expected = LegacyTextureProcessing.Resize(pixels, Width, Height, targetWidth, targetHeight, colorSpace == ColorSpace.Srgb);

        byte[] actual = Run(pixels, Width, Height, colorSpace, new ResizeOperation(targetWidth, targetHeight));

        // Where alpha rounds to zero the old function wrote black and the new one keeps the colour, unseen either way.
        ClearInvisible(expected, actual);
        AssertClose(expected, actual, 1, "resized");
    }

    [Fact]
    public void BoxResize_MatchesImageResize()
    {
        byte[] pixels = Filled(Width, Height, (x, y) => [(byte)(x * 7), (byte)(y * 11), (byte)((x * y) % 256), 255]);
        using Image image = Image.FromPixels(pixels, Width, Height, PixelFormat.Rgba8);
        using Image expected = Utilities.ImageResize.Resize(image, 10, 6);

        byte[] actual = Run(pixels, Width, Height, ColorSpace.LinearSrgb, new ResizeOperation(10, 6, ResizeFilter.Box));

        AssertClose(expected.RootFrame.Pixels.ToArray(), actual, 1, "resized");
    }

    [Theory]
    [InlineData(ColorSpace.Srgb, null)]
    [InlineData(ColorSpace.LinearSrgb, null)]
    [InlineData(ColorSpace.Srgb, 0.5f)]
    public void MipChain_MatchesTheOldFunction(ColorSpace colorSpace, float? cutoff)
    {
        byte[] pixels = Pattern(Width, Height, seed: 12);
        List<byte[]> expected = LegacyTextureProcessing.BuildMipChain((byte[])pixels.Clone(), Width, Height,
            new LegacyMipChainOptions(colorSpace == ColorSpace.Srgb, CoverageCutoff: cutoff));

        foreach (bool fast in new[] { true, false })
        {
            List<byte[]> actual = Mips(pixels, Width, Height, colorSpace, new BuildMipChainOperation(CoverageCutoff: cutoff), fast);

            // Keeping coverage searches for an alpha scale, which the old function found from rounded alpha and the
            // float path finds from exact alpha, so the two scales can differ slightly.
            int tolerance = cutoff is null || fast ? 1 : 2;
            Assert.Equal(expected.Count, actual.Count);
            for (int level = 0; level < expected.Count; level++)
                AssertClose(expected[level], actual[level], tolerance, $"fast {fast}, level {level}");
        }
    }

    [Fact]
    public void NormalMapMipChain_MatchesTheOldFunctions()
    {
        byte[] pixels = NormalPattern(Width, Height);
        byte[] level0 = (byte[])pixels.Clone();
        LegacyTextureProcessing.Renormalize(level0);
        List<byte[]> expected = LegacyTextureProcessing.BuildMipChain(level0, Width, Height, new LegacyMipChainOptions(false, NormalMap: true));

        foreach (bool fast in new[] { true, false })
        {
            List<byte[]> actual = Mips(pixels, Width, Height, ColorSpace.LinearSrgb, new BuildMipChainOperation(), fast, normals: true);

            Assert.Equal(expected.Count, actual.Count);
            for (int level = 0; level < expected.Count; level++)
                AssertClose(expected[level], actual[level], 1, $"fast {fast}, level {level}");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NormalsFromHeight_MatchesTheOldFunction(bool smooth)
    {
        byte[] pixels = Pattern(Width, Height, seed: 14);
        byte[] expected = (byte[])pixels.Clone();
        LegacyTextureProcessing.NormalsFromHeight(expected, Width, Height, 0.5f, smooth);

        // The old function scaled bumpiness by 16 and read rows bottom first, as Run does here.
        byte[] actual = Run(pixels, Width, Height, ColorSpace.LinearSrgb, new ComputeNormalsFromHeightOperation(0.5f * 16, smooth));

        AssertClose(expected, actual, 1, "normals");
    }

    [Fact]
    public void Renormalize_MatchesTheOldFunction()
    {
        byte[] pixels = Pattern(Width, Height, seed: 15);
        byte[] expected = (byte[])pixels.Clone();
        LegacyTextureProcessing.Renormalize(expected);

        byte[] actual = Run(pixels, Width, Height, ColorSpace.LinearSrgb, new RenormalizeOperation());

        AssertClose(expected, actual, 1, "normals");
    }

    [Fact]
    public void ChannelMixes_MatchTheOldFunctions()
    {
        byte[] pixels = Pattern(Width, Height, seed: 16);

        Compare(LegacyTextureProcessing.ClearAlpha, ChannelMatrix.OpaqueAlpha);
        Compare(LegacyTextureProcessing.FlipGreen, ChannelMatrix.InvertGreen);
        Compare(LegacyTextureProcessing.AlphaFromGrayscale, ChannelMatrix.AlphaFromLuminance);
        Compare(p => LegacyTextureProcessing.ToSingleChannel(p, fromAlpha: false), ChannelMatrix.RedFrom(0));
        Compare(p => LegacyTextureProcessing.ToSingleChannel(p, fromAlpha: true), ChannelMatrix.RedFrom(3));

        void Compare(Action<byte[]> old, ChannelMatrix matrix)
        {
            byte[] expected = (byte[])pixels.Clone();
            old(expected);
            AssertClose(expected, Run(pixels, Width, Height, ColorSpace.LinearSrgb, new MixChannelsOperation(matrix)), 1, matrix.ToString());
        }
    }

    [Fact]
    public void DilateTransparent_MatchesTheOldFunction()
    {
        // A visible island in the middle, so the fill takes several passes.
        byte[] pixels = Pattern(Width, Height, seed: 17);
        for (int i = 0; i < Width * Height; i++)
        {
            int x = i % Width, y = i / Width;
            pixels[(i * 4) + 3] = (byte)(Math.Abs(x - 18) < 4 && Math.Abs(y - 11) < 3 ? 255 : 0);
        }

        byte[] expected = (byte[])pixels.Clone();
        LegacyTextureProcessing.DilateTransparent(expected, Width, Height);

        byte[] actual = Run(pixels, Width, Height, ColorSpace.LinearSrgb, new DilateTransparentOperation());

        // The old function rounded down at every pass, which adds up over many passes, so the new colour is never
        // darker and only a few steps lighter. Alpha is untouched by both.
        for (int i = 0; i < expected.Length; i++)
        {
            int difference = actual[i] - expected[i];
            Assert.InRange(difference, 0, i % 4 == 3 ? 0 : 8);
        }
    }

    /// <summary>Zeroes the colour of every pixel that is transparent in either image.</summary>
    private static void ClearInvisible(byte[] expected, byte[] actual)
    {
        for (int i = 0; i < expected.Length; i += 4)
        {
            if (expected[i + 3] != 0 && actual[i + 3] != 0)
                continue;

            expected.AsSpan(i, 3).Clear();
            actual.AsSpan(i, 3).Clear();
        }
    }
}
