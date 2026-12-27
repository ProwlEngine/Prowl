// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

using Prowl.Echo;
using Prowl.Runtime.Video;

namespace Prowl.Runtime.Resources;

/// <summary>A WebM video for a <see cref="VideoPlayer"/> to play, held compressed in memory or read from disk as it plays.</summary>
public sealed class VideoClip : Asset
{
    [SerializeField] private byte[] _data = [];
    [SerializeField] private string _filePath = string.Empty;
    [SerializeField] private double _duration;
    [SerializeField] private double _frameRate;
    [SerializeField] private int _width;
    [SerializeField] private int _height;
    [SerializeField] private VideoCodec _codec;
    [SerializeField] private bool _hasAlpha;
    [SerializeField] private VideoAudioCodec _audioCodec;
    [SerializeField] private int _sampleRate;
    [SerializeField] private int _channels;

    // For the serializer.
    private VideoClip() : base("New VideoClip") { }

    /// <summary>Creates a clip from the bytes of a WebM file, which are not copied.</summary>
    /// <exception cref="VideoException">They are not a WebM file with VP8 or VP9 video.</exception>
    public VideoClip(byte[] data) : this()
    {
        _data = data;
        using var decoder = new VideoDecoder(data, 1);
        Describe(decoder);
    }

    /// <summary>Creates a clip that reads a file on disk as it plays, so a long video takes no memory.</summary>
    /// <exception cref="VideoException">It cannot be read, or is not a WebM file with VP8 or VP9 video.</exception>
    public VideoClip(string filePath) : this()
    {
        _filePath = Path.GetFullPath(filePath);
        using var decoder = new VideoDecoder(_filePath, 1);
        Describe(decoder);
    }

    // Decodes a frame too, as some files only show that they cannot be played once they are.
    private void Describe(VideoDecoder decoder)
    {
        if (!decoder.DecodeFrame(out _)) throw new VideoException("It has no frames.");
        VideoInfo info = decoder.Info;
        _duration = info.Duration;
        _frameRate = info.FrameRate;
        _width = info.Width;
        _height = info.Height;
        _codec = info.Codec;
        _hasAlpha = info.HasAlpha;
        _audioCodec = info.AudioCodec;
        _sampleRate = info.SampleRate;
        _channels = info.Channels;
    }

    /// <summary>What the video holds.</summary>
    public VideoInfo Info
    {
        get
        {
            EnsureLoaded();
            return new VideoInfo
            {
                Duration = _duration,
                FrameRate = _frameRate,
                Width = _width,
                Height = _height,
                Codec = _codec,
                HasAlpha = _hasAlpha,
                AudioCodec = _audioCodec,
                SampleRate = _sampleRate,
                Channels = _channels,
            };
        }
    }

    /// <summary>The file it is read from as it plays, empty for a clip held in memory.</summary>
    public string FilePath { get { EnsureLoaded(); return _filePath; } }

    /// <summary>Size in bytes of the compressed video held in memory.</summary>
    public long DataSize { get { EnsureLoaded(); return _data.LongLength; } }

    /// <summary>Opens the video to decode it, apart from any player.</summary>
    /// <exception cref="VideoException">It cannot be opened.</exception>
    public VideoDecoder OpenDecoder(int threads = 0) => Opener()(threads);

    // Reads the clip now, so that what it returns can run on another thread whatever becomes of the clip.
    internal Func<int, VideoDecoder> Opener()
    {
        EnsureLoaded();
        string path = _filePath;
        byte[] data = _data;
        return path.Length > 0 ? threads => new VideoDecoder(path, threads) : threads => new VideoDecoder(data, threads);
    }

    protected override long EstimateBytes() => _data.LongLength;

    protected override void OnUnload() => _data = [];
}
