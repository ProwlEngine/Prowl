// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Aperture.Processing;

/// <summary>Runs image operations on an image. Safe to call from several threads at once.</summary>
public static class ImageProcessor
{
    /// <summary>
    /// Runs operations on every surface of an image, the full-size frame of each array slice or cube face, and stores
    /// the results as asked. The operations run in order, a <see cref="BuildMipChainOperation"/> last. Mips already in
    /// the source are dropped. Everything is checked before any pixel is touched.
    /// </summary>
    /// <param name="source">The image to process. Left untouched.</param>
    /// <param name="output">How to store the result. A new one with nothing set stores it as the source is.</param>
    /// <param name="operations">What to do to it, in order, if anything. Read once, when the call starts.</param>
    /// <returns>
    /// A new image, which the caller disposes, with one frame per surface or, with mips, one per surface and level,
    /// ordered surface by surface with level zero first.
    /// </returns>
    /// <exception cref="NotSupportedException">The image is animated, or holds several images for one surface, as a multi-entry icon does.</exception>
    /// <exception cref="InvalidOperationException">
    /// An operation or <paramref name="output"/> needs a colour space or alpha mode the image does not state, normals are read from or
    /// stored as sRGB, or, with no <see cref="OutputSpecification.PixelFormat"/>, the operations give the image colour or
    /// alpha its own format cannot hold.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">An operation or <paramref name="output"/> has an invalid parameter.</exception>
    /// <exception cref="ArgumentException">
    /// An operation is <c>null</c>, or a <see cref="BuildMipChainOperation"/> is not the last.
    /// </exception>
    public static Image Run(Image source, OutputSpecification output, params IEnumerable<ImageOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(operations);

        // A copy, so a caller's list changing during the run cannot change what was checked.
        ImageOperation[] pipeline = [.. operations];

        ImageFrame[] surfaces = SurfacesOf(source);
        return RunSurfaces(surfaces, [.. surfaces.Select(surface => surface.ArraySlice)], output, pipeline, source.Metadata);
    }

    /// <summary>
    /// Runs operations on a single frame, read in place, as a one-surface image, and stores the result as asked. The
    /// operations run in order, a <see cref="BuildMipChainOperation"/> last. Everything is checked before any pixel is
    /// touched.
    /// </summary>
    /// <param name="source">The frame to process, such as an image's <see cref="Image.RootFrame"/>. Left untouched.</param>
    /// <param name="output">How to store the result. A new one with nothing set stores it as the source is.</param>
    /// <param name="operations">What to do to it, in order, if anything. Read once, when the call starts.</param>
    /// <returns>
    /// A new image, which the caller disposes, with one frame or, with mips, one per level, level zero first. It has
    /// no metadata.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An operation or <paramref name="output"/> needs a colour space or alpha mode the frame does not state, normals are read from or
    /// stored as sRGB, or, with no <see cref="OutputSpecification.PixelFormat"/>, the operations give the frame colour or
    /// alpha its own format cannot hold.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">An operation or <paramref name="output"/> has an invalid parameter.</exception>
    /// <exception cref="ArgumentException">
    /// An operation is <c>null</c>, or a <see cref="BuildMipChainOperation"/> is not the last.
    /// </exception>
    public static Image Run(ImageFrame source, OutputSpecification output, params IEnumerable<ImageOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(operations);

        ImageOperation[] pipeline = [.. operations];
        return RunSurfaces([source], [0], output, pipeline, ImageMetadata.Empty);
    }

    /// <summary>Plans the operations, then runs them on every surface, giving each result the matching array slice.</summary>
    private static Image RunSurfaces(ImageFrame[] surfaces, int[] slices, OutputSpecification specification, ImageOperation[] pipeline,
                                     ImageMetadata metadata)
    {
        // Every frame of an image shares one pixel format, and its labels.
        WorkingSurfaceInfo first = InfoOf(surfaces[0]);
        WorkingSurfaceInfo result = Plan(first, pipeline);

        OutputSpecification output = specification.Resolve(surfaces[0], result);
        ByteMipChain.Work? fast = ByteMipChain.Match(pipeline, first, surfaces[0].PixelFormat, output);

        List<ImageFrame> frames = [];
        try
        {
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (fast is ByteMipChain.Work work)
                    AddBytes(frames, surfaces[i], slices[i], work, output);
                else
                    AddProcessed(frames, surfaces[i], slices[i], InfoOf(surfaces[i]), pipeline, output);
            }

            return Assemble(metadata, frames, output, pipeline is [.., BuildMipChainOperation]);
        }
        catch
        {
            foreach (ImageFrame frame in frames)
                frame.Release();
            throw;
        }
    }

    /// <summary>The full-size frame of every array slice, in slice order.</summary>
    private static ImageFrame[] SurfacesOf(Image source)
    {
        if (source.IsAnimated)
            throw new NotSupportedException("Animated images cannot be processed: their frames are partial and offset on a canvas.");

        ImageFrame[] surfaces = [.. source.Frames.Where(frame => frame.MipLevel == 0).OrderBy(frame => frame.ArraySlice)];
        for (int i = 1; i < surfaces.Length; i++)
        {
            if (surfaces[i].ArraySlice == surfaces[i - 1].ArraySlice)
                throw new NotSupportedException("The image holds several pictures for one surface, as a multi-entry icon does. Process them one at a time.");
        }

        if (surfaces.Length == 0)
            throw new NotSupportedException("The image has no full-size frame to process.");

        return surfaces;
    }

    /// <summary>The working description of one frame of the source.</summary>
    internal static WorkingSurfaceInfo InfoOf(ImageFrame frame) =>
        // Opaque pixels are straight whatever the frame says.
        new(frame.Width, frame.Height, frame.ColorSpace, frame.PixelFormat.HasAlpha() ? frame.Alpha : AlphaMode.Straight, frame.RowOrder)
        {
            HasColor = frame.PixelFormat.ChannelCount() >= 3,
            HasAlpha = frame.PixelFormat.HasAlpha(),
            Unbounded = frame.PixelFormat.IsFloatingPoint(),
        };

    /// <summary>Checks the order of the operations and runs every operation's planning step, before any pixels move.</summary>
    internal static WorkingSurfaceInfo Plan(WorkingSurfaceInfo info, ImageOperation[] operations)
    {
        for (int i = 0; i < operations.Length; i++)
        {
            ImageOperation operation = operations[i] ?? throw new ArgumentException("An operation cannot be null.", nameof(operations));

            // Every operation turns one surface into one; a mip chain turns it into many, so nothing can follow it.
            if (operation is BuildMipChainOperation && i != operations.Length - 1)
                throw new ArgumentException("A mip chain must be the last operation.", nameof(operations));

            info = operation.GetOutputInfo(InputFor(operation, info));
        }

        return info;
    }

    /// <summary>What an operation is given: the surface as it is, or converted to what the operation asks for.</summary>
    internal static WorkingSurfaceInfo InputFor(ImageOperation operation, WorkingSurfaceInfo info)
    {
        WorkingSurfaceInfo wanted = operation.GetInputInfo(info);
        if (wanted == info)
            return info;

        if (wanted != info with { Alpha = wanted.Alpha })
            throw new NotSupportedException($"{operation.GetType().Name} asks for a surface that differs in more than its alpha mode, which cannot be converted.");

        return WithAlpha(info, wanted.Alpha);
    }

    /// <summary>A surface once its alpha mode is converted.</summary>
    private static WorkingSurfaceInfo WithAlpha(WorkingSurfaceInfo info, AlphaMode alpha) =>
        // Dividing by alpha takes colour stored brighter than its alpha past one.
        info with { Alpha = alpha, Unbounded = info.Unbounded || alpha == AlphaMode.Straight };

    /// <summary>Multiplies or divides the colour of a surface by its alpha, as light.</summary>
    private static void ConvertAlpha(WorkingSurface surface, AlphaMode alpha)
    {
        bool premultiply = alpha == AlphaMode.Premultiplied;
        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y => AlphaConverter.ConvertRow(surface.GetRow(y), premultiply));
        surface.Info = WithAlpha(surface.Info, alpha);
    }

    /// <summary>Adds the levels of an eight-bit surface, processed without leaving bytes.</summary>
    private static void AddBytes(List<ImageFrame> frames, ImageFrame surface, int slice, ByteMipChain.Work work, OutputSpecification output)
    {
        List<(byte[] Pixels, int Width, int Height)> levels = ByteMipChain.Build(surface, work.Mips, output.ColorSpace, work.Normals, output.PixelFormat);
        int channels = output.PixelFormat.BytesPerPixel();

        for (int level = 0; level < levels.Count; level++)
        {
            (byte[] pixels, int width, int height) = levels[level];
            if (output.RowOrder != surface.RowOrder)
                ReverseRows(pixels, width * channels, height);

            frames.Add(new ImageFrame(pixels, width * height * channels, width, height, width * channels, output.PixelFormat, pooled: true)
            {
                ColorSpace = output.ColorSpace,
                Alpha = output.Alpha,
                RowOrder = output.RowOrder,
                MipLevel = level,
                ArraySlice = slice,
            });
        }
    }

    /// <summary>Swaps the first row with the last, and so on inwards.</summary>
    private static void ReverseRows(byte[] pixels, int stride, int height)
    {
        byte[] held = BufferPool.Bytes.Rent(stride);
        for (int top = 0, bottom = height - 1; top < bottom; top++, bottom--)
        {
            Span<byte> first = pixels.AsSpan(top * stride, stride), last = pixels.AsSpan(bottom * stride, stride);
            first.CopyTo(held);
            last.CopyTo(first);
            held.AsSpan(0, stride).CopyTo(last);
        }

        BufferPool.Bytes.Return(held);
    }

    /// <summary>Adds one surface run through the operations and mip chain in the float working format.</summary>
    private static void AddProcessed(List<ImageFrame> frames, ImageFrame surface, int slice, WorkingSurfaceInfo info,
                                     ImageOperation[] operations, OutputSpecification output)
    {
        // Cropping first needs only the pixels it keeps, so many small pieces of a large image stay cheap to cut.
        CropOperation? crop = operations is [CropOperation { Pads: false } first, ..] ? first : null;
        WorkingSurface current = ToWorking(surface, info, crop);
        try
        {
            foreach (ImageOperation operation in crop is null ? operations : operations[1..])
            {
                AlphaMode wanted = InputFor(operation, current.Info).Alpha;
                if (wanted != current.Info.Alpha)
                    ConvertAlpha(current, wanted);

                // The mip chain comes last, and each of its levels is stored as it is made, below.
                if (operation is BuildMipChainOperation)
                    break;

                WorkingSurfaceInfo next = operation.GetOutputInfo(current.Info);
                if (operation.CanSkip(current.Info))
                {
                    current.Info = next;
                    continue;
                }

                if (operation is IInPlaceOperation inPlace)
                {
                    inPlace.Execute(current);
                    current.Info = next;
                    continue;
                }

                WorkingSurface destination = WorkingSurface.Create(next);
                try
                {
                    ((ITransferOperation)operation).Execute(current, destination);
                }
                catch
                {
                    destination.Dispose();
                    throw;
                }

                current.Dispose();
                current = destination;
            }

            if (operations is not [.., BuildMipChainOperation mips])
            {
                frames.Add(FromWorking(current, output, 0, slice));
                return;
            }

            // Levels are averaged with alpha as it will be stored, so that the smaller ones filter the way the first does.
            // Keeping coverage works on straight alpha, which each level is then converted from as it is stored.
            if (mips.CoverageCutoff is null && current.Info.HasAlpha && current.Info.Alpha != output.Alpha)
                ConvertAlpha(current, output.Alpha);

            NormalEncoding? normals = current.Info.Normals;
            float coverage = mips.CoverageCutoff is float cutoff ? Resampling.Coverage(current, cutoff, 1f) : 0f;
            frames.Add(FromWorking(current, output, 0, slice));

            for (int level = 1; current.Width > 1 || current.Height > 1; level++)
            {
                (int width, int height) = Resampling.HalfSize(current.Width, current.Height);
                WorkingSurface next = WorkingSurface.Create(current.Info with { Width = width, Height = height });
                if (mips.Filter == MipmapFilter.Lanczos)
                {
                    // Mips average stored colour without weighting it by alpha, whichever the filter.
                    Resampling.Resize(current, next, ResizeFilter.Lanczos, weightByAlpha: false);
                }
                else
                {
                    Resampling.Halve(current, next);
                }

                current.Dispose();
                current = next;

                if (normals is NormalEncoding encoding)
                    Resampling.Renormalize(current, encoding);
                if (mips.CoverageCutoff is float limit)
                    Resampling.KeepCoverage(current, limit, coverage);

                frames.Add(FromWorking(current, output, level, slice));
            }
        }
        finally
        {
            current.Dispose();
        }
    }

    /// <summary>
    /// Converts a frame, or only the part of it inside <paramref name="crop"/>, into the working format, removing the
    /// sRGB curve when the frame has one.
    /// </summary>
    private static WorkingSurface ToWorking(ImageFrame frame, WorkingSurfaceInfo info, CropOperation? crop)
    {
        WorkingSurface surface = WorkingSurface.Create(crop?.GetOutputInfo(info) ?? info);
        PixelFormat format = frame.PixelFormat;
        ColorSpace from = info.ColorSpace;
        ColorSpace to = from == ColorSpace.Srgb ? ColorSpace.LinearSrgb : from;
        Memory<byte> pixels = frame.PixelMemory;
        int stride = frame.Stride, width = surface.Width;
        int start = crop is null ? 0 : (crop.FirstRow(info.RowOrder) * stride) + (crop.Left * format.BytesPerPixel());
        int rowBytes = width * format.BytesPerPixel();
        float[] buffer = surface.Buffer;

        WorkingSurface.ForEachRow(surface.Height, surface.IsLarge, y =>
        {
            Span<byte> row = MemoryMarshal.AsBytes(buffer.AsSpan(y * width * 4, width * 4));
            PixelConverter.ConvertRow(pixels.Span.Slice(start + (y * stride), rowBytes), format, from, row, PixelFormat.RgbaF32, to, width);
        });

        return surface;
    }

    /// <summary>Stores a working surface as a new frame, laid out as <paramref name="output"/> says.</summary>
    private static ImageFrame FromWorking(WorkingSurface surface, OutputSpecification output, int mipLevel, int arraySlice)
    {
        WorkingSurfaceInfo info = surface.Info;
        PixelFormat format = output.PixelFormat;
        ColorSpace to = output.ColorSpace;
        ColorSpace from = to == ColorSpace.Srgb ? ColorSpace.LinearSrgb : to;
        int width = surface.Width, height = surface.Height;
        int stride = width * format.BytesPerPixel();
        byte[] pixels = BufferPool.Bytes.Rent(stride * height);
        bool changesAlpha = output.ChangesAlpha(info), reversed = output.RowOrder != info.RowOrder;

        WorkingSurface.ForEachRow(height, surface.IsLarge, y =>
        {
            Span<byte> stored = pixels.AsSpan((reversed ? height - 1 - y : y) * stride, stride);
            if (!changesAlpha)
            {
                PixelConverter.ConvertRowKeepingRed(MemoryMarshal.AsBytes(surface.GetRow(y)), PixelFormat.RgbaF32, from, stored, format, to, width);
                return;
            }

            // Converted in a copy, as the next mip level is made from the surface.
            float[] buffer = BufferPool.Floats.Rent(width * 4);
            Span<float> row = buffer.AsSpan(0, width * 4);
            surface.GetRow(y).CopyTo(row);
            if (info.Alpha == AlphaMode.Premultiplied)
                AlphaConverter.ConvertRow(row, premultiply: false);
            if (output.Alpha == AlphaMode.Premultiplied && output.BlendSpace == ColorSpace.Srgb)
                AlphaConverter.PremultiplyRowAsSrgb(row);
            else if (output.Alpha == AlphaMode.Premultiplied)
                AlphaConverter.ConvertRow(row, premultiply: true);

            PixelConverter.ConvertRowKeepingRed(MemoryMarshal.AsBytes(row), PixelFormat.RgbaF32, from, stored, format, to, width);
            BufferPool.Floats.Return(buffer);
        });

        return new ImageFrame(pixels, stride * height, width, height, stride, format, pooled: true)
        {
            ColorSpace = output.ColorSpace,
            Alpha = output.Alpha,
            RowOrder = output.RowOrder,
            MipLevel = mipLevel,
            ArraySlice = arraySlice,
        };
    }

    /// <summary>Wraps the finished frames in an image, the first frame giving its size.</summary>
    private static Image Assemble(ImageMetadata metadata, List<ImageFrame> frames, OutputSpecification output, bool mips)
    {
        PixelFormat format = output.PixelFormat;
        ImageFrame first = frames[0];
        int levels = mips ? frames.Count(frame => frame.ArraySlice == first.ArraySlice) : 1;

        return new Image
        {
            Format = ImageFormat.Unknown,
            Width = first.Width,
            Height = first.Height,
            PixelFormat = format,
            ColorSpace = output.ColorSpace,
            Alpha = output.Alpha,
            RowOrder = output.RowOrder,
            Frames = [.. frames],
            Metadata = metadata,
            Info = new ImageInfo
            {
                Format = ImageFormat.Unknown,
                Width = first.Width,
                Height = first.Height,
                ColorSpace = output.ColorSpace,
                Alpha = output.Alpha,
                BitsPerChannel = format.BytesPerChannel() * 8,
                Channels = format.ChannelCount(),
                HasAlpha = format.HasAlpha(),
                IsHdr = format.IsFloatingPoint(),
                ColorModel = format.ChannelCount() <= 2 ? ColorModel.Grayscale : ColorModel.Rgb,
                PreferredPixelFormat = format,
                FrameCount = frames.Count,
                MipmapCount = levels,
            },
        };
    }
}
