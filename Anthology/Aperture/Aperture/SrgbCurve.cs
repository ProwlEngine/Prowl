// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

namespace Prowl.Aperture;

/// <summary>
/// The sRGB transfer curve, both ways. The tables are built once by the static constructor and
/// never written again, so every member is safe to call from any thread.
/// </summary>
internal static class SrgbCurve
{
    private static readonly float[] s_byteToLinear = BuildByteToLinear();
    private static readonly float[] s_byteThresholds = BuildByteThresholds();

    /// <summary>The linear value of each of the 256 sRGB-encoded bytes.</summary>
    public static ReadOnlySpan<float> ByteToLinear => s_byteToLinear;

    /// <summary>Decodes one sRGB value into linear light. Values outside zero to one keep their sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToLinear(float value)
    {
        float magnitude = MathF.Abs(value);
        float linear = magnitude <= 0.04045f
            ? magnitude / 12.92f
            : MathF.Pow((magnitude + 0.055f) / 1.055f, 2.4f);
        return MathF.CopySign(linear, value);
    }

    /// <summary>Encodes one linear value with the sRGB curve. Values outside zero to one keep their sign.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ToSrgb(float value)
    {
        float magnitude = MathF.Abs(value);
        float encoded = magnitude <= 0.0031308f
            ? magnitude * 12.92f
            : (1.055f * MathF.Pow(magnitude, 1f / 2.4f)) - 0.055f;
        return MathF.CopySign(encoded, value);
    }

    /// <summary>
    /// Encodes one linear value into the nearest sRGB byte, clamping to zero and one. Gives the
    /// same byte as rounding <see cref="ToSrgb"/>, without evaluating the curve.
    /// </summary>
    public static byte LinearToByte(float value)
    {
        // The byte is the number of rounding thresholds at or below the value, found by binary
        // search. A NaN compares false everywhere and lands on zero.
        ReadOnlySpan<float> thresholds = s_byteThresholds;
        int low = 0;
        int high = thresholds.Length;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (thresholds[middle] <= value)
                low = middle + 1;
            else
                high = middle;
        }

        return (byte)low;
    }

    /// <summary>Builds the table of linear values for every sRGB byte.</summary>
    private static float[] BuildByteToLinear()
    {
        float[] table = new float[256];
        for (int i = 0; i < table.Length; i++)
            table[i] = (float)ToLinearPrecise(i / 255.0);
        return table;
    }

    /// <summary>
    /// Builds the 255 linear values at which the rounded sRGB byte steps up: entry <c>i</c> is
    /// where byte <c>i</c> gives way to byte <c>i + 1</c>.
    /// </summary>
    private static float[] BuildByteThresholds()
    {
        float[] table = new float[255];
        for (int i = 0; i < table.Length; i++)
            table[i] = (float)ToLinearPrecise((i + 0.5) / 255.0);
        return table;
    }

    /// <summary>Decodes one sRGB value in double precision, for building tables.</summary>
    private static double ToLinearPrecise(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
}
