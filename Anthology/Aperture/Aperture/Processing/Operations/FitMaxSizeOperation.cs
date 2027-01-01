// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Shrinks the image until neither side exceeds <see cref="MaxSize"/>, to the size halving it would give: each side
/// halved and rounded down, as mip sizes are, until both fit. The result is one resample to that size, so every source
/// pixel counts even at odd sizes. An image that already fits is unchanged.
/// </summary>
public sealed record FitMaxSizeOperation : ImageOperation, ITransferOperation
{
    /// <summary>The largest width or height to allow, at least one.</summary>
    public required int MaxSize { get; init; }

    /// <summary>How each new pixel is computed.</summary>
    public ResizeFilter Filter { get; init; } = ResizeFilter.Area;

    /// <summary>The size after halving; needs a known colour space and alpha mode.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        if (MaxSize < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxSize), "The maximum size is at least one.");

        input.RequireColorSpace("Fitting to a maximum size");
        input.RequireAlpha("Fitting to a maximum size");

        int width = input.Width, height = input.Height;
        while (width > MaxSize || height > MaxSize)
            (width, height) = Resampling.HalfSize(width, height);

        // Lanczos overshoots, so it can take colour past one.
        return input with { Width = width, Height = height, Unbounded = input.Unbounded || Filter == ResizeFilter.Lanczos };
    }

    /// <summary>Whether the image already fits.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => input.Width <= MaxSize && input.Height <= MaxSize;

    /// <summary>Resamples <paramref name="source"/> to the size of <paramref name="destination"/>.</summary>
    void ITransferOperation.Execute(WorkingSurface source, WorkingSurface destination) =>
        Resampling.Resize(source, destination, Filter);
}
