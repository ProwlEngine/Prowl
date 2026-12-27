// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.InteropServices;

using Prowl.Runtime.Video.Native;
using Prowl.Vector;

namespace Prowl.Runtime.Video;

/// <summary>How a video's picture is compressed.</summary>
public enum VideoCodec { None = 0, VP8 = 1, VP9 = 2 }

/// <summary>How a video's sound is compressed. A video with unsupported sound plays without it.</summary>
public enum VideoAudioCodec { None = 0, Vorbis = 1, Opus = 2, Unsupported = 3 }

/// <summary>What a video file holds.</summary>
public readonly record struct VideoInfo
{
    /// <summary>Length in seconds, 0 if the file does not say.</summary>
    public double Duration { get; init; }

    /// <summary>Average frames per second.</summary>
    public double FrameRate { get; init; }

    public int Width { get; init; }
    public int Height { get; init; }
    public VideoCodec Codec { get; init; }

    /// <summary>Whether it is transparent, with alpha stored beside its colour.</summary>
    public bool HasAlpha { get; init; }

    public VideoAudioCodec AudioCodec { get; init; }
    public int SampleRate { get; init; }
    public int Channels { get; init; }

    /// <summary>Whether it has sound that can be played.</summary>
    public bool HasAudio => AudioCodec is VideoAudioCodec.Vorbis or VideoAudioCodec.Opus;
}

/// <summary>A decoded frame's time in seconds and its size, which a video can change partway through.</summary>
public readonly record struct VideoFrame(double Time, int Width, int Height);

/// <summary>
/// How a frame's planes are laid out, one after the other: Y, U, V, then alpha if it has any, a byte a pixel and the top
/// row first. The colours are what makes red, green and blue from Y, U, V and 1, each from 0 to 1.
/// </summary>
internal readonly record struct VideoPlanes(int Size, int Width, int Height, int ChromaWidth, int ChromaHeight, bool HasAlpha,
    Float4 Red, Float4 Green, Float4 Blue);

/// <summary>A video that cannot be opened or decoded.</summary>
public sealed class VideoException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Decodes a WebM file frame by frame, for thumbnails and tools. <see cref="VideoPlayer"/> plays one in a scene.
/// Works on any thread, but only one at a time.
/// </summary>
public sealed unsafe class VideoDecoder : IDisposable
{
    private IntPtr _handle;
    private GCHandle _data;

    /// <summary>What the file holds.</summary>
    public VideoInfo Info { get; }

    /// <summary>Opens a file on disk, which is read as it plays.</summary>
    /// <exception cref="VideoException">It cannot be read, or is not a WebM file with VP8 or VP9 video.</exception>
    public VideoDecoder(string path, int threads = 0)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        CheckLibrary();
        _handle = VideoNative.pv_open_file(path, ThreadCount(threads), out int error);
        Info = Opened(error);
    }

    /// <summary>Opens a file held in memory. The array is not copied, so leave it unchanged until this is disposed.</summary>
    /// <exception cref="VideoException">It is not a WebM file with VP8 or VP9 video.</exception>
    public VideoDecoder(byte[] data, int threads = 0)
    {
        ArgumentNullException.ThrowIfNull(data);
        CheckLibrary();
        _data = GCHandle.Alloc(data, GCHandleType.Pinned);
        _handle = VideoNative.pv_open_memory(_data.AddrOfPinnedObject(), (ulong)data.LongLength, ThreadCount(threads), out int error);
        Info = Opened(error);
    }

    ~VideoDecoder() => Release();

    /// <summary>Decodes the next frame, for <see cref="CopyFrame"/> to read. False at the end.</summary>
    /// <exception cref="VideoException">The rest of the file is too damaged to decode.</exception>
    public bool DecodeFrame(out VideoFrame frame)
    {
        int result = VideoNative.pv_decode_frame(Handle, out VideoNative.Frame native);
        GC.KeepAlive(this);
        frame = new VideoFrame(native.Time, native.Width, native.Height);
        return result == VideoNative.Ok || (result == VideoNative.Eof ? false : throw Failure(result));
    }

    /// <summary>
    /// Writes the last decoded frame as RGBA8 with straight alpha, 4 bytes for each pixel. Its bottom row comes first,
    /// as a <see cref="Resources.Texture2D"/> takes it, unless <paramref name="topRowFirst"/> is set.
    /// </summary>
    public void CopyFrame(Span<byte> rgba, int width, bool topRowFirst = false)
    {
        int result;
        fixed (byte* pixels = rgba)
            result = VideoNative.pv_copy_frame(Handle, pixels, checked(width * 4), rgba.Length, topRowFirst ? 0 : 1);
        GC.KeepAlive(this);
        if (result != VideoNative.Ok) throw Failure(result);
    }

    /// <summary>Copies the last decoded frame unconverted, for a shader to turn into colour, growing the buffer to hold it.</summary>
    internal VideoPlanes CopyPlanes(ref byte[] buffer)
    {
        int result = VideoNative.pv_copy_planes(Handle, null, 0, out VideoNative.Planes planes);
        if (result == VideoNative.Ok)
        {
            if (buffer.Length < planes.Size) buffer = GC.AllocateUninitializedArray<byte>(checked((int)planes.Size));
            fixed (byte* output = buffer)
                result = VideoNative.pv_copy_planes(Handle, output, buffer.Length, out planes);
        }
        GC.KeepAlive(this);
        if (result != VideoNative.Ok) throw Failure(result);
        return new VideoPlanes((int)planes.Size, planes.Width, planes.Height, planes.ChromaWidth, planes.ChromaHeight, planes.HasAlpha != 0,
            planes.Red, planes.Green, planes.Blue);
    }

    /// <summary>
    /// Turns the sound on, converted to this format, or off with a rate of 0, which it starts as.
    /// Follow it with a <see cref="Seek"/> once anything has been decoded.
    /// </summary>
    public void SetAudioFormat(int sampleRate, int channels)
    {
        int result = VideoNative.pv_set_audio_format(Handle, sampleRate, channels);
        GC.KeepAlive(this);
        if (result != VideoNative.Ok) throw Failure(result);
    }

    /// <summary>
    /// Reads interleaved samples and returns how many frames there were, 0 at the end. They run on without gaps from
    /// 0 or the time last sought to.
    /// </summary>
    public int ReadAudio(Span<float> samples, int channels)
    {
        int result;
        fixed (float* buffer = samples)
            result = samples.Length < channels ? 0 : VideoNative.pv_read_audio(Handle, buffer, samples.Length / channels);
        GC.KeepAlive(this);
        return result >= 0 ? result : throw Failure(result);
    }

    /// <summary>Goes to a time in seconds: the next frame is the one shown then, and the next sample the one heard.</summary>
    public void Seek(double seconds)
    {
        int result = VideoNative.pv_seek(Handle, seconds);
        GC.KeepAlive(this);
        if (result != VideoNative.Ok) throw Failure(result);
    }

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        if (_handle != IntPtr.Zero) VideoNative.pv_close(_handle);
        _handle = IntPtr.Zero;
        if (_data.IsAllocated) _data.Free();
    }

    private IntPtr Handle => _handle != IntPtr.Zero ? _handle : throw new ObjectDisposedException(nameof(VideoDecoder));

    private VideoInfo Opened(int error)
    {
        if (_handle == IntPtr.Zero)
        {
            Dispose();
            throw Failure(error);
        }

        VideoNative.pv_get_info(_handle, out VideoNative.Info info);
        return new VideoInfo
        {
            Duration = info.Duration,
            FrameRate = info.FrameRate,
            Width = info.Width,
            Height = info.Height,
            Codec = (VideoCodec)info.VideoCodec,
            HasAlpha = info.HasAlpha != 0,
            AudioCodec = (VideoAudioCodec)info.AudioCodec,
            SampleRate = info.SampleRate,
            Channels = info.Channels,
        };
    }

    private static int ThreadCount(int threads) => threads > 0 ? threads : Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    private static void CheckLibrary()
    {
        int version;
        try { version = VideoNative.pv_get_abi_version(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new VideoException($"The prowlvideo library could not be loaded on {RuntimeInformation.RuntimeIdentifier}, so videos cannot play.", ex);
        }
        if (version != VideoNative.AbiVersion)
            throw new VideoException($"The prowlvideo library is version {version}, and this package needs {VideoNative.AbiVersion}.");
    }

    // The codes of prowlvideo.h.
    private static VideoException Failure(int error) => new(error switch
    {
        -2 => "The file could not be read.",
        -3 => "It is not a WebM file, or is damaged.",
        -4 => "Only VP8 and VP9 video with 8 bit colour can be played.",
        -5 => "It is too damaged to decode.",
        -6 => "There was not enough memory to decode it.",
        -7 => "The buffer is smaller than the frame.",
        _ => $"The decoder was called wrongly ({error}).",
    });
}
