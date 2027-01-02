// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Prowl.Aperture;

/// <summary>
/// Converts pixels between the layouts in <see cref="PixelFormat"/>. Widening a channel
/// replicates its bits rather than shifting, so full intensity stays full, and narrowing is the
/// exact inverse and therefore rounds. A missing alpha reads as opaque, and greyscale expands by
/// copying its one channel rather than by any weighting. Colour narrows to greyscale as its
/// Rec. 709 luminance, which leaves colour that is already grey as it is.
/// </summary>
public static class PixelConverter
{
    /// <summary>Whether a conversion between two layouts is implemented.</summary>
    public static bool CanConvert(PixelFormat source, PixelFormat destination) =>
        source != PixelFormat.Unknown && destination != PixelFormat.Unknown;

    /// <summary>
    /// Converts one row between layouts. Luminance is taken of the values as they are stored.
    /// </summary>
    /// <param name="source">The source pixels, at least <paramref name="width"/> of them.</param>
    /// <param name="sourceFormat">Layout of <paramref name="source"/>.</param>
    /// <param name="destination">Where to write, with room for <paramref name="width"/> pixels.</param>
    /// <param name="destinationFormat">Layout of <paramref name="destination"/>.</param>
    /// <param name="width">Number of pixels to convert.</param>
    public static void ConvertRow(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                  Span<byte> destination, PixelFormat destinationFormat, int width)
    {
        if (NarrowsToGrey(sourceFormat, destinationFormat))
            ConvertToGrey(source, sourceFormat, destination, destinationFormat, width, decode: false, encode: false);
        else
            ConvertChannels(source, sourceFormat, destination, destinationFormat, width);
    }

    /// <summary>Converts one row channel by channel, leaving the values as they are. Greyscale takes the red channel.</summary>
    private static void ConvertChannels(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                        Span<byte> destination, PixelFormat destinationFormat, int width)
    {
        if (sourceFormat == destinationFormat)
        {
            source[..(width * sourceFormat.BytesPerPixel())].CopyTo(destination);
            return;
        }

        if (sourceFormat.IsFloatingPoint() || destinationFormat.IsFloatingPoint())
        {
            ConvertFloating(source, sourceFormat, destination, destinationFormat, width);
            return;
        }

        bool sourceWide = sourceFormat.BytesPerChannel() == 2;
        bool destinationWide = destinationFormat.BytesPerChannel() == 2;

        if (!sourceWide && !destinationWide)
            ConvertNarrow(source, sourceFormat, destination, destinationFormat, width);
        else
            ConvertWide(source, sourceFormat, destination, destinationFormat, width, sourceWide, destinationWide);
    }

    /// <summary>
    /// Converts one row between layouts and colour spaces. Where both colour spaces are known and
    /// differ, the colour channels go through the sRGB curve on the way, decoding it into
    /// <see cref="ColorSpace.LinearSrgb"/> or encoding it into <see cref="ColorSpace.Srgb"/>.
    /// Alpha is never curved, and luminance is taken of the linear values. Where either side is
    /// <see cref="ColorSpace.Unspecified"/>, or both are the same, the values are carried across as
    /// <see cref="ConvertRow(ReadOnlySpan{byte}, PixelFormat, Span{byte}, PixelFormat, int)"/> does.
    /// </summary>
    /// <param name="source">The source pixels, at least <paramref name="width"/> of them.</param>
    /// <param name="sourceFormat">Layout of <paramref name="source"/>.</param>
    /// <param name="sourceColorSpace">What the values in <paramref name="source"/> mean.</param>
    /// <param name="destination">Where to write, with room for <paramref name="width"/> pixels.</param>
    /// <param name="destinationFormat">Layout of <paramref name="destination"/>.</param>
    /// <param name="destinationColorSpace">What the values written to <paramref name="destination"/> should mean.</param>
    /// <param name="width">Number of pixels to convert.</param>
    public static void ConvertRow(ReadOnlySpan<byte> source, PixelFormat sourceFormat, ColorSpace sourceColorSpace,
                                  Span<byte> destination, PixelFormat destinationFormat,
                                  ColorSpace destinationColorSpace, int width)
    {
        if (!NarrowsToGrey(sourceFormat, destinationFormat))
        {
            ConvertRowKeepingRed(source, sourceFormat, sourceColorSpace, destination, destinationFormat, destinationColorSpace, width);
            return;
        }

        bool curved = NeedsCurve(sourceColorSpace, destinationColorSpace);
        ConvertToGrey(source, sourceFormat, destination, destinationFormat, width,
                      decode: curved && destinationColorSpace == ColorSpace.LinearSrgb,
                      encode: curved && destinationColorSpace == ColorSpace.Srgb);
    }

    /// <summary>
    /// Converts one row as <see cref="ConvertRow(ReadOnlySpan{byte}, PixelFormat, ColorSpace, Span{byte}, PixelFormat, ColorSpace, int)"/>
    /// does, except that colour narrows to greyscale by dropping green and blue, for a greyscale layout used to store
    /// one channel of data.
    /// </summary>
    internal static void ConvertRowKeepingRed(ReadOnlySpan<byte> source, PixelFormat sourceFormat, ColorSpace sourceColorSpace,
                                              Span<byte> destination, PixelFormat destinationFormat,
                                              ColorSpace destinationColorSpace, int width)
    {
        if (NeedsCurve(sourceColorSpace, destinationColorSpace))
        {
            ConvertWithCurve(source, sourceFormat, destination, destinationFormat, width,
                             toLinear: destinationColorSpace == ColorSpace.LinearSrgb);
            return;
        }

        ConvertChannels(source, sourceFormat, destination, destinationFormat, width);
    }

    /// <summary>Whether values have to go through the sRGB curve to get from one colour space to the other.</summary>
    private static bool NeedsCurve(ColorSpace source, ColorSpace destination) =>
        source != destination && source != ColorSpace.Unspecified && destination != ColorSpace.Unspecified;

    /// <summary>Whether a conversion has to make one grey channel out of three of colour.</summary>
    private static bool NarrowsToGrey(PixelFormat source, PixelFormat destination) =>
        source.ChannelCount() >= 3 && destination.ChannelCount() is 1 or 2;

    /// <summary>Converts a row of integer colour to luminance of the same depth.</summary>
    private static void IntegerToGrey<T>(ReadOnlySpan<T> source, int sourceChannels,
                                         Span<T> destination, int destinationChannels, int width)
        where T : unmanaged, IBinaryInteger<T>, IMinMaxValue<T>
    {
        // The Rec. 709 weights in 16 bit fixed point. They add up to exactly 65536, so grey comes out as it went in.
        const uint Red = 13933, Green = 46871, Blue = 4732;

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            uint sum = (Red * uint.CreateTruncating(source[from])) +
                       (Green * uint.CreateTruncating(source[from + 1])) +
                       (Blue * uint.CreateTruncating(source[from + 2]));
            destination[to] = T.CreateTruncating((sum + 32768) >> 16);

            if (destinationChannels == 2)
                destination[to + 1] = sourceChannels == 4 ? source[from + 3] : T.MaxValue;
        }
    }

    /// <summary>
    /// Converts a row of colour to its luminance, decoding the sRGB curve before taking it or encoding the curve after
    /// where asked.
    /// </summary>
    private static void ConvertToGrey(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                      Span<byte> destination, PixelFormat destinationFormat,
                                      int width, bool decode, bool encode)
    {
        int sourceChannels = sourceFormat.ChannelCount();
        int destinationChannels = destinationFormat.ChannelCount();
        bool sourceHasAlpha = sourceFormat.HasAlpha();
        bool destinationHasAlpha = destinationFormat.HasAlpha();

        if (!decode && !encode && !sourceFormat.IsFloatingPoint() && !destinationFormat.IsFloatingPoint() &&
            sourceFormat.BytesPerChannel() == destinationFormat.BytesPerChannel())
        {
            if (sourceFormat.BytesPerChannel() == 1)
            {
                IntegerToGrey(source, sourceChannels, destination, destinationChannels, width);
            }
            else
            {
                IntegerToGrey(MemoryMarshal.Cast<byte, ushort>(source), sourceChannels,
                              MemoryMarshal.Cast<byte, ushort>(destination), destinationChannels, width);
            }

            return;
        }

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            float red = Read(source, sourceFormat, from);
            float green = Read(source, sourceFormat, from + 1);
            float blue = Read(source, sourceFormat, from + 2);
            if (decode)
            {
                red = SrgbCurve.ToLinear(red);
                green = SrgbCurve.ToLinear(green);
                blue = SrgbCurve.ToLinear(blue);
            }

            // Grey is passed through, as the weighted sum could round to something else.
            float grey = red == green && green == blue ? red : (0.2126f * red) + (0.7152f * green) + (0.0722f * blue);
            Write(destination, destinationFormat, to, encode ? SrgbCurve.ToSrgb(grey) : grey);

            if (destinationHasAlpha)
                Write(destination, destinationFormat, to + 1, sourceHasAlpha ? Read(source, sourceFormat, from + 3) : 1f);
        }
    }

    /// <summary>Converts a row, decoding or encoding the sRGB curve on the colour channels.</summary>
    private static void ConvertWithCurve(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                         Span<byte> destination, PixelFormat destinationFormat,
                                         int width, bool toLinear)
    {
        int sourceChannels = sourceFormat.ChannelCount();
        int destinationChannels = destinationFormat.ChannelCount();
        bool sourceHasAlpha = sourceFormat.HasAlpha();
        bool destinationHasAlpha = destinationFormat.HasAlpha();
        int sourceColour = sourceHasAlpha ? sourceChannels - 1 : sourceChannels;
        int destinationColour = destinationHasAlpha ? destinationChannels - 1 : destinationChannels;

        // Bytes are where the curve costs most and where it is cheapest to avoid: a byte has only
        // 256 linear values, and only 255 thresholds separate the bytes a linear value can round to.
        bool tableIn = toLinear && sourceFormat.BytesPerChannel() == 1;
        bool searchOut = !toLinear && destinationFormat.BytesPerChannel() == 1;
        ReadOnlySpan<float> decode = SrgbCurve.ByteToLinear;

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            for (int c = 0; c < destinationColour; c++)
            {
                int channel = destinationColour == sourceColour ? c
                    : sourceColour == 1 ? 0
                    : Math.Min(c, sourceColour - 1);

                if (tableIn)
                {
                    Write(destination, destinationFormat, to + c, decode[source[from + channel]]);
                    continue;
                }

                float value = Read(source, sourceFormat, from + channel);
                if (toLinear)
                    Write(destination, destinationFormat, to + c, SrgbCurve.ToLinear(value));
                else if (searchOut)
                    destination[to + c] = SrgbCurve.LinearToByte(value);
                else
                    Write(destination, destinationFormat, to + c, SrgbCurve.ToSrgb(value));
            }

            if (destinationHasAlpha)
            {
                float alpha = sourceHasAlpha ? Read(source, sourceFormat, from + sourceColour) : 1f;
                Write(destination, destinationFormat, to + destinationColour, alpha);
            }
        }
    }

    private static void ConvertNarrow(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                      Span<byte> destination, PixelFormat destinationFormat, int width)
    {
        // The handful of pairings a decoder actually asks for, each a flat loop. The general
        // path below is correct for all of them but re-decides the work on every pixel.
        if (BitConverter.IsLittleEndian)
        {
            switch (sourceFormat)
            {
                case PixelFormat.L8 when destinationFormat == PixelFormat.Rgba8:
                    GrayToRgba(source, destination, width);
                    return;

                case PixelFormat.La8 when destinationFormat == PixelFormat.Rgba8:
                    GrayAlphaToRgba(source, destination, width);
                    return;

                case PixelFormat.Rgb8 when destinationFormat == PixelFormat.Rgba8:
                    RgbToRgba(source, destination, width);
                    return;

                case PixelFormat.Rgba8 when destinationFormat == PixelFormat.Rgb8:
                    RgbaToRgb(source, destination, width);
                    return;
            }
        }

        if (sourceFormat == PixelFormat.L8 && destinationFormat == PixelFormat.Rgb8)
        {
            GrayToRgb(source, destination, width);
            return;
        }

        int sourceChannels = sourceFormat.ChannelCount();
        int destinationChannels = destinationFormat.ChannelCount();
        bool sourceHasAlpha = sourceFormat.HasAlpha();
        bool destinationHasAlpha = destinationFormat.HasAlpha();
        int sourceColour = sourceHasAlpha ? sourceChannels - 1 : sourceChannels;
        int destinationColour = destinationHasAlpha ? destinationChannels - 1 : destinationChannels;

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            if (destinationColour == sourceColour)
            {
                for (int c = 0; c < destinationColour; c++)
                    destination[to + c] = source[from + c];
            }
            else
            {
                // Only grey to colour is left, as integer colour to grey goes through ConvertToGrey.
                byte grey = source[from];
                for (int c = 0; c < destinationColour; c++)
                    destination[to + c] = grey;
            }

            if (destinationHasAlpha)
                destination[to + destinationColour] = sourceHasAlpha ? source[from + sourceColour] : (byte)255;
        }
    }

    private static void ConvertWide(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                    Span<byte> destination, PixelFormat destinationFormat,
                                    int width, bool sourceWide, bool destinationWide)
    {
        int sourceChannels = sourceFormat.ChannelCount();
        int destinationChannels = destinationFormat.ChannelCount();
        bool sourceHasAlpha = sourceFormat.HasAlpha();
        bool destinationHasAlpha = destinationFormat.HasAlpha();
        int sourceColour = sourceHasAlpha ? sourceChannels - 1 : sourceChannels;
        int destinationColour = destinationHasAlpha ? destinationChannels - 1 : destinationChannels;

        ReadOnlySpan<ushort> wideSource = sourceWide ? MemoryMarshal.Cast<byte, ushort>(source) : default;
        Span<ushort> wideDestination = destinationWide ? MemoryMarshal.Cast<byte, ushort>(destination) : default;

        // What a texture pipeline asks of every format storing more than a byte a channel, so
        // it is a flat loop rather than the general path.
        if (destinationFormat == PixelFormat.Rgba8 && sourceWide && BitConverter.IsLittleEndian &&
            sourceColour == 3)
        {
            WideToRgba(wideSource, destination, width, sourceHasAlpha);
            return;
        }

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            for (int c = 0; c < destinationColour; c++)
            {
                int channel = sourceColour == 1 ? 0 : c;
                ushort value = sourceWide ? wideSource[from + channel] : Widen(source[from + channel]);
                Write(destination, wideDestination, to + c, value, destinationWide);
            }

            if (!destinationHasAlpha)
                continue;

            ushort alpha = ushort.MaxValue;
            if (sourceHasAlpha)
                alpha = sourceWide ? wideSource[from + sourceColour] : Widen(source[from + sourceColour]);

            Write(destination, wideDestination, to + destinationColour, alpha, destinationWide);
        }
    }

    /// <summary>
    /// Packs one opaque pixel. On a little endian machine the low byte of the word is red, so a
    /// grey level multiplied by this constant lands in all three colour channels at once.
    /// </summary>
    private const uint ColourReplicate = 0x00010101;

    private const uint Opaque = 0xFF000000;

    /// <summary>Copies a grey level across three colour channels and fills in an opaque alpha.</summary>
    internal static void GrayToRgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination)[..width];
        int x = 0;

        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<uint> replicate = Vector256.Create(ColourReplicate);
            Vector256<uint> opaque = Vector256.Create(Opaque);

            for (; x <= width - 8; x += 8)
            {
                ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(source[x..]);
                Vector128<ushort> words = Vector128.WidenLower(Vector128.CreateScalar(packed).AsByte());
                (Vector128<uint> low, Vector128<uint> high) = Vector128.Widen(words);

                ((Vector256.Create(low, high) * replicate) | opaque).CopyTo(output[x..]);
            }
        }

        for (; x < width; x++)
        {
            uint grey = source[x];
            output[x] = Opaque | (grey * ColourReplicate);
        }
    }

    private static void GrayAlphaToRgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination)[..width];
        for (int x = 0; x < width; x++)
        {
            int from = x * 2;
            output[x] = ((uint)source[from + 1] << 24) | (source[from] * ColourReplicate);
        }
    }

    /// <summary>Where a three byte pixel's channels land once a fourth is made room for.</summary>
    private static ReadOnlySpan<byte> Spread =>
        [0, 1, 2, 255, 3, 4, 5, 255, 6, 7, 8, 255, 9, 10, 11, 255];

    private static void RgbToRgba(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        int x = 0;

        // Four pixels is one shuffle, named rather than reached through the portable one, which
        // answers for out of range indices and measured slower than the scalar loop.
        if (Ssse3.IsSupported)
        {
            ref byte from = ref MemoryMarshal.GetReference(source);
            ref byte to = ref MemoryMarshal.GetReference(destination);
            Vector128<byte> order = Vector128.Create(Spread);
            Vector128<uint> opaque = Vector128.Create(Opaque);

            for (; (x * 3) + 16 <= source.Length && x + 4 <= width; x += 4)
            {
                Vector128<byte> packed = Vector128.LoadUnsafe(ref from, (nuint)(x * 3));
                (Ssse3.Shuffle(packed, order).AsUInt32() | opaque).AsByte().StoreUnsafe(ref to, (nuint)(x * 4));
            }
        }

        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination)[..width];
        for (; x < width; x++)
        {
            int at = x * 3;
            output[x] = Opaque | source[at] | ((uint)source[at + 1] << 8) | ((uint)source[at + 2] << 16);
        }
    }

    private static void RgbaToRgb(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        ReadOnlySpan<uint> input = MemoryMarshal.Cast<byte, uint>(source)[..width];
        for (int x = 0; x < width; x++)
        {
            uint pixel = input[x];
            int to = x * 3;
            destination[to] = (byte)pixel;
            destination[to + 1] = (byte)(pixel >> 8);
            destination[to + 2] = (byte)(pixel >> 16);
        }
    }

    private static void GrayToRgb(ReadOnlySpan<byte> source, Span<byte> destination, int width)
    {
        for (int x = 0; x < width; x++)
        {
            byte grey = source[x];
            int to = x * 3;
            destination[to] = grey;
            destination[to + 1] = grey;
            destination[to + 2] = grey;
        }
    }

    /// <summary>
    /// Conversions with a floating point layout on one side. Everything crosses through a value
    /// where one means full intensity, and nothing applies a transfer function, so a high dynamic
    /// range image narrowed to bytes is clipped rather than tone mapped. A finite value too large for
    /// a half is stored as the largest one; infinities stay infinite.
    /// </summary>
    private static void ConvertFloating(ReadOnlySpan<byte> source, PixelFormat sourceFormat,
                                        Span<byte> destination, PixelFormat destinationFormat, int width)
    {
        int sourceChannels = sourceFormat.ChannelCount();
        int destinationChannels = destinationFormat.ChannelCount();
        bool sourceHasAlpha = sourceFormat.HasAlpha();
        bool destinationHasAlpha = destinationFormat.HasAlpha();
        int sourceColour = sourceHasAlpha ? sourceChannels - 1 : sourceChannels;
        int destinationColour = destinationHasAlpha ? destinationChannels - 1 : destinationChannels;

        // The common request, so it is a flat loop rather than the general path, which decides
        // the shape of the work again for every channel of every pixel.
        if (destinationFormat == PixelFormat.Rgba8 && BitConverter.IsLittleEndian &&
            sourceFormat is PixelFormat.RgbF32 or PixelFormat.RgbaF32)
        {
            FloatToRgba(MemoryMarshal.Cast<byte, float>(source), destination, width, sourceHasAlpha);
            return;
        }

        for (int x = 0; x < width; x++)
        {
            int from = x * sourceChannels;
            int to = x * destinationChannels;

            for (int c = 0; c < destinationColour; c++)
            {
                int channel = destinationColour == sourceColour ? c
                    : sourceColour == 1 ? 0
                    : Math.Min(c, sourceColour - 1);

                Write(destination, destinationFormat, to + c, Read(source, sourceFormat, from + channel));
            }

            if (destinationHasAlpha)
            {
                float alpha = sourceHasAlpha ? Read(source, sourceFormat, from + sourceColour) : 1f;
                Write(destination, destinationFormat, to + destinationColour, alpha);
            }
        }
    }

    /// <summary>Float colour, with or without alpha, pinned and quantised to one word a pixel.</summary>
    private static void FloatToRgba(ReadOnlySpan<float> source, Span<byte> destination, int width, bool hasAlpha)
    {
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination)[..width];
        int channels = hasAlpha ? 4 : 3;

        for (int x = 0; x < width; x++)
        {
            int at = x * channels;
            uint red = Quantise(source[at]);
            uint green = Quantise(source[at + 1]);
            uint blue = Quantise(source[at + 2]);
            uint alpha = hasAlpha ? Quantise(source[at + 3]) : 255u;

            output[x] = red | (green << 8) | (blue << 16) | (alpha << 24);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Quantise(float value) => (byte)((Math.Clamp(value, 0f, 1f) * 255f) + 0.5f);

    /// <summary>One channel as a value where one means full intensity.</summary>
    private static float Read(ReadOnlySpan<byte> source, PixelFormat format, int index) => format switch
    {
        PixelFormat.RgbF16 or PixelFormat.RgbaF16 =>
            (float)MemoryMarshal.Read<Half>(source[(index * 2)..]),
        PixelFormat.LF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF32 =>
            MemoryMarshal.Read<float>(source[(index * 4)..]),
        _ when format.BytesPerChannel() == 2 => MemoryMarshal.Read<ushort>(source[(index * 2)..]) / 65535f,
        _ => source[index] / 255f,
    };

    private static void Write(Span<byte> destination, PixelFormat format, int index, float value)
    {
        switch (format)
        {
            case PixelFormat.RgbF16 or PixelFormat.RgbaF16:
                // A finite value past the largest half would become infinity, which spreads through any later filtering.
                if (float.IsFinite(value))
                    value = Math.Clamp(value, (float)Half.MinValue, (float)Half.MaxValue);
                MemoryMarshal.Write(destination[(index * 2)..], (Half)value);
                return;

            case PixelFormat.LF32 or PixelFormat.RgbF32 or PixelFormat.RgbaF32:
                MemoryMarshal.Write(destination[(index * 4)..], value);
                return;
        }

        float clamped = Math.Clamp(value, 0f, 1f);
        if (format.BytesPerChannel() == 2)
            MemoryMarshal.Write(destination[(index * 2)..], (ushort)((clamped * 65535f) + 0.5f));
        else
            destination[index] = (byte)((clamped * 255f) + 0.5f);
    }

    /// <summary>Stretches a byte across sixteen bits by replicating it, so 0xFF maps to 0xFFFF.</summary>
    private static ushort Widen(byte value) => (ushort)((value << 8) | value);

    private static void Write(Span<byte> narrow, Span<ushort> wide, int index, ushort value, bool destinationWide)
    {
        if (destinationWide)
            wide[index] = value;
        else
            narrow[index] = Narrow(value);
    }

    /// <summary>
    /// Undoes the bit replication, rounding to the nearer byte value. The multiply and shift is
    /// exactly equivalent to the division it is defined by, checked over all 65,536 inputs.
    /// </summary>
    private static byte Narrow(ushort value) => (byte)(((value * 255) + 32895) >> 16);

    /// <summary>Sixteen bit colour, with or without alpha, narrowed to one opaque word a pixel.</summary>
    private static void WideToRgba(ReadOnlySpan<ushort> source, Span<byte> destination, int width, bool hasAlpha)
    {
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination)[..width];
        int channels = hasAlpha ? 4 : 3;

        for (int x = 0; x < width; x++)
        {
            int at = x * channels;
            uint red = Narrow(source[at]);
            uint green = Narrow(source[at + 1]);
            uint blue = Narrow(source[at + 2]);
            uint alpha = hasAlpha ? Narrow(source[at + 3]) : 255u;

            output[x] = red | (green << 8) | (blue << 16) | (alpha << 24);
        }
    }
}
