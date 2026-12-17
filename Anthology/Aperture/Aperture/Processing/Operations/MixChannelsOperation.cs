// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Numerics;

namespace Prowl.Aperture.Processing;

/// <summary>
/// A linear mix of the red, green, blue and alpha channels plus an offset, which
/// <see cref="MixChannelsOperation"/> applies to every pixel. Output channel <c>i</c> is the dot product of row
/// <c>i</c> of <see cref="Matrix"/> with the input channels, plus component <c>i</c> of <see cref="Offset"/>. Colour is
/// mixed as linear values, after the sRGB curve is removed.
/// </summary>
/// <param name="Matrix">The weights: row one gives red, row two green, row three blue and row four alpha.</param>
/// <param name="Offset">What is added to each output channel, red first.</param>
public readonly record struct ChannelMatrix(Matrix4x4 Matrix, Vector4 Offset)
{
    /// <summary>Leaves every channel as it is.</summary>
    public static ChannelMatrix Identity => new(Matrix4x4.Identity, Vector4.Zero);

    /// <summary>Makes every pixel opaque and leaves colour alone.</summary>
    public static ChannelMatrix OpaqueAlpha => new(
        new Matrix4x4(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 0),
        new Vector4(0, 0, 0, 1));

    /// <summary>Inverts green, which turns a Y-down normal map into a Y-up one and back.</summary>
    public static ChannelMatrix InvertGreen => new(
        new Matrix4x4(
            1, 0, 0, 0,
            0, -1, 0, 0,
            0, 0, 1, 0,
            0, 0, 0, 1),
        new Vector4(0, 1, 0, 0));

    /// <summary>Sets alpha to the Rec. 709 luminance of the colour and leaves colour alone.</summary>
    public static ChannelMatrix AlphaFromLuminance => new(
        new Matrix4x4(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0.2126f, 0.7152f, 0.0722f, 0),
        Vector4.Zero);

    /// <summary>
    /// Moves one channel into red, leaving green and blue black and alpha opaque: the layout a single channel
    /// texture stores.
    /// </summary>
    /// <param name="channel">The channel to keep: 0 for red, 1 green, 2 blue, 3 alpha.</param>
    /// <returns>The mix.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is not 0 to 3.</exception>
    public static ChannelMatrix RedFrom(int channel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(channel);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channel, 3);

        Matrix4x4 matrix = default;
        matrix[0, channel] = 1;
        return new ChannelMatrix(matrix, new Vector4(0, 0, 0, 1));
    }
}

/// <summary>
/// Replaces every pixel with a linear mix of its channels. Covers making an image opaque, inverting a channel,
/// deriving alpha from colour and moving a channel into red; see the presets on <see cref="ChannelMatrix"/>. A mix that
/// gives a grey image colour, or an opaque one alpha, needs a <see cref="ConvertPixelFormatOperation"/> to store the result.
/// </summary>
/// <param name="Matrix">The mix to apply.</param>
public sealed record MixChannelsOperation(ChannelMatrix Matrix) : ImageOperation, IInPlaceOperation
{
    /// <summary>
    /// The same size and meaning, with colour where the mix can give red, green and blue different values, and alpha
    /// where it can give anything other than opaque, for the input it is given.
    /// </summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        Matrix4x4 m = Matrix.Matrix;
        Vector4 offset = Matrix.Offset;
        (Vector4 Weights, float Constant) red = Reads(input, new Vector4(m.M11, m.M12, m.M13, m.M14), offset.X);
        (Vector4 Weights, float Constant) green = Reads(input, new Vector4(m.M21, m.M22, m.M23, m.M24), offset.Y);
        (Vector4 Weights, float Constant) blue = Reads(input, new Vector4(m.M31, m.M32, m.M33, m.M34), offset.Z);
        (Vector4 Weights, float Constant) alpha = Reads(input, new Vector4(m.M41, m.M42, m.M43, m.M44), offset.W);

        return input with
        {
            HasColor = red != green || green != blue,
            HasAlpha = alpha != (Vector4.Zero, 1f),
        };
    }

    /// <summary>
    /// What one output channel reads from an input like this one: grey input folds the three colour weights into
    /// one, and opaque input folds the alpha weight into the constant.
    /// </summary>
    private static (Vector4 Weights, float Constant) Reads(WorkingSurfaceInfo input, Vector4 row, float offset)
    {
        if (!input.HasColor)
            row = new Vector4(row.X + row.Y + row.Z, 0, 0, row.W);

        if (!input.HasAlpha)
        {
            offset += row.W;
            row.W = 0;
        }

        return (row, offset);
    }

    /// <summary>Applies the mix to every pixel.</summary>
    void IInPlaceOperation.Execute(WorkingSurface surface)
    {
        Matrix4x4 m = Matrix.Matrix;
        Vector4 offset = Matrix.Offset;
        float[] pixels = surface.Buffer;
        int width = surface.Width;

        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y =>
        {
            int end = (y + 1) * width * 4;
            for (int i = y * width * 4; i < end; i += 4)
            {
                float r = pixels[i], g = pixels[i + 1], b = pixels[i + 2], a = pixels[i + 3];
                pixels[i] = (m.M11 * r) + (m.M12 * g) + (m.M13 * b) + (m.M14 * a) + offset.X;
                pixels[i + 1] = (m.M21 * r) + (m.M22 * g) + (m.M23 * b) + (m.M24 * a) + offset.Y;
                pixels[i + 2] = (m.M31 * r) + (m.M32 * g) + (m.M33 * b) + (m.M34 * a) + offset.Z;
                pixels[i + 3] = (m.M41 * r) + (m.M42 * g) + (m.M43 * b) + (m.M44 * a) + offset.W;
            }
        });
    }
}
