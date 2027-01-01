// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture.Processing;

/// <summary>
/// Moves each side of the image inwards by a number of pixels, or outwards when the number is negative, which pads it
/// with transparent black. The sides are those of the picture, whichever row is stored first. Padding an image without
/// alpha needs an <see cref="OutputSpecification.PixelFormat"/> that has it.
/// </summary>
public sealed record CropOperation : ImageOperation, ITransferOperation
{
    /// <summary>How many pixels to remove from the left, or to add when negative.</summary>
    public int Left { get; init; }

    /// <summary>How many pixels to remove from the right, or to add when negative.</summary>
    public int Right { get; init; }

    /// <summary>How many pixels to remove from the top, or to add when negative.</summary>
    public int Top { get; init; }

    /// <summary>How many pixels to remove from the bottom, or to add when negative.</summary>
    public int Bottom { get; init; }

    /// <summary>Whether any side moves outwards.</summary>
    internal bool Pads => Left < 0 || Right < 0 || Top < 0 || Bottom < 0;

    /// <summary>The size left between the sides, with alpha when any of it is padding.</summary>
    internal override WorkingSurfaceInfo GetOutputInfo(WorkingSurfaceInfo input)
    {
        long width = (long)input.Width - Left - Right, height = (long)input.Height - Top - Bottom;
        if (width is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Left), $"Cropping {Left} from the left and {Right} from the right of an image {input.Width} wide leaves no usable width.");
        if (height is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(Top), $"Cropping {Top} from the top and {Bottom} from the bottom of an image {input.Height} high leaves no usable height.");

        return input with { Width = (int)width, Height = (int)height, HasAlpha = input.HasAlpha || Pads };
    }

    /// <summary>Whether no side moves.</summary>
    internal override bool CanSkip(WorkingSurfaceInfo input) => (Left, Right, Top, Bottom) == (0, 0, 0, 0);

    /// <summary>The stored row of the source that becomes the first stored row of the result.</summary>
    internal int FirstRow(RowOrder rowOrder) => rowOrder == RowOrder.BottomFirst ? Bottom : Top;

    /// <summary>Copies the part of <paramref name="source"/> between the sides and clears the rest.</summary>
    void ITransferOperation.Execute(WorkingSurface source, WorkingSurface destination)
    {
        int width = destination.Width;
        long firstRow = FirstRow(source.Info.RowOrder);
        int start = (int)Math.Clamp(-(long)Left, 0, width);
        int end = (int)Math.Clamp((long)source.Width - Left, start, width);

        WorkingSurface.ForEachRow(destination.Height, destination.IsLarge, y =>
        {
            Span<float> row = destination.GetRow(y);
            long from = firstRow + y;
            if (from < 0 || from >= source.Height || start == end)
            {
                row.Clear();
                return;
            }

            row[..(start * 4)].Clear();
            source.GetRow((int)from).Slice((Left + start) * 4, (end - start) * 4).CopyTo(row[(start * 4)..]);
            row[(end * 4)..].Clear();
        });
    }
}
