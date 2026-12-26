// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Linq;
using System.Reflection;

using Xunit;

namespace Prowl.Vector.Tests;

public class ColorTests
{
    [Fact]
    public void Grayscale_Calculation_Is_Correct()
    {
        var color = new Color(0.5f, 0.5f, 0.5f, 1f);
        Assert.Equal(0.5f, color.Grayscale);
    }

    [Fact]
    public void Indexer_Get_Returns_Correct_Value()
    {
        var color = new Color(0.1f, 0.2f, 0.3f, 0.4f);
        Assert.Equal(0.1f, color[0]);
        Assert.Equal(0.2f, color[1]);
        Assert.Equal(0.3f, color[2]);
        Assert.Equal(0.4f, color[3]);
    }

    [Fact]
    public void Indexer_Set_Sets_Correct_Value()
    {
        var color = new Color(0.1f, 0.2f, 0.3f, 0.4f);
        color[0] = 0.5f;
        Assert.Equal(0.5f, color.R);
    }

    [Fact]
    public void Indexer_Set_Throws_Exception_For_Invalid_Index()
    {
        var color = new Color(0.1f, 0.2f, 0.3f, 0.4f);
        Assert.Throws<IndexOutOfRangeException>(() => color[4] = 0.5f);
    }

    [Fact]
    public void Lerp_Returns_Correct_Value()
    {
        var color1 = new Color(0f, 0f, 0f, 1f);
        var color2 = new Color(1f, 1f, 1f, 1f);
        var lerpColor = Color.Lerp(color1, color2, 0.5f);
        Assert.Equal(new Color(0.5f, 0.5f, 0.5f, 1f), lerpColor);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0, 0, 0, 1)]
    [InlineData(1, 1, 1, 1, 1, 1, 1, 1)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f)]
    public void Equality_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float r2, float g2, float b2,
        float a2)
    {
        var color1 = new Color(r1, g1, b1, a1);
        var color2 = new Color(r2, g2, b2, a2);
        Assert.Equal(r1 == r2 && g1 == g2 && b1 == b2 && a1 == a2, color1 == color2);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0, 0, 0, 1)]
    [InlineData(1, 1, 1, 1, 0, 0, 0, 1)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 1, 1, 1, 1)]
    public void Inequality_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float r2, float g2,
        float b2, float a2)
    {
        var color1 = new Color(r1, g1, b1, a1);
        var color2 = new Color(r2, g2, b2, a2);
        Assert.Equal(r1 != r2 || g1 != g2 || b1 != b2 || a1 != a2, color1 != color2);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 2)]
    [InlineData(1, 1, 1, 1, 0, 0, 0, 1, 1, 1, 1, 2)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 1, 1, 1, 1, 1.5f, 1.5f, 1.5f, 1.5f)]
    public void Addition_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float r2, float g2, float b2,
        float a2, float r3, float g3, float b3, float a3)
    {
        var color1 = new Color(r1, g1, b1, a1);
        var color2 = new Color(r2, g2, b2, a2);
        Color result = color1 + color2;
        Assert.Equal(new Color(r3, g3, b3, a3), result);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 2, 0, 0, 0, 0.5f)]
    [InlineData(1, 1, 1, 1, 2, 0.5f, 0.5f, 0.5f, 0.5f)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 2, 0.25f, 0.25f, 0.25f, 0.25f)]
    public void Division_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float divisor, float r2, float g2, float b2, float a2)
    {
        var color1 = new Color(r1, g1, b1, a1);
        Color result = color1 / divisor;
        Assert.Equal(new Color(r2, g2, b2, a2), result);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 1)]
    [InlineData(1, 1, 1, 1, 0, 0, 0, 1, 0, 0, 0, 1)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 1, 1, 1, 0.5f, 0.5f, 0.5f, 0.5f, 0.25f)]
    public void Multiplication_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float r2, float g2,
        float b2, float a2, float r3, float g3, float b3, float a3)
    {
        var color1 = new Color(r1, g1, b1, a1);
        var color2 = new Color(r2, g2, b2, a2);
        Color result = color1 * color2;
        Assert.Equal(new Color(r3, g3, b3, a3), result);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 2, 0, 0, 0, 2)]
    [InlineData(1, 1, 1, 1, 2, 2, 2, 2, 2)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 2, 1, 1, 1, 1)]
    public void Multiplication_By_Scalar_Works_Correctly(float r1, float g1, float b1, float a1, float scalar, float r2,
        float g2, float b2, float a2)
    {
        var color1 = new Color(r1, g1, b1, a1);
        Color result = color1 * scalar;
        Assert.Equal(new Color(r2, g2, b2, a2), result);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0, 0)]
    [InlineData(1, 1, 1, 1, 0, 0, 0, 1, 1, 1, 1, 0)]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, 1, 1, 1, 1, -0.5f, -0.5f, -0.5f, -0.5f)]
    public void Subtraction_Operator_Works_Correctly(float r1, float g1, float b1, float a1, float r2, float g2,
        float b2, float a2, float r3, float g3, float b3, float a3)
    {
        var color1 = new Color(r1, g1, b1, a1);
        var color2 = new Color(r2, g2, b2, a2);
        Color result = color1 - color2;
        Assert.Equal(new Color(r3, g3, b3, a3), result);
    }

    [Theory]
    [InlineData(0, 0, 0, 1, "RGBA(0, 0, 0, 1)")]
    [InlineData(1, 1, 1, 1, "RGBA(1, 1, 1, 1)")]
    [InlineData(0.5f, 0.5f, 0.5f, 0.5f, "RGBA(0.5, 0.5, 0.5, 0.5)")]
    public void ToString_Returns_Correct_Value(float r, float g, float b, float a, string expected)
    {
        var color = new Color(r, g, b, a);
        Assert.Equal(expected, color.ToString());
    }

    private static void AssertClose(Color expected, Color actual, float eps = 1e-4f)
    {
        for (int i = 0; i < 4; i++) TestUtil.AssertClose(expected[i], actual[i], eps);
    }

    [Fact]
    public void NamedColorsAreTheSystemOnes()
    {
        foreach (PropertyInfo property in typeof(Color).GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(Color)))
        {
            var expected = System.Drawing.Color.FromName(property.Name);
            Assert.True(expected.IsKnownColor, property.Name);
            Color32 actual = (Color)property.GetValue(null)!;
            if (expected.A == 0) expected = System.Drawing.Color.FromArgb(0, 0, 0, 0); // White there, black here and in CSS
            Assert.True(new Color32(expected.R, expected.G, expected.B, expected.A) == actual, $"{property.Name}: {expected} but got {actual}");
        }
    }

    [Fact]
    public void BytesSurviveConversion()
    {
        for (int i = 0; i < 256; i++)
        {
            byte b = (byte)i;
            var bytes = new Color32(b, (byte)(255 - i), 7, b);
            Color color = bytes;
            Assert.Equal(bytes, (Color32)color);
            Assert.Equal(System.Drawing.Color.FromArgb(b, b, 255 - i, 7), (System.Drawing.Color)color);
            Assert.Equal(color, (Color)(System.Drawing.Color)color);
            Assert.Equal(color, Color.FromBytes(b, (byte)(255 - i), 7, b));
            Assert.Equal(bytes, new Color32(color.GetUInt()));
        }
    }

    [Fact]
    public void BytesAreTheNearest()
    {
        Assert.Equal(new Color32(128, 255, 0, 26), (Color32)new Color(0.5f, 0.999f, 0.001f, 0.1f));
        Assert.Equal(new Color32(255, 0, 255, 255), (Color32)new Color(3f, -2f, 1f, 1f));
        Assert.Equal(System.Drawing.Color.FromArgb(255, 255, 0, 128), (System.Drawing.Color)new Color(3f, -2f, 0.5f, 1f));
    }

    [Fact]
    public void HueSaturationAndBack()
    {
        Assert.Equal(new Float4(120, 1, 1, 0.5f), Color.RGBToHSV(new Color(0f, 1f, 0f, 0.5f)));
        Assert.Equal(new Float4(240, 1, 0.5f, 1), Color.RGBToHSL(new Color(0f, 0f, 1f)));

        var random = new Random(1);
        for (int i = 0; i < 100; i++)
        {
            var color = new Color(random.NextSingle(), random.NextSingle(), random.NextSingle(), random.NextSingle());
            AssertClose(color, Color.HSVToRGB(Color.RGBToHSV(color)));
            AssertClose(color, Color.HSLToRGB(Color.RGBToHSL(color)));
        }
    }

    [Theory]
    [InlineData(360, 0)]
    [InlineData(480, 120)]
    [InlineData(-60, 300)]
    public void HueGoesRound(float hue, float same)
    {
        AssertClose(Color.HSVToRGB(new Color(same, 1f, 1f)), Color.HSVToRGB(new Color(hue, 1f, 1f)));
        AssertClose(Color.HSLToRGB(new Color(same, 1f, 0.5f)), Color.HSLToRGB(new Color(hue, 1f, 0.5f)));
    }

    [Fact]
    public void LerpInHSVTakesTheShortWayRound()
    {
        // From 300 degrees to 60 is through red
        AssertClose(Color.Red, Color.LerpColorSpace(Color.Magenta, Color.Yellow, 0.5f));
        AssertClose(Color.Yellow, Color.LerpColorSpace(Color.Red, Color.Lime, 0.5f));
    }

    [Fact]
    public void Adjustments()
    {
        var color = new Color(0.2f, 0.4f, 0.6f, 0.8f);

        AssertClose(new Color(0.4f, 0.8f, 1.2f, 0.8f), Color.Brightness(color, 2));
        AssertClose(new Color(0f, 0.3f, 0.7f, 0.8f), Color.Contrast(color, 2));
        AssertClose(new Color(color.Grayscale, color.Grayscale, color.Grayscale, 0.8f), Color.Desaturate(color));
        AssertClose(color, Color.LinearToGamma(Color.GammaToLinear(color)));
        Assert.True(Color.IsGrayscale(Color.Gray) && !Color.IsGrayscale(color));
        AssertClose(new Color(1f, 0.5f, 0f, 0.5f), Color32.FromArgb(128, Color32.FromArgb(255, 128, 0)), 0.01f);
    }
}
