// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Runtime;
using Prowl.Runtime.Audio;
using Prowl.Runtime.Audio.Native;
using Prowl.Runtime.Resources;

namespace Prowl.Editor.GUI;

/// <summary>
/// Auditions a clip from the inspector, outside play mode.
/// </summary>
/// <remarks>
/// Driven straight off the native source rather than through an AudioSource, because component
/// lifecycle callbacks are gated to play mode, so an AudioSource placed in the editor would never
/// create anything to play with. One voice, so starting a preview replaces the one before it.
/// </remarks>
public static class AudioPreview
{
    private static IntPtr s_source;
    private static IntPtr s_group;
    private static int s_deviceGeneration = -1;
    private static Guid s_playing;
    private static ulong s_clipHash;

    // The voice applies a seek on the audio thread, so until it gets there it still reports the old
    // position. A seek is remembered here and reported in its place until the voice catches up.
    private static bool s_seekPending;
    private static ulong s_seekFrame;
    private static long s_seekTicks;

    // How long to wait for the voice to report a requested position before trusting it again.
    private const long SeekTimeoutMs = 500;

    // Where a range that is playing stops, in seconds, so a pause in the middle of it can resume the
    // rest of the range rather than the rest of the clip.
    private static double s_rangeEnd = double.PositiveInfinity;

    private static Guid s_pausedClip;
    private static double s_pausedAt;
    private static double s_pausedEnd;

    /// <summary>The clip a <see cref="Pause"/> is holding the position of, or Guid.Empty.</summary>
    public static Guid PausedClip => s_pausedClip;

    /// <summary>Where the paused clip was paused, in seconds from its start, or 0 when nothing is paused.</summary>
    public static double PausedTime => s_pausedClip != Guid.Empty ? s_pausedAt : 0.0;

    /// <summary>The clip currently being auditioned, or Guid.Empty.</summary>
    public static Guid PlayingClip => IsPlaying ? s_playing : Guid.Empty;

    /// <summary> Whether a clip is currently being auditioned. Checks the native audio source state. </summary>
    /// <remarks>
    /// Asks the sound as well as the source: a range that has reached its stop time has stopped the
    /// sound, and only the sound's own state knows that.
    /// </remarks>
    public static bool IsPlaying
        => s_source != IntPtr.Zero
           && s_playing != Guid.Empty
           && s_deviceGeneration == AudioContext.DeviceGeneration
           && MiniAudioExNative.ma_ex_audio_source_get_is_playing(s_source) > 0
           && MiniAudioNative.ma_sound_is_playing(Sound) != 0;

    /// <summary>
    /// How far into the auditioned clip playback has got, in seconds, or 0 when nothing is playing.
    /// </summary>
    /// <remarks>
    /// The voice counts frames at the device's rate rather than the clip's, the same as
    /// <c>AudioSource.PlaybackTime</c>, so that is the rate it is divided by.
    /// </remarks>
    public static double PlaybackTime
    {
        get
        {
            int rate = AudioContext.SampleRate;
            if (!IsPlaying || rate <= 0) return 0.0;

            ulong frame = MiniAudioExNative.ma_ex_audio_source_get_pcm_position(s_source);

            if (s_seekPending)
            {
                // Arrived once it reads at or just past the target: as far as it could have played since,
                // plus a little slack for the device's buffer.
                long elapsed = Environment.TickCount64 - s_seekTicks;
                ulong reach = (ulong)((elapsed + 100) * rate / 1000);

                if ((frame >= s_seekFrame && frame - s_seekFrame <= reach) || elapsed > SeekTimeoutMs)
                    s_seekPending = false;
                else
                    frame = s_seekFrame;
            }

            return frame / (double)rate;
        }
    }

    /// <summary>
    /// Moves the audition of a clip to a point in it, starting the clip first if it is not the one playing.
    /// </summary>
    /// <param name="clip">The clip to audition.</param>
    /// <param name="seconds">Where in the clip to continue from, in seconds from its start.</param>
    public static void Seek(AudioClip clip, double seconds)
    {
        if (clip.IsNotValid()) return;

        if (PlayingClip != clip.AssetID)
            Play(clip);

        if (s_playing != clip.AssetID || s_source == IntPtr.Zero || AudioContext.SampleRate <= 0) return;

        SetPosition((ulong)(Math.Max(0.0, seconds) * AudioContext.SampleRate));
    }

    /// <summary>
    /// Auditions part of a clip: plays it from <paramref name="start"/> and stops at <paramref name="end"/>.
    /// </summary>
    /// <param name="clip">The clip to audition.</param>
    /// <param name="start">Where to start, in seconds from the start of the clip.</param>
    /// <param name="end">Where to stop, in seconds from the start of the clip.</param>
    /// <remarks>
    /// The stop is scheduled on the audio engine's clock, so it lands on the sample however often the
    /// editor draws, and still happens with the inspector closed. A short fade ends exactly at the
    /// stop, so cutting the clip off mid-waveform does not click.
    /// </remarks>
    public static void PlayRange(AudioClip clip, double start, double end)
    {
        Seek(clip, start);

        int rate = AudioContext.SampleRate;
        if (s_playing != clip.AssetID || s_source == IntPtr.Zero || rate <= 0 || end <= start) return;

        // Counted from the requested start rather than the voice's position, which still reads as the
        // old one until the audio thread applies the seek. Off by at most one device buffer.
        ulong length = (ulong)((end - start) * rate);
        ulong fade = Math.Min(length, (ulong)(rate * StopFadeMs / 1000));
        ulong now = MiniAudioNative.ma_engine_get_time_in_pcm_frames(new ma_engine_ptr(MiniAudioExNative.ma_ex_context_get_engine(AudioContext.NativeContext)));

        MiniAudioNative.ma_sound_set_stop_time_with_fade_in_pcm_frames(Sound, now + length, fade);
        s_rangeEnd = end;
    }

    /// <summary>
    /// Stops the audition but remembers where it got to, so <see cref="Resume"/> can carry on from
    /// there. Does nothing if nothing is playing.
    /// </summary>
    /// <remarks>
    /// The voice is stopped rather than paused in place, the same as <c>AudioSource.Pause</c>, so
    /// resuming does not depend on whether the native layer keeps the position of a stopped sound.
    /// </remarks>
    public static void Pause()
    {
        if (!IsPlaying) return;

        Guid clip = s_playing;
        double at = PlaybackTime;
        double end = s_rangeEnd;

        Stop();

        s_pausedClip = clip;
        s_pausedAt = at;
        s_pausedEnd = end;
    }

    /// <summary>
    /// Carries on the audition of a clip from where <see cref="Pause"/> stopped it, and to the end of
    /// the range if a range was playing. Does nothing unless this clip is the paused one.
    /// </summary>
    /// <param name="clip">The paused clip.</param>
    public static void Resume(AudioClip clip)
    {
        if (clip.IsNotValid() || s_pausedClip != clip.AssetID) return;

        double at = s_pausedAt;
        double end = s_pausedEnd;
        ClearPause();

        if (double.IsFinite(end))
            PlayRange(clip, at, end);
        else
            Seek(clip, at);
    }

    /// <summary>Forgets a paused position, once something else has been played or stopped.</summary>
    private static void ClearPause()
    {
        s_pausedClip = Guid.Empty;
        s_pausedAt = 0.0;
        s_pausedEnd = double.PositiveInfinity;
    }

    // How long a range fades out over before its stop.
    private const int StopFadeMs = 5;

    // The voice's sound, for the ma_sound_* functions the source API leaves out. Only valid once the
    // voice has started playing something.
    private static ma_sound_ptr Sound => new(MiniAudioExNative.ma_ex_audio_source_get_clip(s_source));

    /// <summary>Moves the voice to a frame, and reports that frame as the position until the voice gets there.</summary>
    /// <remarks>
    /// Any stop time and fade a range scheduled are cleared too. The voice can keep its sound from one
    /// play to the next, and a stop time left in the past would silence everything after it.
    /// </remarks>
    private static void SetPosition(ulong frame)
    {
        MiniAudioNative.ma_sound_set_stop_time_in_pcm_frames(Sound, ulong.MaxValue);
        MiniAudioNative.ma_sound_set_fade_in_pcm_frames(Sound, 1.0f, 1.0f, 0);
        s_rangeEnd = double.PositiveInfinity;

        MiniAudioExNative.ma_ex_audio_source_set_pcm_position(s_source, frame);
        s_seekFrame = frame;
        s_seekTicks = Environment.TickCount64;
        s_seekPending = true;
    }

    /// <summary>Starts auditioning a clip, replacing whatever was playing.</summary>
    public static void Play(AudioClip clip)
    {
        if (clip.IsNotValid() || !AudioContext.IsInitialized) return;

        ClearPause();

        if (!EnsureVoice()) return;

        MiniAudioExNative.ma_ex_audio_source_stop(s_source);
        MiniAudioExNative.ma_ex_audio_source_set_loop(s_source, 0);

        // Held for as long as the voice can read it, because auditioning a clip and then reimporting
        // it is an ordinary thing to do and disposing the clip frees the buffer the decoder is on.
        // Taken before the previous one is dropped, so re-auditioning the same clip cannot free it.
        ulong retained = AudioContext.RetainClipHandle(clip.Hash) ? clip.Hash : 0;
        ReleaseClip();
        s_clipHash = retained;

        s_playing = Guid.Empty;

        ma_result result;
        if (retained != 0)
            result = MiniAudioExNative.ma_ex_audio_source_play_from_memory(s_source, clip.Handle, clip.DataSize);
        else if (!string.IsNullOrEmpty(clip.FilePath))
            result = MiniAudioExNative.ma_ex_audio_source_play_from_file(s_source, clip.FilePath, 0);
        else
            return;

        // Without a sound there is nothing for the position, stop time and fade below to act on.
        if (result != ma_result.success) return;

        // The voice keeps counting from where the last clip left off, so a replay would otherwise
        // report its position as somewhere past the end.
        SetPosition(0);

        s_playing = clip.AssetID;
    }

    private static void ReleaseClip()
    {
        if (s_clipHash == 0) return;

        AudioContext.ReleaseClipHandle(s_clipHash);
        s_clipHash = 0;
    }

    /// <summary> Stops the audition, if one is playing, and forgets any paused position. </summary>
    public static void Stop()
    {
        ClearPause();

        if (s_source == IntPtr.Zero || s_deviceGeneration != AudioContext.DeviceGeneration) return;

        MiniAudioExNative.ma_ex_audio_source_stop(s_source);
        s_playing = Guid.Empty;
    }

    /// <summary>Creates the preview voice, or rebuilds it if the device was reopened under it.</summary>
    private static bool EnsureVoice()
    {
        if (s_source != IntPtr.Zero && s_deviceGeneration == AudioContext.DeviceGeneration)
            return true;

        // Getting here with a handle already set means the last attempt built the group and then
        // failed on the source. That half belongs to the device that is still open, so it has to be
        // released rather than overwritten, or every retry leaks a sound group.
        ReleaseVoice(uninit: s_deviceGeneration == AudioContext.DeviceGeneration);

        s_deviceGeneration = AudioContext.DeviceGeneration;

        s_group = MiniAudioExNative.ma_ex_sound_group_init(AudioContext.NativeContext);

        if (s_group == IntPtr.Zero) return false;

        // A preview is not a thing in the world, so it plays flat rather than positioned.
        MiniAudioNative.ma_sound_group_set_spatialization_enabled(new ma_sound_group_ptr(s_group), 0);

        s_source = MiniAudioExNative.ma_ex_audio_source_init(AudioContext.NativeContext);

        if (s_source == IntPtr.Zero) return false;

        MiniAudioExNative.ma_ex_audio_source_set_group(s_source, s_group);
        return true;
    }

    /// <summary>
    /// Drops the voice. Only uninit what the current device owns: handles from a device that has
    /// since been closed died with it, and uninitializing those would be running over freed memory.
    /// </summary>
    private static void ReleaseVoice(bool uninit)
    {
        if (uninit)
        {
            if (s_source != IntPtr.Zero)
                MiniAudioExNative.ma_ex_audio_source_uninit(s_source);

            if (s_group != IntPtr.Zero)
                MiniAudioExNative.ma_ex_sound_group_uninit(s_group);
        }

        ReleaseClip();

        s_source = IntPtr.Zero;
        s_group = IntPtr.Zero;
        s_playing = Guid.Empty;
    }

    // ---- encoding -----------------------------------------------------------------------------
    //
    // Names how a clip's data is encoded, from the header at the front of it, for the inspector.
    // Nothing is decoded: every format a clip can hold says what it is in its first few bytes.

    // How much of the front of a clip is read. A WAVE file can put metadata chunks ahead of its format.
    private const int EncodingHeaderBytes = 4096;

    /// <summary>Names the encoding of a clip's stored data, such as "16-bit PCM" or "Ogg Vorbis".</summary>
    /// <param name="clip">The clip to look at.</param>
    /// <returns>A short display name, or "Unknown" if the data is not in a format recognised here.</returns>
    internal static string DescribeEncoding(AudioClip clip)
    {
        byte[] header = ReadEncodingHeader(clip);
        return DescribeEncoding(header);
    }

    /// <summary>Names the encoding of audio data from the bytes at its start.</summary>
    /// <param name="data">The start of the encoded data; the first few hundred bytes are enough.</param>
    /// <returns>A short display name, or "Unknown" if the data is not in a format recognised here.</returns>
    internal static string DescribeEncoding(ReadOnlySpan<byte> data)
    {
        if (StartsWith(data, "RIFF"u8) && data.Length >= 12 && data[8..12].SequenceEqual("WAVE"u8))
            return DescribeWave(data);

        if (StartsWith(data, "OggS"u8))
            return DescribeOgg(data);

        if (StartsWith(data, "fLaC"u8))
            return DescribeFlac(data);

        // An ID3 tag usually comes first. Without one, an MPEG audio frame starts with eleven set bits.
        if (StartsWith(data, "ID3"u8) || (data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xE0) == 0xE0))
            return "MP3";

        return "Unknown";
    }

    /// <summary>Copies the front of a clip's data, from memory or from the file it streams.</summary>
    private static byte[] ReadEncodingHeader(AudioClip clip)
    {
        if (clip.Handle != IntPtr.Zero && clip.DataSize > 0)
        {
            byte[] header = new byte[(int)Math.Min((ulong)EncodingHeaderBytes, clip.DataSize)];
            Marshal.Copy(clip.Handle, header, 0, header.Length);
            return header;
        }

        if (!string.IsNullOrEmpty(clip.FilePath) && File.Exists(clip.FilePath))
        {
            // The file can be locked by another program, or go away after the check above; the
            // encoding then shows as unknown rather than taking the inspector down.
            try
            {
                using FileStream stream = File.OpenRead(clip.FilePath);
                byte[] header = new byte[(int)Math.Min(EncodingHeaderBytes, stream.Length)];
                stream.ReadExactly(header);
                return header;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }

        return [];
    }

    /// <summary>Reads the format chunk of a WAVE file: PCM at some bit depth, float, or a compressed codec.</summary>
    private static string DescribeWave(ReadOnlySpan<byte> data)
    {
        int offset = 12;

        while (offset + 8 <= data.Length)
        {
            ReadOnlySpan<byte> id = data.Slice(offset, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(offset + 4, 4));
            int body = offset + 8;

            if (size < 0) break;

            if (id.SequenceEqual("fmt "u8))
            {
                if (size < 16 || body + 16 > data.Length) break;

                int tag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body, 2));
                int bits = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 14, 2));

                // WAVE_FORMAT_EXTENSIBLE keeps the real format in the first two bytes of its sub-format GUID.
                if (tag == 0xFFFE && size >= 40 && body + 26 <= data.Length)
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(body + 24, 2));

                return tag switch
                {
                    1 => $"{bits}-bit PCM",
                    3 => $"{bits}-bit Float",
                    2 => "MS ADPCM",
                    0x11 => "IMA ADPCM",
                    6 => "A-law",
                    7 => "μ-law",
                    _ => "WAV",
                };
            }

            // Chunks are padded to an even length. Counted in long, since a size near int.MaxValue
            // would otherwise wrap round to a negative offset.
            long next = (long)body + size + (size & 1);
            if (next > data.Length) break;
            offset = (int)next;
        }

        return "WAV";
    }

    /// <summary>Reads the codec from the first packet of an Ogg stream.</summary>
    private static string DescribeOgg(ReadOnlySpan<byte> data)
    {
        // The page header is 27 bytes, then one length byte per segment, then the first packet.
        if (data.Length < 27) return "Ogg";

        int packet = 27 + data[26];
        if (packet >= data.Length) return "Ogg";

        ReadOnlySpan<byte> first = data[packet..];

        if (first.Length >= 7 && first[0] == 0x01 && first[1..7].SequenceEqual("vorbis"u8)) return "Ogg Vorbis";
        if (StartsWith(first, "OpusHead"u8)) return "Ogg Opus";
        if (first.Length >= 5 && first[0] == 0x7F && first[1..5].SequenceEqual("FLAC"u8)) return "Ogg FLAC";

        return "Ogg";
    }

    /// <summary>Reads the bit depth from a FLAC file's STREAMINFO block, which always comes first.</summary>
    private static string DescribeFlac(ReadOnlySpan<byte> data)
    {
        // "fLaC", a four byte block header, then STREAMINFO. Its bit depth less one is five bits that
        // straddle bytes 12 and 13 of the block.
        const int StreamInfo = 8;
        if (data.Length < StreamInfo + 14 || (data[4] & 0x7F) != 0) return "FLAC";

        int bits = (((data[StreamInfo + 12] & 0x01) << 4) | (data[StreamInfo + 13] >> 4)) + 1;
        return $"FLAC {bits}-bit";
    }

    private static bool StartsWith(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix)
        => data.Length >= prefix.Length && data[..prefix.Length].SequenceEqual(prefix);
}
