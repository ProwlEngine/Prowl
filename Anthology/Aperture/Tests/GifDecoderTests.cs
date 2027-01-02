// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Aperture.Processing;

namespace Prowl.Aperture.Tests;

/// <summary>Tests for decoding animated GIFs.</summary>
public sealed class GifDecoderTests
{
    /// <summary>A 1x1 GIF with two frames.</summary>
    private static readonly byte[] s_animated = Convert.FromHexString(
        "47494638396101000100800000FFFFFF000000" +
        "21F90400000000002C0000000001000100000202440100" +
        "21F90400000000002C0000000001000100000202440100" +
        "3B");

    [Fact]
    public void IsAnimated_IsFalseWhenOnlyTheFirstFrameIsDecoded()
    {
        using Image image = Image.Load(s_animated);

        Assert.Single(image.Frames);
        Assert.False(image.IsAnimated);
        Assert.True(image.Info.IsAnimated);

        using Image processed = ImageProcessor.Run(image, new OutputSpecification());
        Assert.Equal(1, processed.Width);
    }

    [Fact]
    public void IsAnimated_IsTrueWhenEveryFrameIsDecoded()
    {
        using Image image = Image.Load(s_animated, new DecodeOptions { DecodeAllFrames = true });

        Assert.Equal(2, image.Frames.Count);
        Assert.True(image.IsAnimated);
        Assert.Throws<NotSupportedException>(() => ImageProcessor.Run(image, new OutputSpecification()));
    }

    [Fact]
    public void Load_ConvertsColourToGreyscale()
    {
        byte[] file = [.. s_animated];
        new byte[] { 10, 200, 90, 10, 200, 90 }.CopyTo(file, 13); // the palette
        using Image image = Image.Load(file, new DecodeOptions { TargetPixelFormat = PixelFormat.La8 });

        Assert.Equal([152, 255], image.Pixels.ToArray());
    }
}
