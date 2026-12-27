// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Prowl.Runtime.Video;

/// <summary>
/// Decodes a video ahead of its playback on a thread of its own, into a few frames for the main thread and a short
/// stretch of sound for the audio thread. Knows nothing of scenes or textures.
/// </summary>
/// <remarks>
/// Its times are stream times, which run on through loops where the video's own start again. A seek starts them over
/// from the time sought to.
/// </remarks>
internal sealed class VideoStream : IDisposable
{
    /// <summary>A decoded frame. Give it back with <see cref="Recycle"/>.</summary>
    internal sealed class Frame
    {
        /// <summary>The frame's planes, as <see cref="VideoPlanes"/> lays them out.</summary>
        public byte[] Pixels = [];
        public VideoPlanes Planes;

        /// <summary>When to show it, in stream time.</summary>
        public double Time;

        /// <summary>The stream time its pass through the video began at, to take away for the time in the video.</summary>
        public double LoopStart;
    }

    private const int FrameCapacity = 4;
    private const int AudioChunk = 1024;

    // A frame this late is not worth copying, as the next will replace it.
    private const double LateSeconds = 0.1;

    // Sound counts as playing for this long after the audio thread last asked for some.
    private static readonly long s_audioTimeout = Stopwatch.Frequency / 4;

    private readonly Func<int, VideoDecoder> _open;

    // Guards everything down to the audio, and is what the worker waits on. Taken before _audioGate when both are.
    private readonly object _gate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly Stack<Frame> _spare = new();
    private double? _seek;
    private (int Rate, int Channels)? _format;
    private bool _closed, _loop, _finished, _showNext = true;
    private double _endTime, _clock;
    private string? _error;
    private VideoInfo? _info;

    // Guards the ring of samples, held only for as long as it takes to copy some.
    private readonly object _audioGate = new();
    private float[] _ring = [];
    private int _ringStart, _ringCount; // In samples.
    private int _rate, _channels;
    private double _audioStart;  // The stream time of the first sample since the last seek.
    private long _audioTaken;    // Frames taken since then.
    private int _lastBlock;      // Frames given to the audio thread the last time it asked.
    private long _lastRead;
    private bool _running;

    /// <summary>Starts decoding on another thread. A rate of 0 leaves the sound out.</summary>
    public VideoStream(Func<int, VideoDecoder> open, bool loop, double startTime, int sampleRate, int channels)
    {
        _open = open;
        _loop = loop;
        _format = (sampleRate, channels);
        _seek = startTime;
        _clock = startTime;
        new Thread(Work) { IsBackground = true, Name = "Video Decoder" }.Start();
    }

    /// <summary>What the video holds, null until it has been opened.</summary>
    public VideoInfo? Info { get { lock (_gate) return _info; } }

    /// <summary>Why it cannot play, or null.</summary>
    public string? Error { get { lock (_gate) return _error; } }

    public bool Loop
    {
        set
        {
            lock (_gate)
            {
                if (_loop == value) return;
                _loop = value;
                Monitor.Pulse(_gate);
            }
        }
    }

    /// <summary>Whether there is something to show, so that playback can start without catching up.</summary>
    public bool IsReady { get { lock (_gate) return _seek == null && (_frames.Count > 0 || _finished); } }

    /// <summary>The stream time playback ends at, null while that is not known yet.</summary>
    public double? EndTime { get { lock (_gate) return _finished && _seek == null ? _endTime : null; } }

    /// <summary>Whether sound is taken as the audio thread asks for it. It gets silence otherwise.</summary>
    public bool Running { set { lock (_audioGate) _running = value; } }

    /// <summary>Goes to a time in the video, which becomes the stream time.</summary>
    public void Seek(double time)
    {
        lock (_gate)
        {
            if (_info is { Duration: > 0 } info) time = Math.Min(time, info.Duration);
            time = Math.Max(time, 0);
            _seek = time;
            _clock = time;
            _finished = false;
            _showNext = true;
            while (_frames.TryDequeue(out Frame? frame)) _spare.Push(frame);
            lock (_audioGate) StartAudio(time);
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Changes the format of the sound, going on from a time in the video.</summary>
    public void SetAudioFormat(int sampleRate, int channels, double time)
    {
        lock (_gate)
        {
            _format = (sampleRate, channels);
            Seek(time);
        }
    }

    /// <summary>The newest frame due by a stream time, or null when the one showing still is. The first after a seek is always due.</summary>
    public Frame? TakeFrame(double clock)
    {
        lock (_gate)
        {
            _clock = clock;
            Frame? taken = null;
            while (_frames.TryPeek(out Frame? next) && (_showNext || next.Time <= clock))
            {
                if (taken != null) _spare.Push(taken);
                taken = _frames.Dequeue();
                _showNext = false;
            }
            if (taken != null) Monitor.Pulse(_gate);
            return taken;
        }
    }

    public void Recycle(Frame frame)
    {
        lock (_gate) _spare.Push(frame);
    }

    #region Sound

    /// <summary>Fills a block for the audio thread, with silence where there is no sound.</summary>
    public void ReadAudio(Span<float> output, int channels)
    {
        int copied = 0;
        lock (_audioGate)
        {
            if (_running && _rate > 0 && channels == _channels)
            {
                copied = Math.Min(output.Length, _ringCount);
                int first = Math.Min(copied, _ring.Length - _ringStart);
                _ring.AsSpan(_ringStart, first).CopyTo(output);
                _ring.AsSpan(0, copied - first).CopyTo(output[first..]);
                Advance(copied);
                _lastBlock = copied / channels;
                _lastRead = Stopwatch.GetTimestamp();
            }
        }
        output[copied..].Clear();
    }

    /// <summary>
    /// The stream time being heard now, or false when no sound is playing. A block is heard as the next is asked for,
    /// so this counts up from the start of the last one instead of jumping a block at a time.
    /// </summary>
    public bool TryGetAudioTime(double speed, out double time)
    {
        lock (_audioGate)
        {
            long since = Stopwatch.GetTimestamp() - _lastRead;
            if (!_running || _rate == 0 || _lastBlock == 0 || since > s_audioTimeout)
            {
                time = 0;
                return false;
            }

            double block = _lastBlock / (double)_rate;
            double played = Math.Min(since * speed / Stopwatch.Frequency, block);
            time = Math.Max(_audioStart, _audioStart + (_audioTaken / (double)_rate) - (2 * block) + played);
            return true;
        }
    }

    /// <summary>Drops sound from before a stream time, so that it is in step when it starts to be heard.</summary>
    public void SkipAudio(double clock)
    {
        lock (_audioGate)
        {
            if (_rate == 0) return;
            double behind = (clock - _audioStart) * _rate - _audioTaken;
            if (behind > 0) Advance((int)Math.Min(behind, _ringCount / _channels) * _channels);
        }
    }

    private void Advance(int samples)
    {
        if (samples == 0) return;
        _ringStart = (_ringStart + samples) % _ring.Length;
        _ringCount -= samples;
        _audioTaken += samples / _channels;
    }

    private void StartAudio(double time)
    {
        _ringStart = _ringCount = 0;
        _audioStart = time;
        _audioTaken = 0;
        _lastBlock = 0;
    }

    private bool AudioHasRoom { get { lock (_audioGate) return _ring.Length - _ringCount >= AudioChunk * _channels; } }

    // Does nothing once a seek is waiting, as the samples are from before it.
    private void WriteAudio(ReadOnlySpan<float> samples)
    {
        lock (_gate)
        {
            if (_seek != null) return;
            lock (_audioGate)
            {
                int at = (_ringStart + _ringCount) % _ring.Length;
                int first = Math.Min(samples.Length, _ring.Length - at);
                samples[..first].CopyTo(_ring.AsSpan(at));
                samples[first..].CopyTo(_ring);
                _ringCount += samples.Length;
            }
        }
    }

    #endregion

    #region Worker

    // Which pass through the video the worker is on, and how far it has got.
    private struct Pass
    {
        public double Start;       // In stream time.
        public bool VideoDone, AudioDone;
        public double LastFrame;   // In the video's time.
        public long AudioFrames;   // Written, counted from the start of the video.
        public double Length;      // 0 until both are done.
        public long AudioPadding;  // Silence still to write, so that the next pass starts on time.
    }

    private void Work()
    {
        try
        {
            using VideoDecoder decoder = _open(0);
            lock (_gate) _info = decoder.Info;
            Decode(decoder);
        }
        catch (Exception ex)
        {
            lock (_gate) _error = ex is VideoException ? ex.Message : ex.ToString();
        }
    }

    private void Decode(VideoDecoder decoder)
    {
        VideoInfo info = decoder.Info;
        double interval = 1 / Math.Clamp(info.FrameRate, 1, 1000);
        float[] chunk = [];
        var pass = new Pass();
        bool sound = false, any = false;
        int rate = 0, channels = 0, late = 0;

        while (true)
        {
            double? seek;
            (int Rate, int Channels)? format;
            lock (_gate)
            {
                while (!_closed && !HasWork(pass, sound))
                    // The audio thread never signals, as that could hold it up, so with sound this looks for itself.
                    Monitor.Wait(_gate, (sound && !pass.AudioDone) || pass.AudioPadding > 0 ? 10 : Timeout.Infinite);
                if (_closed) return;

                (seek, _seek) = (_seek, null);
                (format, _format) = (_format, null);
                if (format != null)
                {
                    sound = info.HasAudio && format.Value.Rate > 0;
                    (rate, channels) = sound ? format.Value : (0, 1);
                    lock (_audioGate)
                    {
                        // Half a second, as games stall for longer than the audio thread does.
                        (_rate, _channels, _ring) = (rate, channels, new float[Math.Max(rate / 2, AudioChunk * 2) * channels]);
                        StartAudio(seek ?? 0);
                    }
                    chunk = new float[AudioChunk * channels];
                }
            }

            if (format != null) decoder.SetAudioFormat(rate, channels);
            if (seek != null)
            {
                decoder.Seek(seek.Value);
                pass = new Pass { AudioDone = !sound, LastFrame = seek.Value, AudioFrames = (long)Math.Round(seek.Value * rate) };
                late = 0;
            }

            if (!pass.VideoDone && FramesHaveRoom)
            {
                if (decoder.DecodeFrame(out VideoFrame decoded))
                {
                    any = true;
                    pass.LastFrame = decoded.Time;
                    double time = pass.Start + decoded.Time;
                    // Some are still shown when all are late, or a slow computer would show none.
                    if (!IsLate(time) || ++late % 5 == 0) AddFrame(decoder, time, pass.Start);
                }
                else
                {
                    if (!any) throw new VideoException("It has no frames.");
                    pass.VideoDone = true;
                }
            }

            if (!pass.AudioDone && AudioHasRoom)
            {
                int read = decoder.ReadAudio(chunk, channels);
                WriteAudio(chunk.AsSpan(0, read * channels));
                pass.AudioFrames += read;
                pass.AudioDone = read == 0;
            }

            if (pass.VideoDone && pass.AudioDone) EndPass(decoder, info, ref pass, interval, rate, sound, chunk);
        }
    }

    private bool FramesHaveRoom { get { lock (_gate) return _frames.Count < FrameCapacity; } }

    private bool IsLate(double time) { lock (_gate) return time < _clock - LateSeconds && _frames.Count == 0; }

    private bool HasWork(in Pass pass, bool sound)
    {
        if (_seek != null || _format != null) return true;
        if (pass.VideoDone && pass.AudioDone)
            return pass.Length == 0 || (pass.AudioPadding > 0 ? AudioHasRoom : _loop || !_finished);
        return (!pass.VideoDone && _frames.Count < FrameCapacity) || (sound && !pass.AudioDone && AudioHasRoom);
    }

    // Settles how long the pass was, evens the sound out to that, then starts the next one or finishes.
    private void EndPass(VideoDecoder decoder, VideoInfo info, ref Pass pass, double interval, int rate, bool sound, float[] chunk)
    {
        if (pass.Length == 0)
        {
            // The file's own word for it, unless what was in it says otherwise, as when it was cut short.
            double end = pass.LastFrame + interval;
            pass.Length = info.Duration > end - interval && info.Duration < end + 1 ? info.Duration : end;
            if (sound)
            {
                // Never shorter than the sound, or each loop would put it further behind the picture.
                pass.Length = Math.Max(pass.Length, pass.AudioFrames / (double)rate);
                pass.AudioPadding = (long)Math.Round(pass.Length * rate) - pass.AudioFrames;
            }
        }

        if (pass.AudioPadding > 0)
        {
            if (!AudioHasRoom) return;
            int frames = (int)Math.Min(pass.AudioPadding, AudioChunk);
            Span<float> silence = chunk.AsSpan(0, frames * (chunk.Length / AudioChunk));
            silence.Clear();
            WriteAudio(silence);
            pass.AudioPadding -= frames;
            return;
        }

        double next = pass.Start + pass.Length;
        lock (_gate)
        {
            if (_seek != null) return;
            _finished = !_loop;
            _endTime = next;
            if (_finished) return;
        }
        decoder.Seek(0);
        pass = new Pass { Start = next, AudioDone = !sound };
    }

    private void AddFrame(VideoDecoder decoder, double time, double loopStart)
    {
        Frame? frame;
        lock (_gate)
        {
            if (_seek != null) return;
            _spare.TryPop(out frame);
        }

        frame ??= new Frame();
        frame.Time = time;
        frame.LoopStart = loopStart;
        frame.Planes = decoder.CopyPlanes(ref frame.Pixels);

        lock (_gate)
        {
            if (_seek == null) _frames.Enqueue(frame); else _spare.Push(frame);
        }
    }

    #endregion

    /// <summary>Tells the worker to stop and close the file, without waiting for it.</summary>
    public void Dispose()
    {
        Running = false;
        lock (_gate)
        {
            _closed = true;
            Monitor.Pulse(_gate);
        }
    }
}
