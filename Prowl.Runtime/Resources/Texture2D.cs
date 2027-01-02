// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Aperture;
using Prowl.Aperture.Processing;
using Prowl.Echo;

namespace Prowl.Runtime.Resources;


/// <summary>
/// A <see cref="Texture"/> whose image has two dimensions. Row 0 sits at V 0, so images load bottom row first.
/// </summary>
public sealed class Texture2D : Texture, ISerializable
{
    private uint _width;
    private uint _height;

    /// <summary>
    /// The levels as set of a texture the GPU holds in another format, which a readback can no longer return exactly.
    /// Holds no level the GPU has written since; those are read back.
    /// </summary>
    [NotHeld] private byte[][]? _expandedLevels;

    private protected override bool SupportsCompressed => true;

    /// <summary>The width of this <see cref="Texture2D"/>.</summary>
    public uint Width { get { EnsureLoaded(); return _width; } }

    /// <summary>The height of this <see cref="Texture2D"/>.</summary>
    public uint Height { get { EnsureLoaded(); return _height; } }

    /// <summary>
    /// Gets or sets whether this texture's colour is already multiplied by its alpha. A <see cref="RenderTexture"/> sets
    /// it on its colour textures, since what is drawn into them is blended premultiplied, and a texture made from an
    /// image sets it when the image says its alpha is premultiplied. The UI uses it to blend the texture correctly.
    /// </summary>
    public bool IsPremultiplied { get; init; }

    /// <summary>
    /// Whether this texture holds colour as linear light because its format has no sRGB form, as a high dynamic range
    /// image does. The UI uses it to encode the texture for display, which data in the same format must not be.
    /// </summary>
    public bool HoldsLinearColour { get { EnsureLoaded(); return LinearColourUnchecked; } }

    /// <summary>Whether the texture belongs to a <see cref="RenderTexture"/>, so the GPU may change its texels at any time.</summary>
    internal bool IsRenderTarget { get; init; }

    public Texture2D() : base(TextureFormat.RGBA8, false, WrapMode.Repeat) { }

    /// <summary>
    /// Creates a <see cref="Texture2D"/> with no image data. Mipmaps gives it a full mip chain to fill with
    /// <see cref="Texture.GenerateMipmaps"/> or <see cref="SetMipChain"/>, sRGB marks RGBA8 texels as colour decoded when
    /// sampled, and random write lets compute kernels write it through an image.
    /// </summary>
    public Texture2D(uint width, uint height, TextureFormat format = TextureFormat.RGBA8, bool mipmaps = false, bool srgb = false, bool randomWrite = false)
        : base(format, srgb, WrapMode.Repeat)
    {
        if (randomWrite && GraphicsFormats.IsCompressed(format))
            throw new ArgumentException($"Compute kernels cannot write the compressed format {format}.", nameof(randomWrite));
        RandomWrite = randomWrite;
        Resize(width, height, mipmaps ? FullChain(width, height) : 1);
    }

    private void Resize(uint width, uint height, uint mips)
    {
        ValidateTextureSize(width, height);
        _width = width;
        _height = height;
        _expandedLevels = null;
        Allocate(mips);
    }

    private protected override Graphite.TextureDescription Describe(uint mips)
        => Graphite.TextureDescription.Texture2D(_width, _height, mips, 1, GpuFormat, Usage);

    private protected override uint FullMipCount => FullChain(_width, _height);

    /// <summary>Sets an area of the <see cref="Texture2D"/> from a pointer, its first row at V 0.</summary>
    public unsafe void SetDataPtr(void* ptr, int rectX, int rectY, uint rectWidth, uint rectHeight)
    {
        EnsureLoaded();
        SetData(new ReadOnlySpan<byte>(ptr, (int)GraphicsFormats.DataSize(Format, rectWidth, rectHeight)), rectX, rectY, rectWidth, rectHeight);
    }

    /// <summary>Sets an area of the <see cref="Texture2D"/>, its first row at V 0.</summary>
    /// <typeparam name="T">A struct with the same format as this <see cref="Texture2D"/>'s pixels.</typeparam>
    public void SetData<T>(Memory<T> data, int rectX, int rectY, uint rectWidth, uint rectHeight) where T : unmanaged
        => SetData(MemoryMarshal.AsBytes<T>(data.Span), rectX, rectY, rectWidth, rectHeight);

    /// <summary>Sets an area of the <see cref="Texture2D"/> from bytes, its first row at V 0.</summary>
    public void SetData(ReadOnlySpan<byte> data, int rectX, int rectY, uint rectWidth, uint rectHeight)
    {
        EnsureLoaded();
        ValidateRectOperation(rectX, rectY, rectWidth, rectHeight);
        ValidateBlockAlignment(rectX, rectY, rectWidth, rectHeight);
        long required = GraphicsFormats.DataSize(Format, rectWidth, rectHeight);
        ValidateByteCapacity(data.Length, required, nameof(data));
        if (_expandedLevels != null) PatchExpanded(data[..(int)required], rectX, rectY, rectWidth, rectHeight);
        Upload(data[..(int)required], (uint)rectX, (uint)rectY, 0, rectWidth, rectHeight, 1);
    }

    /// <summary>A compressed area has to start on a block and end on one, or at the texture's edge.</summary>
    private void ValidateBlockAlignment(int rectX, int rectY, uint rectWidth, uint rectHeight)
    {
        if (!GraphicsFormats.IsCompressed(Format)) return;

        (uint blockWidth, uint blockHeight) = Graphite.FormatSizeHelpers.GetBlockDimensions(GraphicsFormats.ToPixelFormat(Format));
        bool alignedX = rectX % blockWidth == 0 && (rectWidth % blockWidth == 0 || rectX + rectWidth == _width);
        bool alignedY = rectY % blockHeight == 0 && (rectHeight % blockHeight == 0 || rectY + rectHeight == _height);
        if (!alignedX || !alignedY)
            throw new ArgumentException($"A {Format} area must start on a {blockWidth}x{blockHeight} block and end on one or at the texture's edge.");
    }

    /// <summary>Writes compressed blocks into the kept level 0, so a texture the GPU holds expanded still reads back what was set.</summary>
    private void PatchExpanded(ReadOnlySpan<byte> blocks, int rectX, int rectY, uint rectWidth, uint rectHeight)
    {
        (uint blockWidth, uint blockHeight) = Graphite.FormatSizeHelpers.GetBlockDimensions(GraphicsFormats.ToPixelFormat(Format));
        int blockBytes = (int)(GraphicsFormats.DataSize(Format, blockWidth, blockHeight));
        int levelAcross = (int)((_width + blockWidth - 1) / blockWidth);
        int across = (int)((rectWidth + blockWidth - 1) / blockWidth);
        int down = (int)((rectHeight + blockHeight - 1) / blockHeight);
        int firstX = rectX / (int)blockWidth, firstY = rectY / (int)blockHeight;
        byte[] level = _expandedLevels![0];

        for (int row = 0; row < down; row++)
            blocks.Slice(row * across * blockBytes, across * blockBytes)
                .CopyTo(level.AsSpan((((firstY + row) * levelAcross) + firstX) * blockBytes));
    }

    /// <summary>Sets the entire <see cref="Texture2D"/>, its first row at V 0.</summary>
    public void SetData<T>(Memory<T> data) where T : unmanaged
    {
        EnsureLoaded();
        SetData(data, 0, 0, Width, Height);
    }

    /// <summary>
    /// Uploads every mip level from <paramref name="levels"/>, level 0 first, each half the size of the one before. For
    /// stored mips and for data whose mips cannot come from a plain box filter, such as alpha that keeps its coverage.
    /// </summary>
    public void SetMipChain(IReadOnlyList<byte[]> levels)
    {
        EnsureLoaded();
        if (levels.Count == 0) return;
        if (MipCount != levels.Count)
            Allocate((uint)levels.Count);

        byte[][] kept = new byte[MipCount][];
        for (uint mip = 0; mip < MipCount; mip++)
        {
            uint w = MipSize(_width, mip), h = MipSize(_height, mip);
            int size = (int)GraphicsFormats.DataSize(Format, w, h);
            ValidateByteCapacity(levels[(int)mip].Length, size, nameof(levels));
            kept[mip] = levels[(int)mip].AsSpan(0, size).ToArray();
            Upload(kept[mip], 0, 0, 0, w, h, 1, mip);
        }

        _expandedLevels = ConvertsOnUpload && !IsRenderTarget ? kept : null;
    }

    private protected override void OnMipmapsGenerated()
    {
        if (_expandedLevels is { Length: > 1 }) _expandedLevels = [_expandedLevels[0]];
    }

    /// <summary>Reads the entire <see cref="Texture2D"/> back, its first row at V 0. Waits for the GPU.</summary>
    public unsafe void GetDataPtr(void* ptr)
    {
        EnsureLoaded();
        byte[] data = GetMipData(0);
        data.AsSpan().CopyTo(new Span<byte>(ptr, data.Length));
    }

    /// <summary>Reads the entire <see cref="Texture2D"/> back, its first row at V 0. Waits for the GPU, zeroes headless.</summary>
    /// <typeparam name="T">A struct with the same format as this <see cref="Texture2D"/>'s pixels.</typeparam>
    public void GetData<T>(Memory<T> data) where T : unmanaged
    {
        EnsureLoaded();
        Span<byte> target = MemoryMarshal.AsBytes(data.Span);
        ValidateByteCapacity(target.Length, GetSize(), nameof(data));
        byte[] read = GetMipData(0);
        read.AsSpan(0, Math.Min(read.Length, target.Length)).CopyTo(target);
    }

    /// <summary>Reads one mip level back, its first row at V 0. Waits for the GPU, zeroes headless.</summary>
    public byte[] GetMipData(uint mip)
    {
        EnsureLoaded();
        byte[] data = new byte[GraphicsFormats.DataSize(Format, MipSize(_width, mip), MipSize(_height, mip))];
        byte[] read = _expandedLevels != null && mip < _expandedLevels.Length ? _expandedLevels[mip] : Download(mip);
        read.AsSpan(0, Math.Min(read.Length, data.Length)).CopyTo(data);
        return data;
    }

    /// <summary>
    /// One mip level as an image at the texture's own precision, compressed blocks expanded to RGBA8, or to half floats
    /// for BC6H, its first row at V 0. Single channel formats give a grey image. A texture that is not sRGB is labelled linear, as it samples.
    /// Null for formats holding other channel layouts. Waits for the GPU.
    /// </summary>
    /// <param name="mip">The mip level to read.</param>
    /// <returns>The level, which the caller disposes, or <c>null</c>.</returns>
    public Aperture.Image? GetMipImage(uint mip = 0)
    {
        EnsureLoaded();
        int width = (int)MipSize(_width, mip), height = (int)MipSize(_height, mip);
        PixelFormat pixels = GraphicsFormats.GetDecompressedPixelFormat(Format);
        if (pixels == PixelFormat.Unknown) return null;

        byte[] data = GetMipData(mip);
        if (GraphicsFormats.IsCompressed(Format)) data = TextureDecoder.Decode(data, width, height, GraphicsFormats.ToApertureTextureFormat(Format, Srgb), pixels);
        return Aperture.Image.FromPixels(data, width, height, pixels,
            colorSpace: Srgb ? ColorSpace.Srgb : ColorSpace.LinearSrgb,
            alpha: IsPremultiplied ? AlphaMode.Premultiplied : AlphaMode.Straight, rowOrder: RowOrder.BottomFirst);
    }

    /// <summary>
    /// One mip level as RGBA8, compressed blocks expanded on the CPU and single channels repeated into grey, its first
    /// row at V 0. Wider formats are rounded to 8 bits and clipped to 0 to 1; <see cref="GetMipImage"/> keeps them whole.
    /// Null for formats holding other channel layouts. Waits for the GPU.
    /// </summary>
    /// <param name="mip">The mip level to read.</param>
    /// <param name="colour">
    /// Whether the bytes are wanted as sRGB colour. Formats wider than 8 bits hold colour as linear light, and so does any
    /// texture that <see cref="HoldsLinearColour"/>, so it is encoded when this is set. Other 8 bit and compressed
    /// textures always return what they store.
    /// </param>
    /// <returns>The texels, or <c>null</c>.</returns>
    public byte[]? GetMipRgba8(uint mip = 0, bool colour = false) => GetMipRgba8(out _, mip, colour);

    /// <inheritdoc cref="GetMipRgba8(uint, bool)"/>
    /// <param name="colorSpace">
    /// How the returned bytes hold colour, which is not always how the texture does: sRGB when it stores sRGB or
    /// <paramref name="colour"/> had its linear light encoded, otherwise linear.
    /// </param>
    /// <param name="mip">The mip level to read.</param>
    /// <param name="colour">Whether the bytes are wanted as sRGB colour, as in the other overload.</param>
    public byte[]? GetMipRgba8(out ColorSpace colorSpace, uint mip = 0, bool colour = false)
    {
        EnsureLoaded();
        colorSpace = Srgb ? ColorSpace.Srgb : ColorSpace.LinearSrgb;
        if (Format == TextureFormat.RGBA8) return GetMipData(mip);
        if (colour && LinearColourUnchecked)
        {
            colorSpace = ColorSpace.Srgb;
            return NarrowToRgba8(mip, colorSpace);
        }
        if (Format == TextureFormat.R8) return GreyFromRed(GetMipData(mip));
        if (!GraphicsFormats.IsCompressed(Format) || Format == TextureFormat.BC6H)
        {
            colorSpace = colour ? ColorSpace.Srgb : ColorSpace.LinearSrgb;
            return NarrowToRgba8(mip, colorSpace);
        }
        return Aperture.TextureDecoder.Decode(GetMipData(mip), (int)MipSize(_width, mip), (int)MipSize(_height, mip), GraphicsFormats.ToApertureTextureFormat(Format, Srgb));
    }

    private byte[]? NarrowToRgba8(uint mip, ColorSpace colorSpace)
    {
        using Aperture.Image? wide = GetMipImage(mip);
        if (wide == null) return null;

        using Aperture.Image narrow = ImageProcessor.Run(wide.RootFrame, new OutputSpecification
        {
            PixelFormat = PixelFormat.Rgba8,
            ColorSpace = colorSpace,
        });
        return narrow.RootFrame.Pixels.ToArray();
    }

    private static byte[] GreyFromRed(byte[] red)
    {
        byte[] rgba = new byte[red.Length * 4];
        for (int i = 0; i < red.Length; i++)
        {
            rgba[i * 4] = rgba[(i * 4) + 1] = rgba[(i * 4) + 2] = red[i];
            rgba[(i * 4) + 3] = 255;
        }
        return rgba;
    }

    /// <summary>Bytes needed to hold this texture's level 0, and so the size of a readback buffer.</summary>
    public int GetSize()
    {
        EnsureLoaded();
        return (int)GraphicsFormats.DataSize(Format, Width, Height);
    }

    /// <summary>Recreates this <see cref="Texture2D"/>'s image with a new size, losing the image data and keeping whether it has mips.</summary>
    public void RecreateImage(uint width, uint height)
    {
        EnsureLoaded();
        Resize(width, height, MipCount > 1 ? FullChain(width, height) : 1);
        MarkReplaced();
    }

    private void ValidateByteCapacity(long providedBytes, long requiredBytes, string paramName)
    {
        if (providedBytes < requiredBytes)
            throw new ArgumentException(
                $"Buffer holds {providedBytes} bytes but {Format} needs {requiredBytes} for this region.", paramName);
    }

    private static void ValidateTextureSize(uint width, uint height)
    {
        if (width <= 0 || width > Graphics.MaxTextureSize)
            throw new ArgumentOutOfRangeException(nameof(width), width, nameof(width) + " must be in the range (0, " + nameof(Graphics.MaxTextureSize) + "]");

        if (height <= 0 || height > Graphics.MaxTextureSize)
            throw new ArgumentOutOfRangeException(nameof(height), height, nameof(height) + " must be in the range (0, " + nameof(Graphics.MaxTextureSize) + "]");
    }

    private void ValidateRectOperation(int rectX, int rectY, uint rectWidth, uint rectHeight)
    {
        if (rectX < 0 || rectX >= Width)
            throw new ArgumentOutOfRangeException(nameof(rectX), rectX, nameof(rectX) + " must be in the range [0, " + nameof(Width) + ")");

        if (rectY < 0 || rectY >= Height)
            throw new ArgumentOutOfRangeException(nameof(rectY), rectY, nameof(rectY) + " must be in the range [0, " + nameof(Height) + ")");

        if (rectWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(rectWidth), rectWidth, nameof(rectWidth) + " must be greater than 0");

        if (rectHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(rectHeight), rectHeight, nameof(rectHeight) + " must be greater than 0");

        if (rectWidth > Width - rectX || rectHeight > Height - rectY)
            throw new ArgumentOutOfRangeException(null, "Specified area is outside of the texture's storage");
    }

    protected internal override long EstimateBytes()
        => (long)((GraphicsFormats.DataSize(FormatUnchecked, _width, _height)
            + (_expandedLevels != null ? GraphicsFormats.DataSize(UploadFormat, _width, _height) : 0))
            * (MipCountUnchecked > 1 ? 4.0 / 3.0 : 1.0));

    public void Serialize(ref EchoObject compoundTag, SerializationContext ctx)
    {
        SerializeHeader(compoundTag);
        compoundTag.Add("Width", new(Width));
        compoundTag.Add("Height", new(Height));
        compoundTag.Add("Format", new((int)Format));
        compoundTag.Add("Srgb", new(Srgb));
        compoundTag.Add("LinearColour", new(HoldsLinearColour));
        compoundTag.Add("Filter", new((int)Filter));
        compoundTag.Add("WrapU", new((int)WrapU));
        compoundTag.Add("WrapV", new((int)WrapV));
        compoundTag.Add("Anisotropy", new(Anisotropy));
        compoundTag.Add("BorderColor", new((int)BorderColor));
        EchoObject mips = EchoObject.NewList();
        for (uint mip = 0; mip < MipCount; mip++)
            mips.ListAdd(new(GetMipData(mip)));
        compoundTag.Add("Mips", mips);
    }

    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        uint width = value["Width"].UIntValue;
        uint height = value["Height"].UIntValue;
        EchoObject mips = value["Mips"];

        bool colour = value.Get("Srgb")?.BoolValue == true || value.Get("LinearColour")?.BoolValue == true;
        SetFormat((TextureFormat)value["Format"].IntValue, colour);
        Resize(width, height, (uint)Math.Max(1, mips.Count));
        DeserializeHeader(value);

        byte[][] levels = new byte[mips.Count][];
        for (int i = 0; i < levels.Length; i++)
            levels[i] = mips[i].ByteArrayValue;
        SetMipChain(levels);
        if (value.Get("GenerateMipmaps")?.BoolValue == true) GenerateMipmaps();

        SetSampling((FilterMode)(value.Get("Filter")?.IntValue ?? (int)FilterMode.Bilinear),
            (WrapMode)(value.Get("WrapU")?.IntValue ?? 0), (WrapMode)(value.Get("WrapV")?.IntValue ?? 0), WrapMode.Repeat,
            value.Get("Anisotropy")?.UIntValue ?? 0, (TextureBorderColor)(value.Get("BorderColor")?.IntValue ?? 0));
    }

    /// <summary>The same image with its rows in the other order.</summary>
    public static byte[] FlipRows(ReadOnlySpan<byte> data, int width, int height, int bytesPerPixel)
    {
        int row = width * bytesPerPixel;
        byte[] flipped = new byte[data.Length];
        for (int y = 0; y < height; y++)
            data.Slice(y * row, row).CopyTo(flipped.AsSpan((height - 1 - y) * row));
        return flipped;
    }

    #region Image loading

    /// <summary>Decodes into the layout and row order an upload wants, so no repacking follows.</summary>
    public static DecodeOptions DecodeToUploadLayout => new()
    {
        TargetPixelFormat = PixelFormat.Rgba8,
        // Image textures hold their bottom row first, so UV (0, 0) is the image's lower left as everywhere in Prowl
        RowOrder = RowOrder.BottomFirst,
        RowAlignment = 4,
    };

    /// <summary>
    /// Creates a <see cref="Texture2D"/> from a decoded image in any pixel format, its rows uploaded in the order the
    /// image holds them. With mipmaps it filters Trilinear, without Bilinear. A colour texture keeps the colour space
    /// the image states, taking it as sRGB where it states none; a data texture, such as a normal map or a mask, reads
    /// the image as stored. Colour is stored as linear light in a <paramref name="format"/> without an sRGB form, so it
    /// samples the same in any format. Every format but RGBA8 builds its mips on the CPU, and a compressed one encodes
    /// each level at <paramref name="quality"/>. The alpha is kept as the image holds it, and
    /// <see cref="IsPremultiplied"/> says whether it is premultiplied.
    /// </summary>
    /// <param name="image">The image to upload. Only its first frame is read.</param>
    /// <param name="mipmaps">Whether the texture has a full mip chain.</param>
    /// <param name="srgb">Whether the texture holds colour, decoded when sampled, rather than data.</param>
    /// <param name="format">The format to store: a compressed one, or one <see cref="GraphicsFormats.ToAperturePixelFormat"/> knows.</param>
    /// <param name="quality">How hard a compressed format searches for the best encoding.</param>
    /// <returns>The new texture.</returns>
    /// <exception cref="NotSupportedException">Images cannot be stored as <paramref name="format"/>.</exception>
    public static Texture2D FromImage(Aperture.Image image, bool mipmaps = false, bool srgb = true,
        TextureFormat format = TextureFormat.RGBA8, TextureEncodeQuality quality = TextureEncodeQuality.Balanced)
    {
        ArgumentNullException.ThrowIfNull(image);

        PixelFormat pixels = GraphicsFormats.GetDecompressedPixelFormat(format);
        if (pixels == PixelFormat.Unknown)
            throw new NotSupportedException($"An image cannot be stored as {format}.");

        ImageFrame root = image.RootFrame;
        ColorSpace stored = srgb && GraphicsFormats.SupportsSrgb(format) ? ColorSpace.Srgb : ColorSpace.LinearSrgb;
        bool premultiplied = root.Alpha == AlphaMode.Premultiplied;
        ColorSpace meaning = !srgb ? ColorSpace.LinearSrgb
                           : root.ColorSpace == ColorSpace.Unspecified ? ColorSpace.Srgb
                           : root.ColorSpace;

        // RGBA8 that already means what the texture stores goes up as it is.
        if (format == TextureFormat.RGBA8 && root.PixelFormat == PixelFormat.Rgba8 && meaning == stored)
            return Upload(root.Pixels, image.Width, image.Height, mipmaps, srgb, premultiplied);

        using Aperture.Image source = Aperture.Image.FromPixels(root.Pixels, root.Width, root.Height, root.PixelFormat,
            root.Stride, colorSpace: meaning, alpha: root.Alpha, rowOrder: root.RowOrder);

        List<ImageOperation> operations = [new ClampOperation { MaxMagnitude = GraphicsFormats.MaxMagnitude(format) }];
        if (format != TextureFormat.RGBA8 && mipmaps)
            operations.Add(new BuildMipChainOperation());
        using Aperture.Image result = ImageProcessor.Run(source, new OutputSpecification { PixelFormat = pixels, ColorSpace = stored }, operations);

        if (format == TextureFormat.RGBA8)
            return Upload(result.RootFrame.Pixels, result.Width, result.Height, mipmaps, srgb, premultiplied);

        return FromMipChain(result.Frames, srgb, format, quality);
    }

    /// <summary>Uploads RGBA8 pixels as a new texture, with mips the GPU builds when asked for.</summary>
    private static Texture2D Upload(ReadOnlySpan<byte> pixels, int width, int height, bool mipmaps, bool srgb, bool premultiplied)
    {
        Texture2D texture = new((uint)width, (uint)height, TextureFormat.RGBA8, mipmaps, srgb) { IsPremultiplied = premultiplied };
        try
        {
            texture.SetData(pixels, 0, 0, (uint)width, (uint)height);
            if (mipmaps)
            {
                texture.GenerateMipmaps();
                texture.Filter = FilterMode.Trilinear;
            }
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a <see cref="Texture2D"/> from a mip chain, one frame a level, level 0 first, and stores it as
    /// <paramref name="format"/>. An uncompressed format stores frames in the pixel format
    /// <see cref="GraphicsFormats.ToAperturePixelFormat"/> gives as they are, so colour for one without an sRGB form has to
    /// be linear already; a compressed format takes frames in any pixel format and encodes every one at
    /// <paramref name="quality"/>. With more than one level it filters Trilinear.
    /// <see cref="IsPremultiplied"/> is set when the levels say their alpha is premultiplied.
    /// </summary>
    /// <param name="levels">The levels, level 0 first, all in one pixel format.</param>
    /// <param name="srgb">Whether the texture holds colour, decoded when sampled, rather than data.</param>
    /// <param name="format">The format to store.</param>
    /// <param name="quality">How hard a compressed format searches for the best encoding.</param>
    /// <returns>The new texture.</returns>
    /// <exception cref="ArgumentException">
    /// There are no levels, they differ in pixel format, or <paramref name="format"/> is uncompressed and they are not
    /// in its pixel format.
    /// </exception>
    /// <exception cref="NotSupportedException">Images cannot be stored as <paramref name="format"/>.</exception>
    public static Texture2D FromMipChain(IReadOnlyList<ImageFrame> levels, bool srgb, TextureFormat format,
        TextureEncodeQuality quality = TextureEncodeQuality.Balanced)
    {
        ArgumentNullException.ThrowIfNull(levels);
        if (levels.Count == 0)
            throw new ArgumentException("A mip chain needs at least one level.", nameof(levels));

        PixelFormat source = levels[0].PixelFormat;
        foreach (ImageFrame level in levels)
        {
            if (level.PixelFormat != source)
                throw new ArgumentException("Every level of a mip chain needs the same pixel format.", nameof(levels));
        }

        bool compressed = GraphicsFormats.IsCompressed(format);
        PixelFormat needed = compressed ? source : GraphicsFormats.ToAperturePixelFormat(format);
        if (needed == PixelFormat.Unknown)
            throw new NotSupportedException($"A mip chain cannot be stored as {format}.");
        if (source != needed)
            throw new ArgumentException($"{format} stores {needed} levels, not {source}.", nameof(levels));

        Texture2D texture = new((uint)levels[0].Width, (uint)levels[0].Height, format, false, srgb)
        {
            IsPremultiplied = levels[0].Alpha == AlphaMode.Premultiplied,
        };
        try
        {
            TextureEncodeOptions options = new() { Quality = quality };
            byte[][] stored = new byte[levels.Count][];

            for (int mip = 0; mip < levels.Count; mip++)
            {
                ImageFrame level = levels[mip];
                if (compressed)
                {
                    stored[mip] = TextureEncoder.Encode(level, GraphicsFormats.ToApertureTextureFormat(format, srgb), options);
                }
                else
                {
                    int row = level.Width * source.BytesPerPixel();
                    stored[mip] = new byte[row * level.Height];
                    level.CopyTo(stored[mip], row);
                }
            }

            texture.SetMipChain(stored);
            if (levels.Count > 1) texture.Filter = FilterMode.Trilinear;
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a <see cref="Texture2D"/> by decoding an image from a <see cref="Stream"/>: RGBA16Float for a high dynamic
    /// range image, which keeps values past 1, and RGBA8 for any other.
    /// </summary>
    public static Texture2D FromStream(Stream stream, bool mipmaps = false, bool srgb = true)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using MemoryStream buffer = new();
        stream.CopyTo(buffer);
        ReadOnlySpan<byte> data = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);

        ImageInfo info = Aperture.Image.Identify(data);
        using Aperture.Image image = Aperture.Image.Load(data, DecodeOptionsFor(info));
        return FromImage(image, mipmaps, srgb, FormatFor(info));
    }

    /// <summary>
    /// Creates a <see cref="Texture2D"/> by decoding an image file: RGBA16Float for a high dynamic range image, which
    /// keeps values past 1, and RGBA8 for any other.
    /// </summary>
    public static Texture2D FromFile(string file, bool mipmaps = false, bool srgb = true)
    {
        ImageInfo info = Aperture.Image.Identify(file);
        using Aperture.Image image = Aperture.Image.Load(file, DecodeOptionsFor(info));
        return FromImage(image, mipmaps, srgb, FormatFor(info));
    }

    private static TextureFormat FormatFor(ImageInfo info) => info.IsHdr ? TextureFormat.RGBA16Float : TextureFormat.RGBA8;

    /// <summary>Decodes 8 bit images straight to the upload layout, and wider ones as stored so any conversion starts from full precision.</summary>
    private static DecodeOptions DecodeOptionsFor(ImageInfo info)
    {
        DecodeOptions options = DecodeToUploadLayout;
        if (info.PreferredPixelFormat.BytesPerChannel() > 1)
            options.TargetPixelFormat = PixelFormat.Unknown;
        return options;
    }

    /// <summary>
    /// Get the shared instance of a default embedded texture. Returns the same GPU
    /// texture across the whole app callers that need a unique mutable copy should
    /// call <see cref="FromImage"/>/<see cref="FromStream"/> directly.
    /// </summary>
    public static Texture2D LoadDefault(DefaultTexture texture) => BuiltInAssets.Load<Texture2D>(BuiltInAssets.GuidFor(texture));

    /// <summary>The built-in texture without loading it, for code that runs while another asset loads.</summary>
    internal static Texture2D GetDefault(DefaultTexture texture) => AssetDatabase.Get<Texture2D>(BuiltInAssets.GuidFor(texture))!;

    /// <summary>
    /// Raw load of a default embedded texture invoked by <see cref="BuiltInAssets"/>
    /// on first cache miss. Public callers should use <see cref="LoadDefault"/>.
    /// </summary>
    internal static Texture2D ParseDefault(DefaultTexture texture)
    {
        (string fileName, bool srgb) = texture switch
        {
            DefaultTexture.White => ("default_white.png", true),
            DefaultTexture.Gray18 => ("default_gray18.png", false),
            DefaultTexture.Normal => ("default_normal.png", false),
            DefaultTexture.Emission => ("default_emission.png", true),
            DefaultTexture.Grid => ("grid.png", true),
            DefaultTexture.UIPanel => ("UI_Panel.png", true),
            DefaultTexture.Handle => ("handle_ui.png", true),
            DefaultTexture.Noise => ("noise.png", false),
            DefaultTexture.IconCamera => ("icon_camera.png", true),
            DefaultTexture.IconLight => ("icon_light.png", true),
            _ => throw new ArgumentException($"Unknown default texture: {texture}")
        };

        using Stream stream = EmbeddedResources.GetStream($"Assets/Defaults/{fileName}");
        Texture2D result = FromStream(stream, true, srgb);
        if (texture == DefaultTexture.Grid) result.Filter = FilterMode.Point;
        return result;
    }

    #endregion
}
