// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// What an encoder should write. The shared settings live here and each format adds its own; a
/// setting a format has no answer for is ignored rather than refused.
/// </summary>
public sealed class EncodeOptions
{
    /// <summary>A new instance with the default settings.</summary>
    [Obsolete("Use new EncodeOptions() instead.")]
    public static EncodeOptions Default => new();

    /// <summary>
    /// The container to write. <see cref="ImageFormat.Unknown"/> asks the entry point to choose,
    /// which the path taking overloads do from the file extension.
    /// </summary>
    public ImageFormat Format { get; set; } = ImageFormat.Unknown;

    /// <summary>How hard to work at making the file small.</summary>
    public CompressionEffort Effort { get; set; } = CompressionEffort.Balanced;

    /// <summary>
    /// Convert the pixels to this layout before writing. <see cref="PixelFormat.Unknown"/>, the default, writes the
    /// layout the image already holds, narrowed only where the format cannot represent it.
    /// </summary>
    public PixelFormat TargetPixelFormat { get; set; }

    /// <summary>
    /// Writes the image upside down: the bottom row is written first. This applies on top of the
    /// frame's <see cref="ImageFrame.RowOrder"/>, so it flips a bottom-first frame back to upside down.
    /// </summary>
    [Obsolete("Create the image with a row order instead.")]
    public bool FlipVertically { get; set; }

    /// <summary>Settings only the PNG encoder reads.</summary>
    public PngEncodeOptions Png { get; set; } = new();

    /// <summary>Returns a copy, so a caller can adjust one setting without disturbing the original.</summary>
    public EncodeOptions Clone() => new()
    {
        Format = Format,
        Effort = Effort,
        TargetPixelFormat = TargetPixelFormat,
#pragma warning disable CS0618 // FlipVertically is obsolete but must still be copied.
        FlipVertically = FlipVertically,
#pragma warning restore CS0618
        Png = Png.Clone(),
    };
}

/// <summary>Which per row filter a PNG encoder applies before compressing.</summary>
public enum PngFilterStrategy
{
    /// <summary>Picks the filter that makes each row compress best, tried row by row.</summary>
    Adaptive,

    /// <summary>Stores every row as it lies, which is fastest and largest.</summary>
    None,

    /// <summary>Differences each byte against the pixel to its left.</summary>
    Sub,

    /// <summary>Differences each byte against the byte above it.</summary>
    Up,

    /// <summary>Differences against the average of left and above.</summary>
    Average,

    /// <summary>Differences against whichever of the three neighbours the predictor picks.</summary>
    Paeth,
}

/// <summary>Settings the PNG encoder reads.</summary>
public sealed class PngEncodeOptions
{
    /// <summary>
    /// Which row filter to apply. Adaptive tries all five on every row and keeps the one whose
    /// output has the smallest total deviation, which is what makes a photograph compress.
    /// </summary>
    public PngFilterStrategy Filter { get; set; } = PngFilterStrategy.Adaptive;

    /// <summary>Text to write as tEXt chunks, keyed by keyword. Keywords are Latin-1, 1 to 79 characters.</summary>
    public IReadOnlyDictionary<string, string>? TextEntries { get; set; }

    /// <summary>Returns a copy.</summary>
    public PngEncodeOptions Clone() => new()
    {
        Filter = Filter,
        TextEntries = TextEntries,
    };
}
