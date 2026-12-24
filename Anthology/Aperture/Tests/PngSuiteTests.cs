// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>
/// Runs the PNG decoder over Willem van Schaik's PngSuite. Files whose names start with 'x' are
/// deliberately corrupt; every other file is a valid PNG.
/// </summary>
public class PngSuiteTests
{
    /// <summary>Every valid image in the suite.</summary>
    public static TheoryData<string> ValidFiles => [.. TestFiles.PngSuiteNames().Where(n => !n.StartsWith('x'))];

    /// <summary>Every deliberately corrupt image in the suite.</summary>
    public static TheoryData<string> CorruptFiles => [.. TestFiles.PngSuiteNames().Where(n => n.StartsWith('x'))];

    /// <summary>Every basic non-interlaced image that has an interlaced twin.</summary>
    public static TheoryData<string> InterlacedPairs =>
    [
        .. TestFiles.PngSuiteNames()
            .Where(n => n.StartsWith("basn", StringComparison.Ordinal))
            .Where(n => File.Exists(TestFiles.PngSuite("basi" + n[4..]))),
    ];

    [Theory]
    [MemberData(nameof(ValidFiles))]
    public void ValidFile_Decodes(string file)
    {
        string path = TestFiles.PngSuite(file);
        ImageInfo info = Image.Identify(path);

        Assert.True(Image.TryLoad(path, null, out Image? image, out ApertureError error), $"{file}: {error}");
        using (image)
        {
            Assert.Equal(info.Width, image!.Width);
            Assert.Equal(info.Height, image.Height);
            Assert.Equal(info.PreferredPixelFormat, image.PixelFormat);
            Assert.Equal(info.ColorSpace == ColorSpace.Unspecified ? ColorSpace.Srgb : info.ColorSpace, image.ColorSpace);
            Assert.Equal(AlphaMode.Straight, image.Alpha);
        }
    }

    [Theory]
    [MemberData(nameof(CorruptFiles))]
    public void CorruptFile_IsRefused(string file)
    {
        Assert.False(Image.TryLoad(TestFiles.PngSuite(file), null, out Image? image, out _));
        Assert.Null(image);
    }

    [Theory]
    [InlineData(29)]    // the header chunk's checksum
    [InlineData(-4)]    // the end chunk's checksum
    public void WrongChecksum_IsRefusedUnlessValidationIsOff(int offset)
    {
        byte[] data = File.ReadAllBytes(TestFiles.PngSuite("basn2c08.png"));
        using Image expected = Image.Load(data);
        data[offset < 0 ? data.Length + offset : offset] ^= 0xFF;

        Assert.False(Image.TryLoad(data, null, out Image? refused, out ApertureError error));
        Assert.Null(refused);
        Assert.Equal(ApertureError.ChecksumMismatch, error);

        using Image actual = Image.Load(data, new DecodeOptions { ValidateChecksums = false });
        Assert.True(expected.Pixels.SequenceEqual(actual.Pixels));
    }

    [Fact]
    public void Identify_WrongHeaderChecksum_IsRefused()
    {
        byte[] data = File.ReadAllBytes(TestFiles.PngSuite("basn2c08.png"));
        data[29] ^= 0xFF;

        Assert.False(Image.TryIdentify(data, out _, out ApertureError error));
        Assert.Equal(ApertureError.ChecksumMismatch, error);
    }

    [Theory]
    [MemberData(nameof(InterlacedPairs))]
    public void InterlacedFile_MatchesItsNonInterlacedTwin(string file)
    {
        using Image plain = Image.Load(TestFiles.PngSuite(file));
        using Image interlaced = Image.Load(TestFiles.PngSuite("basi" + file[4..]));

        Assert.Equal(plain.PixelFormat, interlaced.PixelFormat);
        Assert.True(plain.Pixels.SequenceEqual(interlaced.Pixels));
    }

    [Theory]
    [InlineData("g03", ColorSpace.Unspecified)]   // gAMA 0.35
    [InlineData("g04", ColorSpace.Srgb)]          // gAMA 0.45, the usual sRGB approximation
    [InlineData("g05", ColorSpace.Unspecified)]   // gAMA 0.55
    [InlineData("g07", ColorSpace.Unspecified)]   // gAMA 0.70
    [InlineData("g10", ColorSpace.LinearSrgb)]    // gAMA 1.00
    [InlineData("g25", ColorSpace.Unspecified)]   // gAMA 2.50
    public void GammaFiles_ReportTheirColourSpace(string prefix, ColorSpace expected)
    {
        foreach (string variant in new[] { "n0g16", "n2c08", "n3p04" })
        {
            string file = prefix + variant + ".png";
            Assert.Equal(expected, Image.Identify(TestFiles.PngSuite(file)).ColorSpace);

            using Image image = Image.Load(TestFiles.PngSuite(file), new DecodeOptions { FallbackColorSpace = ColorSpace.Unspecified });
            Assert.Equal(expected, image.RootFrame.ColorSpace);
        }
    }
}
