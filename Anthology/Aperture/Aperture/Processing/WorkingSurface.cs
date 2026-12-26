// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Buffers;

namespace Prowl.Aperture.Processing;

/// <summary>
/// One surface in the working format: linear RGBA, four floats a pixel, rows packed. Colour is linear whenever
/// <see cref="WorkingSurfaceInfo.ColorSpace"/> is known; with an unspecified colour space it holds the source values
/// as they were. The buffer is pooled and goes back on <see cref="Dispose"/>.
/// </summary>
internal sealed class WorkingSurface : IDisposable
{
    /// <summary>Surfaces at least this many pixels are worked on by several threads.</summary>
    private const int ParallelPixels = 1 << 16;

    private float[] _buffer;

    private WorkingSurface(WorkingSurfaceInfo info)
    {
        if (info.Width <= 0 || info.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(info), "A surface is at least one pixel each way.");

        long length = (long)info.Width * info.Height * 4;
        if (length > Array.MaxLength)
            throw new ArgumentOutOfRangeException(nameof(info), "The surface is too large to process.");

        Info = info;
        Length = (int)length;
        _buffer = BufferPool.Floats.Rent(Length);
    }

    /// <summary>The size and pixel meaning of this surface.</summary>
    public WorkingSurfaceInfo Info { get; set; }

    /// <summary>Width in pixels.</summary>
    public int Width => Info.Width;

    /// <summary>Height in pixels.</summary>
    public int Height => Info.Height;

    /// <summary>Number of floats in <see cref="Pixels"/>.</summary>
    public int Length { get; }

    /// <summary>The rented buffer, for loops that run on several threads and so cannot capture a span.</summary>
    public float[] Buffer => _buffer;

    /// <summary>Every pixel, four floats each, rows packed.</summary>
    public Span<float> Pixels => _buffer.AsSpan(0, Length);

    /// <summary>One row of pixels, counted in the source's row order.</summary>
    public Span<float> GetRow(int y) => _buffer.AsSpan(y * Width * 4, Width * 4);

    /// <summary>Whether a loop over rows of this surface is worth spreading across threads.</summary>
    public bool IsLarge => (long)Width * Height >= ParallelPixels;

    /// <summary>Creates a surface of the given size and meaning, its pixels not yet written.</summary>
    public static WorkingSurface Create(WorkingSurfaceInfo info) => new(info);

    /// <summary>Runs <paramref name="row"/> for every row index below <paramref name="height"/>, in parallel when <paramref name="large"/>.</summary>
    public static void ForEachRow(int height, bool large, Action<int> row)
    {
        if (large && height > 1)
        {
            Parallel.For(0, height, row);
            return;
        }

        for (int y = 0; y < height; y++)
            row(y);
    }

    /// <summary>Hands the buffer back to the pool.</summary>
    public void Dispose()
    {
        float[] buffer = Interlocked.Exchange(ref _buffer, [])!;
        if (buffer.Length != 0)
            BufferPool.Floats.Return(buffer);
    }
}
