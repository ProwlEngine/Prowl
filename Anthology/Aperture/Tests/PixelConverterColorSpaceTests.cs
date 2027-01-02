// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Aperture.Tests;

/// <summary>Checks the colour-space-aware <see cref="PixelConverter.ConvertRow(ReadOnlySpan{byte}, PixelFormat, ColorSpace, Span{byte}, PixelFormat, ColorSpace, int)"/>.</summary>
public class PixelConverterColorSpaceTests
{
    [Theory]
    [InlineData(PixelFormat.L8)]
    [InlineData(PixelFormat.La8)]
    [InlineData(PixelFormat.L16)]
    [InlineData(PixelFormat.LF32)]
    public void ColourToGrey_StoresLuminance(PixelFormat format)
    {
        // 0.2126 * 10 + 0.7152 * 200 + 0.0722 * 90 = 151.7
        byte[] grey = new byte[format.BytesPerPixel()];
        PixelConverter.ConvertRow([10, 200, 90, 77], PixelFormat.Rgba8, grey, format, 1);

        byte[] result = new byte[4];
        PixelConverter.ConvertRow(grey, format, result, PixelFormat.Rgba8, 1);

        Assert.Equal([152, 152, 152, format.HasAlpha() ? (byte)77 : (byte)255], result);
    }

    [Fact]
    public void ColourToGrey_LeavesGreyExactlyAsItWas()
    {
        ushort[] greys = [.. Enumerable.Range(0, 65536).Select(value => (ushort)value)];
        ushort[] colour = [.. greys.SelectMany(value => new[] { value, value, value })];

        ushort[] result = new ushort[greys.Length];
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(colour.AsSpan()), PixelFormat.Rgb16,
                                  MemoryMarshal.AsBytes(result.AsSpan()), PixelFormat.L16, greys.Length);

        Assert.Equal(greys, result);
    }

    [Theory]
    [InlineData(ColorSpace.Srgb, ColorSpace.LinearSrgb, 0.7152f)]
    [InlineData(ColorSpace.LinearSrgb, ColorSpace.Srgb, 0.8627f)]
    public void ColourToGrey_TakesLuminanceInLinearLight(ColorSpace from, ColorSpace to, float expected)
    {
        float[] green = [0, 1, 0];
        float[] grey = new float[1];
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(green.AsSpan()), PixelFormat.RgbF32, from,
                                  MemoryMarshal.AsBytes(grey.AsSpan()), PixelFormat.LF32, to, 1);

        Assert.Equal(expected, grey[0], 0.001f);
    }

    private static double ReferenceToLinear(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    [Fact]
    public void SrgbBytesToLinearFloat_DecodesTheCurveAndKeepsAlpha()
    {
        byte[] source = new byte[256 * 4];
        for (int i = 0; i < 256; i++)
        {
            source[(i * 4) + 0] = (byte)i;
            source[(i * 4) + 1] = (byte)i;
            source[(i * 4) + 2] = (byte)i;
            source[(i * 4) + 3] = (byte)i;
        }

        float[] destination = new float[256 * 4];
        PixelConverter.ConvertRow(source, PixelFormat.Rgba8, ColorSpace.Srgb,
                                  MemoryMarshal.AsBytes(destination.AsSpan()), PixelFormat.RgbaF32,
                                  ColorSpace.LinearSrgb, 256);

        for (int i = 0; i < 256; i++)
        {
            float expected = (float)ReferenceToLinear(i / 255.0);
            Assert.Equal(expected, destination[(i * 4) + 0], 6);
            Assert.Equal(expected, destination[(i * 4) + 2], 6);
            Assert.Equal(i / 255f, destination[(i * 4) + 3], 6);
        }
    }

    [Fact]
    public void LinearFloatToSrgbBytes_MatchesTheReferenceRounding()
    {
        const int Count = 20000;
        float[] source = new float[Count * 4];
        for (int i = 0; i < Count; i++)
        {
            // Dense near black, where the curve is steepest, and a little past both ends.
            float t = (i / (float)(Count - 1) * 1.1f) - 0.05f;
            float value = t * t * MathF.Sign(t);
            source[(i * 4) + 0] = value;
            source[(i * 4) + 1] = t;
            source[(i * 4) + 2] = value;
            source[(i * 4) + 3] = 0.5f;
        }

        byte[] destination = new byte[Count * 4];
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(source.AsSpan()), PixelFormat.RgbaF32, ColorSpace.LinearSrgb,
                                  destination, PixelFormat.Rgba8, ColorSpace.Srgb, Count);

        for (int i = 0; i < Count; i++)
        {
            Assert.Equal(PixelMeaningTests.ReferenceSrgbByte(source[(i * 4) + 0]), destination[(i * 4) + 0]);
            Assert.Equal(PixelMeaningTests.ReferenceSrgbByte(source[(i * 4) + 1]), destination[(i * 4) + 1]);
            Assert.Equal(128, destination[(i * 4) + 3]);
        }
    }

    [Fact]
    public void SrgbBytes_RoundTripThroughLinearFloat()
    {
        byte[] source = new byte[256 * 3];
        for (int i = 0; i < source.Length; i++)
            source[i] = (byte)(i / 3);

        float[] linear = new float[256 * 3];
        byte[] back = new byte[256 * 3];
        PixelConverter.ConvertRow(source, PixelFormat.Rgb8, ColorSpace.Srgb,
                                  MemoryMarshal.AsBytes(linear.AsSpan()), PixelFormat.RgbF32, ColorSpace.LinearSrgb, 256);
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(linear.AsSpan()), PixelFormat.RgbF32, ColorSpace.LinearSrgb,
                                  back, PixelFormat.Rgb8, ColorSpace.Srgb, 256);

        Assert.Equal(source, back);
    }

    [Fact]
    public void SameFormat_DifferentColourSpace_StillAppliesTheCurve()
    {
        byte[] source = [128, 128, 128, 77];
        byte[] destination = new byte[4];
        PixelConverter.ConvertRow(source, PixelFormat.Rgba8, ColorSpace.Srgb,
                                  destination, PixelFormat.Rgba8, ColorSpace.LinearSrgb, 1);

        byte expected = (byte)Math.Round(ReferenceToLinear(128 / 255.0) * 255);
        Assert.Equal([expected, expected, expected, 77], destination);
    }

    [Fact]
    public void LinearToSrgbFloat_KeepsValuesAboveOne()
    {
        float[] source = [2f, 0.5f, -0.25f];
        float[] destination = new float[3];
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(source.AsSpan()), PixelFormat.RgbF32, ColorSpace.LinearSrgb,
                                  MemoryMarshal.AsBytes(destination.AsSpan()), PixelFormat.RgbF32, ColorSpace.Srgb, 1);

        Assert.True(destination[0] > 1f);
        Assert.Equal(0.7353569f, destination[1], 5);
        Assert.True(destination[2] < 0f);
    }

    [Theory]
    [InlineData(ColorSpace.Unspecified, ColorSpace.LinearSrgb)]
    [InlineData(ColorSpace.Srgb, ColorSpace.Unspecified)]
    [InlineData(ColorSpace.Srgb, ColorSpace.Srgb)]
    public void UnspecifiedOrEqualColourSpaces_CarryValuesAcross(ColorSpace from, ColorSpace to)
    {
        byte[] source = [10, 128, 250];
        byte[] plain = new byte[8];
        byte[] spaced = new byte[8];

        PixelConverter.ConvertRow(source, PixelFormat.Rgb8, plain, PixelFormat.Rgba16, 1);
        PixelConverter.ConvertRow(source, PixelFormat.Rgb8, from, spaced, PixelFormat.Rgba16, to, 1);

        Assert.Equal(plain, spaced);
    }

    [Fact]
    public void Greyscale_ExpandsWithTheCurve()
    {
        byte[] source = [128, 200];
        float[] destination = new float[4];
        PixelConverter.ConvertRow(source, PixelFormat.La8, ColorSpace.Srgb,
                                  MemoryMarshal.AsBytes(destination.AsSpan()), PixelFormat.RgbaF32, ColorSpace.LinearSrgb, 1);

        float expected = (float)ReferenceToLinear(128 / 255.0);
        Assert.Equal(expected, destination[0], 6);
        Assert.Equal(expected, destination[1], 6);
        Assert.Equal(expected, destination[2], 6);
        Assert.Equal(200 / 255f, destination[3], 6);
    }

    [Fact]
    public void ConcurrentConversions_AgreeWithASerialOne()
    {
        const int Width = 4096;
        float[] source = new float[Width * 4];
        for (int i = 0; i < source.Length; i++)
            source[i] = (i % 997) / 996f;

        byte[] expected = new byte[Width * 4];
        PixelConverter.ConvertRow(MemoryMarshal.AsBytes(source.AsSpan()), PixelFormat.RgbaF32, ColorSpace.LinearSrgb,
                                  expected, PixelFormat.Rgba8, ColorSpace.Srgb, Width);

        Parallel.For(0, 64, _ =>
        {
            byte[] actual = new byte[Width * 4];
            PixelConverter.ConvertRow(MemoryMarshal.AsBytes(source.AsSpan()), PixelFormat.RgbaF32, ColorSpace.LinearSrgb,
                                      actual, PixelFormat.Rgba8, ColorSpace.Srgb, Width);
            Assert.Equal(expected, actual);
        });
    }

    [Fact]
    public void FloatToHalf_KeepsFiniteValuesFinite()
    {
        float[] source = [1e6f, -1e6f, 2.5f, float.PositiveInfinity];
        byte[] result = new byte[8];

        PixelConverter.ConvertRow(MemoryMarshal.AsBytes<float>(source), PixelFormat.RgbaF32, result, PixelFormat.RgbaF16, 1);

        Assert.Equal([Half.MaxValue, Half.MinValue, (Half)2.5f, Half.PositiveInfinity], MemoryMarshal.Cast<byte, Half>(result).ToArray());
    }
}
