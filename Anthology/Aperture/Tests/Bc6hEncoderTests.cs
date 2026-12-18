// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Tests;

/// <summary>
/// Tests for BC6H encoding through <see cref="TextureEncoder"/>. Errors are measured on the bit
/// patterns of the halves read as signed integers, where one unit is one step of a half's mantissa
/// (about 0.1% of the value).
/// </summary>
public sealed class Bc6hEncoderTests
{
    [Fact]
    public void GetSourceFormat_IsRgbF16()
    {
        Assert.Equal(PixelFormat.RgbF16, TextureEncoder.GetSourceFormat(TextureFormat.Bc6hUf16));
        Assert.Equal(PixelFormat.RgbF16, TextureEncoder.GetSourceFormat(TextureFormat.Bc6hSf16));
    }

    // BC6H interpolates the bit patterns of halves, which are linear in value only within one
    // power of two. A ramp spanning five decades crosses several in every block, so even a perfect
    // encoder lands tens of units off; these bounds guard against regressions, measured with margin.
    [Theory]
    [InlineData(TextureEncodeQuality.Fast, 130.0)]
    [InlineData(TextureEncodeQuality.Balanced, 90.0)]
    [InlineData(TextureEncodeQuality.Thorough, 85.0)]
    public void RoundTrip_HdrGradient_StaysClose(TextureEncodeQuality quality, double maxMeanError)
    {
        const int size = 32;
        byte[] source = Halves(size, size, (x, y) =>
            (Exp(x, size, 0.01f, 1000f), Exp(y, size, 0.05f, 50f), 2.5f + (x * 0.01f)));

        (double mean, _) = Measure(source, RoundTrip(source, size, size, TextureFormat.Bc6hUf16, quality));
        Assert.True(mean <= maxMeanError, $"Mean error {mean:F2} exceeds {maxMeanError}.");
    }

    [Fact]
    public void Quality_NeverIncreasesError()
    {
        const int size = 16;
        Random random = new(7);
        byte[] source = Halves(size, size, (_, _) =>
            (LogUniform(random), LogUniform(random), LogUniform(random)));

        long Total(TextureEncodeQuality quality) =>
            SquaredError(source, RoundTrip(source, size, size, TextureFormat.Bc6hUf16, quality));

        long fast = Total(TextureEncodeQuality.Fast);
        long balanced = Total(TextureEncodeQuality.Balanced);
        long thorough = Total(TextureEncodeQuality.Thorough);

        Assert.True(balanced <= fast, $"Balanced {balanced} > fast {fast}.");
        Assert.True(thorough <= balanced, $"Thorough {thorough} > balanced {balanced}.");
    }

    [Fact]
    public void ReencodeRealBc6Texture_IsNearlyLossless()
    {
        // Content that came out of a BC6H encoder can be stored again almost exactly.
        TextureData texture = TextureData.Load(TestFiles.PolyHaven("BC6U.dds"));
        TextureLevel level = texture.Level(0)!;
        byte[] source = TextureDecoder.Decode(level.Bytes.Span, level.Width, level.Height, texture.Format, PixelFormat.RgbF16);

        byte[] decoded = RoundTrip(source, level.Width, level.Height, TextureFormat.Bc6hUf16, TextureEncodeQuality.Thorough);

        (double mean, _) = Measure(source, decoded);
        Assert.True(mean <= 8.0, $"Mean error {mean:F2} exceeds 8.");
    }

    [Fact]
    public void SharpEdge_UsesTwoRegionModeAndStaysClose()
    {
        // Left half bright red, right half dim blue, each varying down the block in a different
        // channel: two separate lines through colour space that no single line can follow.
        byte[] source = Halves(4, 4, (x, y) => x < 2
            ? (100f, 0.5f * (y + 1), 0.25f)
            : (0.01f * (y + 1), 0.02f, 4f));

        byte[] encoded = TextureEncoder.Encode(source, 4, 4, PixelFormat.RgbF16, TextureFormat.Bc6hUf16,
            new TextureEncodeOptions { Quality = TextureEncodeQuality.Balanced });

        int mode = encoded[0] & 3;
        if (mode >= 2)
            mode = encoded[0] & 31;

        Assert.DoesNotContain(mode, new[] { 3, 7, 11, 15 });

        // The halves sit so far apart that only the six bit two region mode can span them, so the
        // result is coarse, but it must still beat the best single region fit, which Fast is limited to.
        byte[] decoded = TextureDecoder.Decode(encoded, 4, 4, TextureFormat.Bc6hUf16, PixelFormat.RgbF16);
        byte[] oneRegion = RoundTrip(source, 4, 4, TextureFormat.Bc6hUf16, TextureEncodeQuality.Fast);

        long split = SquaredError(source, decoded);
        long single = SquaredError(source, oneRegion);
        Assert.True(split < single, $"Two region error {split} is not below one region error {single}.");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(0.001f)]
    [InlineData(1f)]
    [InlineData(3.14159f)]
    [InlineData(60000f)]
    public void ConstantBlock_IsExactAtThorough(float value)
    {
        byte[] source = Halves(4, 4, (_, _) => (value, value * 0.5f, value * 0.25f));
        byte[] decoded = RoundTrip(source, 4, 4, TextureFormat.Bc6hUf16, TextureEncodeQuality.Thorough);

        (_, int max) = Measure(source, decoded);
        Assert.True(max <= 1, $"Max error {max} exceeds one unit.");
    }

    [Fact]
    public void Signed_KeepsNegativeValues()
    {
        // Blocks alternate in sign like a checkerboard. Within a block every value shares a sign,
        // since a block that crosses zero jumps across the whole range of bit patterns.
        const int size = 16;
        static float Sign(int x, int y) => ((x / 4) + (y / 4)) % 2 == 0 ? 1f : -1f;
        static (float, float, float) Magnitude(int x, int y) => (1f + x, 0.5f + (y * 0.25f), 3f + (x * y * 0.05f));

        byte[] signed = Halves(size, size, (x, y) =>
        {
            (float r, float g, float b) = Magnitude(x, y);
            float sign = Sign(x, y);
            return (r * sign, g * sign, b * sign);
        });

        byte[] magnitudes = Halves(size, size, Magnitude);

        (double signedMean, _) = Measure(signed,
            RoundTrip(signed, size, size, TextureFormat.Bc6hSf16, TextureEncodeQuality.Balanced));
        (double unsignedMean, _) = Measure(magnitudes,
            RoundTrip(magnitudes, size, size, TextureFormat.Bc6hUf16, TextureEncodeQuality.Balanced));

        // Signed endpoints spend a bit on the sign, so allow somewhat more error than unsigned.
        Assert.True(signedMean <= (unsignedMean * 2) + 2,
            $"Signed mean error {signedMean:F2} against unsigned {unsignedMean:F2}.");

        byte[] decoded = RoundTrip(signed, size, size, TextureFormat.Bc6hSf16, TextureEncodeQuality.Balanced);
        for (int i = 0; i < size * size * 3; i++)
            Assert.Equal(MathF.Sign(Read(signed, i)), MathF.Sign(Read(decoded, i)));
    }

    [Fact]
    public void Unsigned_ClampsNegativeValuesToZero()
    {
        byte[] source = Halves(4, 4, (x, _) => (x < 2 ? -5f : 5f, 1f, 1f));
        byte[] decoded = RoundTrip(source, 4, 4, TextureFormat.Bc6hUf16, TextureEncodeQuality.Balanced);

        for (int y = 0; y < 4; y++)
        {
            for (int x = 0; x < 2; x++)
                Assert.Equal(0f, Read(decoded, ((y * 4) + x) * 3));
        }
    }

    [Fact]
    public void SpecialValues_InfinityClampsAndNaNIsZero()
    {
        byte[] source = Halves(4, 4, (x, y) => (x, y) switch
        {
            (0, 0) => (float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity),
            (1, 0) => (float.NaN, float.NaN, float.NaN),
            _ => (1f, 1f, 1f),
        });

        byte[] decoded = RoundTrip(source, 4, 4, TextureFormat.Bc6hUf16, TextureEncodeQuality.Thorough);

        for (int c = 0; c < 3; c++)
        {
            Assert.True(Read(decoded, c) > 30000f, $"Infinity decoded as {Read(decoded, c)}.");
            Assert.True(float.IsFinite(Read(decoded, c)));
            Assert.True(Read(decoded, 3 + c) < 0.01f, $"NaN decoded as {Read(decoded, 3 + c)}.");
        }
    }

    [Fact]
    public void Encode_FromFloat32_MatchesHalfSource()
    {
        const int width = 7;
        const int height = 5;
        float[] floats = new float[width * height * 4];
        for (int i = 0; i < floats.Length; i++)
            floats[i] = (i % 4 == 3) ? 1f : MathF.Pow(1.3f, (i % 23) - 8);

        byte[] rgbaF32 = new byte[floats.Length * 4];
        Buffer.BlockCopy(floats, 0, rgbaF32, 0, rgbaF32.Length);

        byte[] halves = new byte[width * height * 6];
        PixelConverter.ConvertRow(rgbaF32, PixelFormat.RgbaF32, halves, PixelFormat.RgbF16, width * height);

        Assert.Equal(
            TextureEncoder.Encode(halves, width, height, PixelFormat.RgbF16, TextureFormat.Bc6hUf16),
            TextureEncoder.Encode(rgbaF32, width, height, PixelFormat.RgbaF32, TextureFormat.Bc6hUf16));
    }

    private static byte[] RoundTrip(byte[] source, int width, int height, TextureFormat format, TextureEncodeQuality quality)
    {
        byte[] encoded = TextureEncoder.Encode(source, width, height, PixelFormat.RgbF16, format,
            new TextureEncodeOptions { Quality = quality });

        return TextureDecoder.Decode(encoded, width, height, format, PixelFormat.RgbF16);
    }

    private static byte[] Halves(int width, int height, Func<int, int, (float R, float G, float B)> pixel)
    {
        byte[] bytes = new byte[width * height * 6];
        Span<ushort> halves = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(bytes);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (float r, float g, float b) = pixel(x, y);
                int at = ((y * width) + x) * 3;
                halves[at] = BitConverter.HalfToUInt16Bits((Half)r);
                halves[at + 1] = BitConverter.HalfToUInt16Bits((Half)g);
                halves[at + 2] = BitConverter.HalfToUInt16Bits((Half)b);
            }
        }

        return bytes;
    }

    private static float Read(byte[] halves, int index) =>
        (float)BitConverter.UInt16BitsToHalf(BitConverter.ToUInt16(halves, index * 2));

    // The half's bit pattern as a signed integer, with infinity clamped and NaN as zero, as the encoder sees it.
    private static int Units(byte[] halves, int index)
    {
        int h = BitConverter.ToUInt16(halves, index * 2);
        int magnitude = h & 0x7FFF;
        if (magnitude >= 0x7C00)
            magnitude = magnitude == 0x7C00 ? 0x7BFF : 0;

        return (h & 0x8000) != 0 ? -magnitude : magnitude;
    }

    private static (double Mean, int Max) Measure(byte[] expected, byte[] actual)
    {
        long sum = 0;
        int max = 0;
        int count = expected.Length / 2;

        for (int i = 0; i < count; i++)
        {
            int difference = Math.Abs(Units(expected, i) - Units(actual, i));
            sum += difference;
            max = Math.Max(max, difference);
        }

        return ((double)sum / count, max);
    }

    private static long SquaredError(byte[] expected, byte[] actual)
    {
        long sum = 0;
        for (int i = 0; i < expected.Length / 2; i++)
        {
            long difference = Units(expected, i) - Units(actual, i);
            sum += difference * difference;
        }

        return sum;
    }

    private static float Exp(int step, int steps, float from, float to) =>
        from * MathF.Pow(to / from, step / (float)(steps - 1));

    private static float LogUniform(Random random) => MathF.Pow(10f, (random.NextSingle() * 6f) - 3f);
}
