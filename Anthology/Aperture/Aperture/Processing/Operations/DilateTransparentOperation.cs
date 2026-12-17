// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections;

namespace Prowl.Aperture.Processing;

/// <summary>
/// Fills the colour of fully transparent pixels from their visible neighbours, a ring further each pass, so filtering
/// and compression across an edge do not pull in whatever colour the invisible pixels held. Pixels still unfilled
/// after <see cref="MaxPasses"/> take the average colour of every visible pixel. Alpha is untouched. The image needs
/// straight alpha, since premultiplied transparent pixels are black by definition; convert it with an
/// <see cref="ConvertAlphaModeOperation"/> first.
/// </summary>
public sealed record DilateTransparentOperation : ImageOperation, ITransferOperation
{
    /// <summary>How many rings to fill from the visible pixels before falling back to the average.</summary>
    public int MaxPasses { get; init; } = 16;

    /// <summary>The same size and meaning; needs straight alpha.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(MaxPasses);
        input.RequireAlpha("Dilating transparent pixels");
        if (input.Alpha != AlphaMode.Straight)
            throw new InvalidOperationException("Dilating transparent pixels needs straight alpha. Convert it with a ConvertAlphaModeOperation first.");
        return input;
    }

    /// <summary>Copies <paramref name="source"/> into <paramref name="destination"/> and fills its transparent colour.</summary>
    void ITransferOperation.Execute(WorkingSurface source, WorkingSurface destination)
    {
        source.Pixels.CopyTo(destination.Pixels);

        int width = destination.Width, height = destination.Height, count = width * height;
        Span<float> pixels = destination.Pixels;

        // One bit a pixel: whether its colour is known, from being visible or filled in an earlier pass.
        BitArray known = new(count);
        int unknown = 0;
        double r = 0, g = 0, b = 0;
        long visible = 0;

        for (int i = 0; i < count; i++)
        {
            if (!(pixels[(i * 4) + 3] > 0))
            {
                unknown++;
                continue;
            }

            known[i] = true;
            r += pixels[i * 4];
            g += pixels[(i * 4) + 1];
            b += pixels[(i * 4) + 2];
            visible++;
        }

        if (unknown == 0 || visible == 0)
            return;

        BitArray next = new(count);
        for (int pass = 0; pass < MaxPasses && unknown > 0; pass++)
        {
            // A pixel filled this pass is only read from the next one, so each pass reads one mask and writes the other.
            next.SetAll(false);
            next.Or(known);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width) + x;
                    if (known[i])
                        continue;

                    float sr = 0, sg = 0, sb = 0;
                    int n = 0;
                    for (int oy = Math.Max(0, y - 1); oy <= Math.Min(height - 1, y + 1); oy++)
                    {
                        for (int ox = Math.Max(0, x - 1); ox <= Math.Min(width - 1, x + 1); ox++)
                        {
                            int j = (oy * width) + ox;
                            if (!known[j])
                                continue;

                            sr += pixels[j * 4];
                            sg += pixels[(j * 4) + 1];
                            sb += pixels[(j * 4) + 2];
                            n++;
                        }
                    }

                    if (n == 0)
                        continue;

                    pixels[i * 4] = sr / n;
                    pixels[(i * 4) + 1] = sg / n;
                    pixels[(i * 4) + 2] = sb / n;
                    next[i] = true;
                    unknown--;
                }
            }

            (known, next) = (next, known);
        }

        float ar = (float)(r / visible), ag = (float)(g / visible), ab = (float)(b / visible);
        for (int i = 0; i < count; i++)
        {
            if (known[i])
                continue;

            pixels[i * 4] = ar;
            pixels[(i * 4) + 1] = ag;
            pixels[(i * 4) + 2] = ab;
        }
    }
}
