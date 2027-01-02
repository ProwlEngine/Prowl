// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

namespace Prowl.Aperture;

/// <summary>
/// Caps and conversions applied to a decode. The limits exist because image headers are
/// attacker controlled: a four byte width field can claim two billion pixels. Every decoder
/// checks the declared geometry against these before allocating anything, so a malicious file
/// fails with <see cref="ApertureError.LimitExceeded"/> instead of exhausting the process.
/// </summary>
public sealed class DecodeOptions
{
    /// <summary>A new instance with the default limits and conversions.</summary>
    public static DecodeOptions Default => new();

    /// <summary>
    /// Convert the decoded pixels to this layout. <see cref="PixelFormat.Unknown"/>, the default, keeps whatever the
    /// decoder produces naturally, reported by <see cref="ImageInfo.PreferredPixelFormat"/>. Converting colour
    /// to a greyscale layout stores the luminance of the values as the file holds them, which are usually sRGB.
    /// </summary>
    public PixelFormat TargetPixelFormat { get; set; }

    /// <summary>The layout to decode to: <see cref="TargetPixelFormat"/>, or <paramref name="natural"/> when that is unset.</summary>
    internal PixelFormat TargetOr(PixelFormat natural) => TargetPixelFormat == PixelFormat.Unknown ? natural : TargetPixelFormat;

    /// <summary>Largest accepted width in pixels.</summary>
    public int MaxWidth { get; set; } = 65535;

    /// <summary>Largest accepted height in pixels.</summary>
    public int MaxHeight { get; set; } = 65535;

    /// <summary>
    /// Largest accepted pixel count for a single frame. Bounds the aspect ratio abuse that
    /// slips past <see cref="MaxWidth"/> and <see cref="MaxHeight"/> individually.
    /// </summary>
    public long MaxPixels { get; set; } = 256L * 1024 * 1024;

    /// <summary>Largest total buffer a single decode may allocate for pixel data.</summary>
    public long MaxAllocationBytes { get; set; } = 1L << 30;

    /// <summary>
    /// Largest number of frames read from an animation or a multi-image container. The first is always read. For a DDS
    /// texture it limits the slices, each of which can have several mip levels.
    /// </summary>
    public int MaxFrames { get; set; } = 1024;

    /// <summary>
    /// Decode every frame of an animated or multi-image file. When false only the primary image
    /// is decoded, which is what a texture loader normally wants.
    /// </summary>
    public bool DecodeAllFrames { get; set; }

    /// <summary>
    /// Decode the mipmap chain of container formats that store one, such as DDS.
    /// When false only the largest level is read.
    /// </summary>
    public bool DecodeMipmaps { get; set; }

    /// <summary>
    /// Rotate and flip decoded pixels to match the Exif orientation tag. Off by default, because
    /// a quarter turn trades the width for the height and would put a decode at odds with
    /// <see cref="Image.Identify(string)"/>. The tag is on <see cref="ImageInfo.Orientation"/>
    /// either way.
    /// </summary>
    public bool ApplyExifOrientation { get; set; }

    /// <summary>
    /// Return the rows that were recovered when a stream ends early, instead of failing with
    /// <see cref="ApertureError.UnexpectedEndOfData"/>. Useful for showing a partial download;
    /// a build pipeline usually wants the failure.
    /// </summary>
    public bool AllowTruncated { get; set; }

    /// <summary>
    /// Reject a file whose embedded checksums do not match. When false a bad CRC is ignored as
    /// long as the data still decodes, which is how most viewers behave.
    /// </summary>
    public bool ValidateChecksums { get; set; } = true;

    /// <summary>Keep Exif, XMP and ICC blocks on the decoded <see cref="Image"/>.</summary>
    public bool ReadMetadata { get; set; } = true;

    /// <summary>
    /// Pads every row out to a multiple of this many bytes. One packs the rows with no gap;
    /// setting the row pitch a graphics API reported makes the decoder write straight into that
    /// layout rather than the caller re-striding afterwards.
    /// </summary>
    public int RowAlignment { get; set; } = 1;

    /// <summary>
    /// The order the decoder writes rows in. <see cref="RowOrder.BottomFirst"/> is the order a
    /// lower left texture origin wants, and costs nothing here, where flipping afterwards is a
    /// second pass over the image.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The row order is not specified.</exception>
    public RowOrder RowOrder
    {
        get;
        set
        {
            if (value is not (RowOrder.TopFirst or RowOrder.BottomFirst))
                throw new ArgumentOutOfRangeException(nameof(value), value, "Decoding needs to know which row to write first.");
            field = value;
        }
    } = RowOrder.TopFirst;

    /// <summary>Writes the bottom row of the image first. An alias for <see cref="RowOrder"/>.</summary>
    [Obsolete("Use RowOrder = RowOrder.BottomFirst.")]
    public bool FlipVertically
    {
        get => RowOrder == RowOrder.BottomFirst;
        set => RowOrder = value ? RowOrder.BottomFirst : RowOrder.TopFirst;
    }

    /// <summary>
    /// The colour space the decoded frames report, in place of what the file says.
    /// <see cref="ColorSpace.Unspecified"/>, the default, keeps the file's own value. This only relabels:
    /// the decoded values are left exactly as they are, so a normal map stored in an sRGB-tagged file can be read as
    /// linear without being bent by a conversion.
    /// </summary>
    public ColorSpace ColorSpace { get; set; }

    /// <summary>
    /// The colour space the decoded frames report when the file does not say and <see cref="ColorSpace"/> is not set.
    /// Like that property, it only relabels. <see cref="ColorSpace.Srgb"/>, the default, is right for nearly every
    /// image, but not for data such as height maps, which should set <see cref="ColorSpace"/> to
    /// <see cref="ColorSpace.LinearSrgb"/>. <see cref="ColorSpace.Unspecified"/> leaves the frames unspecified as well,
    /// so that processing which depends on the colour space refuses them. Floating point files always count as linear
    /// unless they say otherwise, so this does not apply to them.
    /// </summary>
    public ColorSpace FallbackColorSpace { get; set; } = ColorSpace.Srgb;

    /// <summary>
    /// What the file's alpha means, in place of what the file says. <see cref="AlphaMode.Unspecified"/>,
    /// the default, keeps the file's own value. Like <see cref="ColorSpace"/>, this never converts by itself: it says
    /// what <see cref="TargetAlpha"/> converts from, and the frames report it when that is
    /// <see cref="AlphaMode.Unspecified"/>.
    /// </summary>
    public AlphaMode Alpha { get; set; }

    /// <summary>
    /// Convert the decoded colour to this alpha mode, straight or premultiplied, whatever the file stores. Straight by
    /// default, as most renderers and file formats expect; <see cref="AlphaMode.Unspecified"/> keeps what the file
    /// stores. Applies after <see cref="Alpha"/>, which says what is converted from; a file that says nothing is taken
    /// as straight. sRGB colour is converted in linear light.
    /// </summary>
    public AlphaMode TargetAlpha { get; set; } = AlphaMode.Straight;

    /// <summary>Whether rows are written bottom first, for the decoders that do the flipping.</summary>
    internal bool BottomFirst => RowOrder == RowOrder.BottomFirst;

    /// <summary>
    /// Rent pixel memory from the shared array pool rather than allocating it. This is what
    /// makes repeated loads cheap, and it is why <see cref="Image"/> is disposable. Turn it off
    /// when the pixel buffer has to outlive the image it came from.
    /// </summary>
    public bool UsePooledMemory { get; set; } = true;

    /// <summary>Creates a copy so a caller can tweak one knob without mutating a shared instance.</summary>
    public DecodeOptions Clone() => (DecodeOptions)MemberwiseClone();

    /// <summary>
    /// Row length in bytes for a frame <paramref name="width"/> pixels wide in <paramref name="format"/>, rounded up to
    /// <see cref="RowAlignment"/>.
    /// </summary>
    /// <param name="width">Width of the frame in pixels.</param>
    /// <param name="format">Layout of the pixels.</param>
    public int GetStride(int width, PixelFormat format)
    {
        int packed = width * format.BytesPerPixel();
        int alignment = RowAlignment;
        if (alignment <= 1)
            return packed;

        // Round up to the next multiple. Powers of two take the cheap path, which is every
        // alignment a graphics API actually asks for.
        if ((alignment & (alignment - 1)) == 0)
            return (packed + alignment - 1) & ~(alignment - 1);

        int remainder = packed % alignment;
        return remainder == 0 ? packed : packed + (alignment - remainder);
    }

    /// <summary>
    /// Checks a declared frame geometry against the limits. Decoders call this before allocating.
    /// </summary>
    /// <param name="width">Width of the frame in pixels.</param>
    /// <param name="height">Height of the frame in pixels.</param>
    /// <param name="bytesPerPixel">Bytes one pixel takes in memory once decoded.</param>
    /// <param name="error">
    /// <see cref="ApertureError.InvalidDimensions"/> when a dimension is not positive,
    /// <see cref="ApertureError.LimitExceeded"/> when the frame is too large, otherwise
    /// <see cref="ApertureError.None"/>.
    /// </param>
    public bool IsWithinLimits(int width, int height, int bytesPerPixel, out ApertureError error)
    {
        if (width <= 0 || height <= 0)
        {
            error = ApertureError.InvalidDimensions;
            return false;
        }

        if (width > MaxWidth || height > MaxHeight || (long)width * height > MaxPixels)
        {
            error = ApertureError.LimitExceeded;
            return false;
        }

        if ((long)width * height * bytesPerPixel > MaxAllocationBytes)
        {
            error = ApertureError.LimitExceeded;
            return false;
        }

        error = ApertureError.None;
        return true;
    }
}
