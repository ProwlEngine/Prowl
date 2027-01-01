// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>What an operation that reads neighbouring pixels finds beyond the edge of the image.</summary>
public enum EdgeMode
{
    /// <summary>The opposite edge, as a tiling texture repeats.</summary>
    Wrap,

    /// <summary>The nearest edge pixel.</summary>
    Clamp,
}

/// <summary>
/// Replaces the image with the tangent space normals of its luminance taken as a height field, Y up, stored as
/// <see cref="NormalEncoding.Unsigned"/> with opaque alpha. Which way is up comes from the frame's
/// <see cref="RowOrder"/>. A <see cref="BuildMipChainOperation"/> later in the pipeline renormalizes every level it builds.
/// The heights are read as stored, so the image cannot be labelled <see cref="ColorSpace.Srgb"/>; load it with
/// <see cref="DecodeOptions.ColorSpace"/> set to <see cref="ColorSpace.LinearSrgb"/>.
/// </summary>
public sealed record ComputeNormalsFromHeightOperation : ImageOperation, ITransferOperation
{
    /// <summary>
    /// How steep the surface is: a height change of one across a texel tilts the normal as a slope of
    /// <see cref="Strength"/>.
    /// </summary>
    public required float Strength { get; init; }

    /// <summary>Whether the slope is taken across three by three texels, rather than the nearest two.</summary>
    public bool Smooth { get; init; } = true;

    /// <summary>What the slope reads beyond the edges of the image.</summary>
    public EdgeMode Edges { get; init; } = EdgeMode.Wrap;

    /// <summary>A height multiplied by alpha is another height.</summary>
    internal override WorkingSurfaceInfo GetInputInfo(WorkingSurfaceInfo input) => input.WithStraightAlpha();

    /// <summary>The same size, linear, opaque and holding normals.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (!float.IsFinite(Strength))
            throw new ArgumentOutOfRangeException(nameof(Strength), "The strength must be a finite number.");
        input.RefuseSrgb("Computing normals from height");

        return input with { ColorSpace = ColorSpace.LinearSrgb, Alpha = AlphaMode.Straight, Normals = NormalEncoding.Unsigned,
                             HasColor = true, HasAlpha = false };
    }

    /// <summary>Writes the normals of <paramref name="source"/>'s heights into <paramref name="destination"/>.</summary>
    void ITransferOperation.Execute(WorkingSurface source, WorkingSurface destination)
    {
        int width = source.Width, height = source.Height;
        float[] heights = BufferPool.Floats.Rent(width * height);
        try
        {
            float[] from = source.Buffer;
            for (int i = 0; i < width * height; i++)
                heights[i] = (from[i * 4] * 0.2126f) + (from[(i * 4) + 1] * 0.7152f) + (from[(i * 4) + 2] * 0.0722f);

            // Rows count up the picture when stored bottom first, down it otherwise.
            float up = source.Info.RowOrder == RowOrder.BottomFirst ? 1f : -1f;
            bool wrap = Edges == EdgeMode.Wrap;
            bool smooth = Smooth;
            float strength = Strength;
            float[] to = destination.Buffer;

            WorkingSurface.ForEachRow(height, source.IsLarge, y =>
            {
                for (int x = 0; x < width; x++)
                {
                    float dx, dy;
                    if (smooth)
                    {
                        dx = (H(x + 1, y - 1) + (2 * H(x + 1, y)) + H(x + 1, y + 1) - (H(x - 1, y - 1) + (2 * H(x - 1, y)) + H(x - 1, y + 1))) / 8f;
                        dy = (H(x - 1, y + 1) + (2 * H(x, y + 1)) + H(x + 1, y + 1) - (H(x - 1, y - 1) + (2 * H(x, y - 1)) + H(x + 1, y - 1))) / 8f;
                    }
                    else
                    {
                        dx = (H(x + 1, y) - H(x - 1, y)) * 0.5f;
                        dy = (H(x, y + 1) - H(x, y - 1)) * 0.5f;
                    }

                    float nx = -dx * strength, ny = -dy * up * strength;
                    float length = MathF.Sqrt((nx * nx) + (ny * ny) + 1f);
                    int at = ((y * width) + x) * 4;
                    to[at] = (nx / length * 0.5f) + 0.5f;
                    to[at + 1] = (ny / length * 0.5f) + 0.5f;
                    to[at + 2] = (1f / length * 0.5f) + 0.5f;
                    to[at + 3] = 1f;
                }
            });

            float H(int x, int y)
            {
                if (wrap)
                {
                    x = ((x % width) + width) % width;
                    y = ((y % height) + height) % height;
                }
                else
                {
                    x = Math.Clamp(x, 0, width - 1);
                    y = Math.Clamp(y, 0, height - 1);
                }

                return heights[(y * width) + x];
            }
        }
        finally
        {
            BufferPool.Floats.Return(heights);
        }
    }
}
