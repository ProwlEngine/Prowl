// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>How <see cref="ResizeOperation"/> computes each pixel of the new size.</summary>
public enum ResizeFilter
{
    /// <summary>
    /// A shrinking axis averages the source pixels each new pixel covers, weighted by how much of each it covers; a
    /// growing axis blends the nearest two source pixels.
    /// </summary>
    Area,

    /// <summary>
    /// Each new pixel averages whole source pixels, every source pixel counting once and towards exactly one new
    /// pixel on each axis. Cheaper than <see cref="Area"/> and good enough for thumbnails.
    /// </summary>
    Box,

    /// <summary>
    /// A three-lobed Lanczos filter, widened by the scale when shrinking. Sharper than <see cref="Area"/>, with less
    /// aliasing, at the cost of reading more source pixels per new pixel and slight ringing at hard edges.
    /// </summary>
    Lanczos,
}

/// <summary>
/// Resamples the image to an exact size, which stretches it where the aspect ratio differs. Colour is filtered as
/// light, and straight alpha weights the colour so transparent pixels do not darken the edges of visible ones.
/// </summary>
public sealed record ResizeOperation : ImageOperation, ITransferOperation
{
    /// <summary>The new width, at least one.</summary>
    public required int Width { get; init; }

    /// <summary>The new height, at least one.</summary>
    public required int Height { get; init; }

    /// <summary>How each new pixel is computed.</summary>
    public ResizeFilter Filter { get; init; } = ResizeFilter.Area;

    /// <summary>The new size; needs a known colour space and alpha mode.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (Width < 1 || Height < 1)
            throw new ArgumentOutOfRangeException(nameof(Width), "A resize produces at least one pixel each way.");

        input.RequireColorSpace("Resizing");
        input.RequireAlpha("Resizing");
        // Lanczos overshoots, so it can take colour past one.
        return input with { Width = Width, Height = Height, Unbounded = input.Unbounded || Filter == ResizeFilter.Lanczos };
    }

    /// <summary>Whether the image is already the new size.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => input.Width == Width && input.Height == Height;

    /// <summary>Resamples <paramref name="source"/> into <paramref name="destination"/>.</summary>
    void ITransferOperation.Execute(WorkingSurface source, WorkingSurface destination) =>
        Resampling.Resize(source, destination, Filter);
}
