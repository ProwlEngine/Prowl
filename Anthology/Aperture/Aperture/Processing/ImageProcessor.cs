// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.InteropServices;

namespace Prowl.Aperture.Processing;

/// <summary>Runs image operations on an image. Safe to call from several threads at once.</summary>
public static class ImageProcessor
{
    /// <summary>
    /// Runs operations on every surface of an image: the full-size frame of each array slice or cube face. The
    /// operations run in order, and end with an optional <see cref="BuildMipChainOperation"/>, then an optional
    /// <see cref="ConvertPixelFormatOperation"/>. Mips already in the source are dropped. Every operation is checked before
    /// any pixel is touched.
    /// </summary>
    /// <param name="source">The image to process. Left untouched.</param>
    /// <param name="operations">What to do to it, in order. Read once, when the call starts.</param>
    /// <returns>
    /// A new image, which the caller disposes, with one frame per surface or, with mips, one per surface and level,
    /// ordered surface by surface with level zero first.
    /// </returns>
    /// <exception cref="NotSupportedException">The image is animated, or holds several images for one surface, as a multi-entry icon does.</exception>
    /// <exception cref="InvalidOperationException">
    /// An operation needs a colour space or alpha mode the image does not state, or, with no
    /// <see cref="ConvertPixelFormatOperation"/>, the operations give the image colour or alpha its own format cannot hold.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">An operation has an invalid parameter.</exception>
    /// <exception cref="ArgumentException">
    /// An operation is <c>null</c>, a <see cref="ConvertPixelFormatOperation"/> is not the last operation, or a
    /// <see cref="BuildMipChainOperation"/> is followed by anything else.
    /// </exception>
    public static Image Run(Image source, IEnumerable<ImageOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(operations);

        // A copy, so a caller's list changing during the run cannot change what was checked.
        ImageOperation[] pipeline = [.. operations];

        ImageFrame[] surfaces = SurfacesOf(source);
        return RunSurfaces(surfaces, [.. surfaces.Select(surface => surface.ArraySlice)], pipeline, source.Metadata);
    }

    /// <summary>
    /// Runs operations on a single frame, read in place, as a one-surface image. The operations run in order, and end
    /// with an optional <see cref="BuildMipChainOperation"/>, then an optional <see cref="ConvertPixelFormatOperation"/>.
    /// Every operation is checked before any pixel is touched.
    /// </summary>
    /// <param name="source">The frame to process, such as an image's <see cref="Image.RootFrame"/>. Left untouched.</param>
    /// <param name="operations">What to do to it, in order. Read once, when the call starts.</param>
    /// <returns>
    /// A new image, which the caller disposes, with one frame or, with mips, one per level, level zero first. It has
    /// no metadata.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// An operation needs a colour space or alpha mode the frame does not state, or, with no
    /// <see cref="ConvertPixelFormatOperation"/>, the operations give the frame colour or alpha its own format cannot hold.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">An operation has an invalid parameter.</exception>
    /// <exception cref="ArgumentException">
    /// An operation is <c>null</c>, a <see cref="ConvertPixelFormatOperation"/> is not the last operation, or a
    /// <see cref="BuildMipChainOperation"/> is followed by anything else.
    /// </exception>
    public static Image Run(ImageFrame source, IEnumerable<ImageOperation> operations)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(operations);

        ImageOperation[] pipeline = [.. operations];
        return RunSurfaces([source], [0], pipeline, ImageMetadata.Empty);
    }

    /// <summary>Plans the operations, then runs them on every surface, giving each result the matching array slice.</summary>
    private static Image RunSurfaces(ImageFrame[] surfaces, int[] slices, ImageOperation[] pipeline, ImageMetadata metadata)
    {
        // Every frame of an image shares one pixel format.
        PixelFormat format = surfaces[0].PixelFormat;
        WorkingSurfaceInfo first = InfoOf(surfaces[0]);
        WorkingSurfaceInfo result = Plan(first, pipeline);

        ByteMipChain.Work? fast = ByteMipChain.Match(pipeline, first, format);
        PixelFormat output = pipeline is [.., ConvertPixelFormatOperation convert] ? convert.Format : SourceFormatFor(result, format);

        List<ImageFrame> frames = [];
        try
        {
            for (int i = 0; i < surfaces.Length; i++)
            {
                if (fast is ByteMipChain.Work work)
                    AddBytes(frames, surfaces[i], slices[i], work, result, output);
                else
                    AddProcessed(frames, surfaces[i], slices[i], InfoOf(surfaces[i]), pipeline, output);
            }

            return Assemble(metadata, frames, output, result, MipChainOf(pipeline) is not null);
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
    private static WorkingSurfaceInfo InfoOf(ImageFrame frame) =>
        new(frame.Width, frame.Height, frame.ColorSpace, frame.Alpha, frame.RowOrder)
        {
            HasColor = frame.PixelFormat.ChannelCount() >= 3,
            HasAlpha = frame.PixelFormat.HasAlpha(),
            Unbounded = frame.PixelFormat.IsFloatingPoint(),
        };

    /// <summary>The source's format, once it is known to hold every channel the result needs.</summary>
    private static PixelFormat SourceFormatFor(WorkingSurfaceInfo result, PixelFormat format)
    {
        string? lost = result.HasColor && format.ChannelCount() < 3 ? "colour"
                     : result.HasAlpha && !format.HasAlpha() ? "alpha"
                     : null;

        if (lost is not null)
            throw new InvalidOperationException($"The operations give the image {lost}, which its own format, {format}, cannot hold. End them with a {nameof(ConvertPixelFormatOperation)} that can.");

        return format;
    }

    /// <summary>Checks the order of the operations and runs every operation's planning step, before any pixels move.</summary>
    private static WorkingSurfaceInfo Plan(WorkingSurfaceInfo info, ImageOperation[] operations)
    {
        for (int i = 0; i < operations.Length; i++)
        {
            ImageOperation operation = operations[i] ?? throw new ArgumentException("An operation cannot be null.", nameof(operations));

            // Every operation turns one surface into one; a mip chain turns it into many, so only storing them can
            // follow it.
            bool last = i == operations.Length - 1;
            if (operation is ConvertPixelFormatOperation && !last)
                throw new ArgumentException("A pixel format must be the last operation.", nameof(operations));
            if (operation is BuildMipChainOperation && !last && operations[i + 1] is not ConvertPixelFormatOperation)
                throw new ArgumentException("A mip chain can only be followed by a pixel format.", nameof(operations));

            info = operation.GetOutputInfo(info);
        }

        return info;
    }

    /// <summary>The mip chain the operations build, or <c>null</c> when they build none.</summary>
    private static BuildMipChainOperation? MipChainOf(ImageOperation[] operations) => operations switch
    {
        [.., BuildMipChainOperation mips] => mips,
        [.., BuildMipChainOperation mips, ConvertPixelFormatOperation] => mips,
        _ => null,
    };

    /// <summary>Adds the levels of an eight-bit surface, processed without leaving bytes.</summary>
    private static void AddBytes(List<ImageFrame> frames, ImageFrame surface, int slice, ByteMipChain.Work work, WorkingSurfaceInfo info,
                                 PixelFormat output)
    {
        List<(byte[] Pixels, int Width, int Height)> levels = ByteMipChain.Build(surface, work.Mips, info.ColorSpace, work.Normals, output);
        int channels = output.BytesPerPixel();

        for (int level = 0; level < levels.Count; level++)
        {
            (byte[] pixels, int width, int height) = levels[level];
            frames.Add(new ImageFrame(pixels, width * height * channels, width, height, width * channels, output, pooled: true)
            {
                ColorSpace = info.ColorSpace,
                Alpha = info.Alpha,
                RowOrder = info.RowOrder,
                MipLevel = level,
                ArraySlice = slice,
            });
        }
    }

    /// <summary>Adds one surface run through the operations and mip chain in the float working format.</summary>
    private static void AddProcessed(List<ImageFrame> frames, ImageFrame surface, int slice, WorkingSurfaceInfo info,
                                     ImageOperation[] operations, PixelFormat output)
    {
        WorkingSurface current = ToWorking(surface, info);
        try
        {
            BuildMipChainOperation? mips = MipChainOf(operations);
            foreach (ImageOperation operation in operations)
            {
                // The mip chain and pixel format come last, and work on the frames as they are stored, below.
                if (operation is BuildMipChainOperation or ConvertPixelFormatOperation)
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

            if (mips is null)
            {
                frames.Add(FromWorking(current, output, 0, slice));
                return;
            }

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

    /// <summary>Converts a frame into the working format, removing the sRGB curve when the frame has one.</summary>
    private static WorkingSurface ToWorking(ImageFrame frame, WorkingSurfaceInfo info)
    {
        WorkingSurface surface = WorkingSurface.Create(info);
        PixelFormat format = frame.PixelFormat;
        ColorSpace from = info.ColorSpace;
        ColorSpace to = from == ColorSpace.Srgb ? ColorSpace.LinearSrgb : from;
        Memory<byte> pixels = frame.PixelMemory;
        int stride = frame.Stride, width = frame.Width;
        float[] buffer = surface.Buffer;

        WorkingSurface.ForEachRow(frame.Height, surface.IsLarge, y =>
        {
            Span<byte> row = MemoryMarshal.AsBytes(buffer.AsSpan(y * width * 4, width * 4));
            PixelConverter.ConvertRow(pixels.Span.Slice(y * stride, stride), format, from, row, PixelFormat.RgbaF32, to, width);
        });

        return surface;
    }

    /// <summary>Converts a working surface into a new frame in the output format, putting back the sRGB curve when it is labelled sRGB.</summary>
    private static ImageFrame FromWorking(WorkingSurface surface, PixelFormat format, int mipLevel, int arraySlice)
    {
        WorkingSurfaceInfo info = surface.Info;
        ColorSpace to = info.ColorSpace;
        ColorSpace from = to == ColorSpace.Srgb ? ColorSpace.LinearSrgb : to;
        int width = surface.Width, height = surface.Height;
        int stride = width * format.BytesPerPixel();
        byte[] pixels = BufferPool.Bytes.Rent(stride * height);
        float[] buffer = surface.Buffer;

        WorkingSurface.ForEachRow(height, surface.IsLarge, y =>
        {
            ReadOnlySpan<byte> row = MemoryMarshal.AsBytes(buffer.AsSpan(y * width * 4, width * 4));
            PixelConverter.ConvertRow(row, PixelFormat.RgbaF32, from, pixels.AsSpan(y * stride, stride), format, to, width);
        });

        return new ImageFrame(pixels, stride * height, width, height, stride, format, pooled: true)
        {
            ColorSpace = info.ColorSpace,
            Alpha = info.Alpha,
            RowOrder = info.RowOrder,
            MipLevel = mipLevel,
            ArraySlice = arraySlice,
        };
    }

    /// <summary>Wraps the finished frames in an image, the first frame giving its size.</summary>
    private static Image Assemble(ImageMetadata metadata, List<ImageFrame> frames, PixelFormat format, WorkingSurfaceInfo info, bool mips)
    {
        ImageFrame first = frames[0];
        int levels = mips ? frames.Count(frame => frame.ArraySlice == first.ArraySlice) : 1;

        return new Image
        {
            Format = ImageFormat.Unknown,
            Width = first.Width,
            Height = first.Height,
            PixelFormat = format,
            ColorSpace = info.ColorSpace,
            Alpha = info.Alpha,
            RowOrder = info.RowOrder,
            Frames = [.. frames],
            Metadata = metadata,
            Info = new ImageInfo
            {
                Format = ImageFormat.Unknown,
                Width = first.Width,
                Height = first.Height,
                ColorSpace = info.ColorSpace,
                Alpha = info.Alpha,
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
