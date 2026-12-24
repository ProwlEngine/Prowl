// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>
/// Runs the JPEG decoder over the Independent JPEG Group's libjpeg test images. libjpeg's own
/// self-test decodes testorig.jpg and testprog.jpg and requires the result to match testimg.ppm
/// exactly; testimg.jpg and testimgp.jpg are what its encoder makes of testimg.ppm, as a baseline
/// and a progressive file.
/// </summary>
public class JpegDecoderTests
{
    private const int Width = 227;
    private const int Height = 149;

    [Theory]
    [InlineData("testorig.jpg", "Baseline")]
    [InlineData("testimg.jpg", "Baseline")]
    [InlineData("testprog.jpg", "Progressive")]
    [InlineData("testimgp.jpg", "Progressive")]
    public void Identify_ReportsTheHeader(string file, string compression)
    {
        ImageInfo info = Image.Identify(TestFiles.Ijg(file));

        Assert.Equal(ImageFormat.Jpeg, info.Format);
        Assert.Equal(Width, info.Width);
        Assert.Equal(Height, info.Height);
        Assert.Equal(3, info.Channels);
        Assert.Equal(8, info.BitsPerChannel);
        Assert.False(info.HasAlpha);
        Assert.Equal(ColorModel.YCbCr, info.ColorModel);
        Assert.Equal(ColorSpace.Srgb, info.ColorSpace);
        Assert.Contains(compression, info.Compression);
    }

    [Theory]
    [InlineData("testorig.jpg")]
    [InlineData("testimg.jpg")]
    [InlineData("testprog.jpg")]
    [InlineData("testimgp.jpg")]
    public void Load_ProducesSrgbRgb(string file)
    {
        using Image image = Image.Load(TestFiles.Ijg(file));

        Assert.Equal(Width, image.Width);
        Assert.Equal(Height, image.Height);
        Assert.Equal(PixelFormat.Rgb8, image.PixelFormat);
        Assert.Equal(ColorSpace.Srgb, image.ColorSpace);
        Assert.Equal(ColorSpace.Srgb, image.RootFrame.ColorSpace);
        Assert.Equal(RowOrder.TopFirst, image.RowOrder);
    }

    [Theory]
    [InlineData("testorig.jpg")]
    [InlineData("testprog.jpg")]
    public void Load_IsCloseToLibjpeg(string file)
    {
        using Image reference = Image.Load(TestFiles.Ijg("testimg.ppm"));
        using Image image = Image.Load(TestFiles.Ijg(file), new DecodeOptions { TargetPixelFormat = PixelFormat.Rgb8 });

        (int max, double mean) = Difference(reference.Pixels, image.Pixels);
        Assert.True(max <= MaxDifference && mean <= MaxMeanDifference,
                    $"{file}: largest difference {max}, mean {mean:F4}");
    }

    /// <summary>
    /// testprog.jpg holds exactly the coefficients of testorig.jpg, sent progressively, so the two
    /// must decode to identical pixels. The same holds for testimgp.jpg and testimg.jpg.
    /// </summary>
    [Theory]
    [InlineData("testorig.jpg", "testprog.jpg")]
    [InlineData("testimg.jpg", "testimgp.jpg")]
    public void ProgressiveFile_MatchesItsBaselineTwin(string baseline, string progressive)
    {
        using Image a = Image.Load(TestFiles.Ijg(baseline));
        using Image b = Image.Load(TestFiles.Ijg(progressive));

        Assert.True(a.Pixels.SequenceEqual(b.Pixels));
    }

    [Fact]
    public void Load_BottomFirst_ReversesTheRows()
    {
        using Image top = Image.Load(TestFiles.Ijg("testorig.jpg"));
        using Image bottom = Image.Load(TestFiles.Ijg("testorig.jpg"), new DecodeOptions { RowOrder = RowOrder.BottomFirst });

        Assert.Equal(RowOrder.BottomFirst, bottom.RootFrame.RowOrder);
        for (int y = 0; y < Height; y++)
            Assert.True(top.RootFrame.GetRow(y).SequenceEqual(bottom.RootFrame.GetRow(Height - 1 - y)));
    }

    [Theory]
    [InlineData(ExifOrientation.TopLeft)]
    [InlineData(ExifOrientation.TopRight)]
    [InlineData(ExifOrientation.BottomRight)]
    [InlineData(ExifOrientation.BottomLeft)]
    [InlineData(ExifOrientation.LeftTop)]
    [InlineData(ExifOrientation.RightTop)]
    [InlineData(ExifOrientation.RightBottom)]
    [InlineData(ExifOrientation.LeftBottom)]
    public void Load_BottomFirst_ReversesTheRowsOfTheTurnedPicture(ExifOrientation orientation)
    {
        byte[] data = WithOrientation(File.ReadAllBytes(TestFiles.Ijg("testorig.jpg")), orientation);
        using Image top = Image.Load(data, new DecodeOptions { ApplyExifOrientation = true });
        using Image bottom = Image.Load(data, new DecodeOptions { ApplyExifOrientation = true, RowOrder = RowOrder.BottomFirst });

        bool swapsAxes = orientation >= ExifOrientation.LeftTop;
        Assert.Equal(orientation, top.Info.Orientation);
        Assert.Equal(swapsAxes ? Height : Width, top.Width);
        Assert.Equal(top.Width, bottom.Width);
        Assert.Equal(top.Height, bottom.Height);
        Assert.Equal(RowOrder.BottomFirst, bottom.RootFrame.RowOrder);

        for (int y = 0; y < top.Height; y++)
            Assert.True(top.RootFrame.GetRow(y).SequenceEqual(bottom.RootFrame.GetRow(top.Height - 1 - y)));
    }

    /// <summary>Adds an Exif block holding nothing but an orientation, straight after the start marker.</summary>
    private static byte[] WithOrientation(byte[] jpeg, ExifOrientation orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0, 34,                              // APP1 and its length
            .. "Exif\0\0"u8,
            .. "II"u8, 42, 0, 8, 0, 0, 0,                   // little endian TIFF, directory at 8
            1, 0,                                           // one entry
            0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0,
            0, 0, 0, 0,                                     // no further directory
        ];

        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    [Theory]
    [InlineData("testorig.jpg")]
    [InlineData("testprog.jpg")]
    public void Load_Truncated_FailsUnlessAllowed(string file)
    {
        byte[] data = File.ReadAllBytes(TestFiles.Ijg(file));
        byte[] truncated = data[..(data.Length / 2)];

        Assert.False(Image.TryLoad(truncated, null, out Image? refused, out ApertureError error));
        Assert.Null(refused);
        Assert.Equal(ApertureError.UnexpectedEndOfData, error);

        Assert.True(Image.TryLoad(truncated, new DecodeOptions { AllowTruncated = true }, out Image? partial, out _));
        using (partial)
        {
            Assert.Equal(Width, partial!.Width);
            Assert.Equal(Height, partial.Height);
        }
    }

    [Fact]
    public void Load_TruncatedBaseline_KeepsTheRowsThatArrived()
    {
        byte[] data = File.ReadAllBytes(TestFiles.Ijg("testorig.jpg"));
        using Image full = Image.Load(data);
        using Image partial = Image.Load(data[..(data.Length / 2)], new DecodeOptions { AllowTruncated = true });

        // A baseline file arrives top down, so the first row of blocks is complete in both.
        for (int y = 0; y < 8; y++)
            Assert.True(full.RootFrame.GetRow(y).SequenceEqual(partial.RootFrame.GetRow(y)));
        Assert.False(full.RootFrame.GetRow(Height - 1).SequenceEqual(partial.RootFrame.GetRow(Height - 1)));
    }

    [Theory]
    [InlineData("testorig.jpg")]
    [InlineData("testprog.jpg")]
    public void Load_WithoutEndMarker_StillDecodes(string file)
    {
        // Some writers leave off the final EOI marker. Every scan is complete, so nothing is missing.
        byte[] data = File.ReadAllBytes(TestFiles.Ijg(file));
        Assert.Equal([0xFF, 0xD9], data[^2..]);

        using Image full = Image.Load(data);
        using Image clipped = Image.Load(data[..^2]);
        Assert.True(full.Pixels.SequenceEqual(clipped.Pixels));
    }

    // The two decoders enlarge subsampled chroma differently (libjpeg 9 by default with a scaled
    // IDCT, Aperture with a triangle filter), which shows most along sharp colour edges. Measured: largest 28,
    // mean 0.744. The limits leave a little room without letting a real fault through.
    private const int MaxDifference = 32;
    private const double MaxMeanDifference = 1.0;

    /// <summary>The largest and the mean absolute difference between two equally sized buffers.</summary>
    private static (int Max, double Mean) Difference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        Assert.Equal(a.Length, b.Length);
        int max = 0;
        long total = 0;
        for (int i = 0; i < a.Length; i++)
        {
            int d = Math.Abs(a[i] - b[i]);
            max = Math.Max(max, d);
            total += d;
        }
        return (max, (double)total / a.Length);
    }
}
