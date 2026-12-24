// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Aperture;
using Prowl.Aperture.Processing;
using Prowl.Editor.Thumbnails;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Thumbnails made from a rect of a texture's pixels, as sprites and embedded textures get.</summary>
public class ThumbnailGeneratorTests
{
    private static int Size => ThumbnailGenerator.ThumbnailSize;

    /// <summary>RGBA8 pixels from a function of x and y, y counting up from the bottom row, which is stored first.</summary>
    private static byte[] Pixels(int width, int height, Func<int, int, byte[]> color)
    {
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                color(x, y).CopyTo(pixels, ((y * width) + x) * 4);
        return pixels;
    }

    private static byte[] At(Image image, int x, int y) => image.RootFrame.GetRow(y).Slice(x * 4, 4).ToArray();

    [Fact]
    public void GenerateForPixels_CropsTheRectAndPutsItsTopRowFirst()
    {
        // The 2x2 rect at (1, 2) is red below and green above, right up against the top right corner. The rest is blue.
        byte[] pixels = Pixels(3, 4, (x, y) => x < 1 || y < 2 ? [0, 0, 255, 255] : y == 2 ? [255, 0, 0, 255] : [0, 255, 0, 255]);

        using Image thumbnail = ThumbnailGenerator.GenerateForPixels(pixels, 3, 4, 1, 2, 2, 2);

        Assert.Equal((Size, Size), (thumbnail.Width, thumbnail.Height));
        for (int x = 0; x < Size; x++)
        {
            Assert.Equal([0, 255, 0, 255], At(thumbnail, x, 0));
            Assert.Equal([0, 255, 0, 255], At(thumbnail, x, (Size / 2) - 1));
            Assert.Equal([255, 0, 0, 255], At(thumbnail, x, Size / 2));
            Assert.Equal([255, 0, 0, 255], At(thumbnail, x, Size - 1));
        }
    }

    [Fact]
    public void GenerateForPixels_AveragesEveryPixelWhenShrinking()
    {
        // One column in four is white, which picking single pixels would drop or turn solid.
        int side = Size * 4;
        byte[] pixels = Pixels(side, side, (x, _) => x % 4 == 0 ? [255, 255, 255, 255] : [0, 0, 0, 255]);

        using Image thumbnail = ThumbnailGenerator.GenerateForPixels(pixels, side, side, 0, 0, side, side);

        // A quarter of the light is 137 on the sRGB curve.
        for (int x = 0; x < Size; x++)
            Assert.InRange(At(thumbnail, x, Size / 2)[0], 136, 138);
    }

    [Fact]
    public void GenerateForPixels_CentresAndPremultiplies()
    {
        byte[] pixels = Pixels(4, 2, (_, _) => [200, 100, 50, 128]);

        using Image thumbnail = ThumbnailGenerator.GenerateForPixels(pixels, 4, 2, 0, 0, 4, 2);

        Assert.Equal([0, 0, 0, 0], At(thumbnail, Size / 2, 0));
        Assert.Equal([0, 0, 0, 0], At(thumbnail, Size / 2, Size - 1));
        Assert.Equal([100, 50, 25, 128], At(thumbnail, Size / 2, Size / 2));
    }

    [Fact]
    public void FitToSquare_ClipsTranslucentHighlightsToTheirAlpha()
    {
        // Light four times what a display shows, at two fifths alpha.
        float[] texel = [4f, 4f, 4f, 0.4f];
        float[] pixels = [.. texel, .. texel, .. texel, .. texel];
        using Image source = Image.FromPixels(System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(pixels), 2, 2,
            PixelFormat.RgbaF32, colorSpace: ColorSpace.LinearSrgb, alpha: AlphaMode.Straight);

        using Image thumbnail = ThumbnailGenerator.FitToSquare(source.RootFrame, new CropOperation());

        Assert.Equal([102, 102, 102, 102], At(thumbnail, Size / 2, Size / 2));
    }

    [Fact]
    public void GenerateForPixels_ClampsARectOutsideThePixels()
    {
        byte[] pixels = Pixels(4, 4, (_, _) => [10, 20, 30, 255]);

        using Image thumbnail = ThumbnailGenerator.GenerateForPixels(pixels, 4, 4, 2, 2, 50, 50);

        Assert.Equal([10, 20, 30, 255], At(thumbnail, 0, 0));
        Assert.Equal([10, 20, 30, 255], At(thumbnail, Size - 1, Size - 1));
    }

    [Fact]
    public void GenerateForPixels_PremultipliesTheStoredValues()
    {
        byte[] pixels = Pixels(4, 4, (_, _) => [255, 255, 255, 128]);

        using Image thumbnail = ThumbnailGenerator.GenerateForPixels(pixels, 4, 4, 0, 0, 4, 4);

        // Half of 255, as the UI blends sRGB values, rather than the 188 half the light is stored as.
        Assert.Equal([128, 128, 128, 128], At(thumbnail, Size / 2, Size / 2));
    }
}
