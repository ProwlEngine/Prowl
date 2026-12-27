// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;
using System.Runtime.InteropServices;

using Prowl.Runtime.Audio;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Video;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>
/// Decodes for real, but never opens an audio device. Skipped where the native library has not been built, as it is not
/// in the repository.
/// </summary>
/// <remarks>
/// vp9_alpha_opus.webm was made for these: 30 frames of 64x48 at 30 a second, with a keyframe every 10. Its top 16 rows
/// are black and transparent. Below them the left half is grey, 7 steps of luma brighter each frame, and the right half
/// is orange. Its sound is a 440 Hz tone that becomes 880 Hz after half a second. vp8.webm is the same with neither
/// transparency nor sound. The other three are its first frame alone: vp9_full_range.webm says it uses the full range,
/// vp8_tagged.webm says so in the file's tags along with BT.709, and vp9_tagged.webm says it uses the full range where the
/// tags say it is limited BT.709.
/// </remarks>
public class VideoTests : RuntimeTestBase
{
    private const int Width = 64;
    private const int Height = 48;
    private const int Rate = 48000;

    public VideoTests()
    {
        // Only a missing library is skipped: one that is there and does not load, or is outdated, has to fail.
        if (LibraryIsBuilt()) return;

        // Not called for a test whose constructor throws, which is how skipping works.
        Dispose();
        Assert.Skip("The prowlvideo library is not built for this platform. Packages/prowl.video/.build/README.md says how to build it.");
    }

    private static bool LibraryIsBuilt()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string rid = $"{os}-{RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()}";
        string folder = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native");
        return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*prowlvideo.*").Any();
    }

    private static byte[] File(string name) => System.IO.File.ReadAllBytes(PathOf(name));
    private static string PathOf(string name) => Path.Combine(AppContext.BaseDirectory, "Video", name);

    private static byte[] Copy(VideoDecoder decoder, bool topRowFirst = false)
    {
        byte[] pixels = new byte[Width * Height * 4];
        decoder.CopyFrame(pixels, Width, topRowFirst);
        return pixels;
    }

    private static (int R, int G, int B, int A) Pixel(byte[] pixels, int x, int y)
    {
        int at = ((y * Width) + x) * 4;
        return (pixels[at], pixels[at + 1], pixels[at + 2], pixels[at + 3]);
    }

    // Which frame this is, by how bright its grey is.
    private static int FrameNumber(byte[] pixels) => (int)Math.Round(Pixel(pixels, 12, 12).G * 219 / 255.0 / 7);

    // Counts how often the tone crosses zero, going up.
    private static double Frequency(ReadOnlySpan<float> samples)
    {
        int crossings = 0;
        for (int i = 1; i < samples.Length; i++)
            if (samples[i - 1] < 0 && samples[i] >= 0) crossings++;
        return crossings / (samples.Length / (double)Rate);
    }

    #region Decoder

    [Fact]
    public void Decoder_ReadsWhatTheFileHolds()
    {
        using var decoder = new VideoDecoder(File("vp9_alpha_opus.webm"));

        Assert.Equal(VideoCodec.VP9, decoder.Info.Codec);
        Assert.Equal((Width, Height), (decoder.Info.Width, decoder.Info.Height));
        Assert.Equal(1.0, decoder.Info.Duration, 3);
        Assert.Equal(30, decoder.Info.FrameRate, 1);
        Assert.True(decoder.Info.HasAlpha);
        Assert.True(decoder.Info.HasAudio);
        Assert.Equal(VideoAudioCodec.Opus, decoder.Info.AudioCodec);
        Assert.Equal(Rate, decoder.Info.SampleRate);
        Assert.Equal(1, decoder.Info.Channels);
    }

    [Theory]
    [InlineData("vp9_alpha_opus.webm")]
    [InlineData("vp8.webm")]
    public void Decoder_DecodesEveryFrameInOrder(string name)
    {
        using var decoder = new VideoDecoder(PathOf(name));

        for (int i = 0; i < 30; i++)
        {
            Assert.True(decoder.DecodeFrame(out VideoFrame frame));
            Assert.Equal(i / 30.0, frame.Time, 2);
            Assert.Equal(i, FrameNumber(Copy(decoder)));
        }
        Assert.False(decoder.DecodeFrame(out _));
    }

    [Fact]
    public void CopyFrame_GivesColoursAndAlpha_BottomRowFirst()
    {
        using var decoder = new VideoDecoder(File("vp9_alpha_opus.webm"));
        decoder.DecodeFrame(out _);

        byte[] pixels = Copy(decoder);
        (int r, int g, int b, int a) = Pixel(pixels, 48, 12);
        // Luma 144, chroma 54 and 180, by BT.601.
        Assert.InRange(r, 228, 236);
        Assert.InRange(g, 131, 140);
        Assert.InRange(b, 0, 4);
        Assert.InRange(a, 250, 255);
        Assert.InRange(Pixel(pixels, 48, Height - 4).A, 0, 5);

        byte[] upright = Copy(decoder, topRowFirst: true);
        Assert.Equal(Pixel(pixels, 48, 12), Pixel(upright, 48, Height - 1 - 12));
        Assert.InRange(Pixel(upright, 48, 3).A, 0, 5);
    }

    // Black is luma 16, and the orange luma 144 with chroma 54 and 180.
    [Theory]
    [InlineData("vp8.webm", 0, 232, 136, 0)]           // Limited BT.601
    [InlineData("vp9_full_range.webm", 16, 217, 132, 13)] // Full BT.601
    [InlineData("vp8_tagged.webm", 16, 226, 133, 7)]   // Full BT.709
    [InlineData("vp9_tagged.webm", 0, 242, 137, 0)]    // Limited BT.709
    public void Colours_FollowTheRangeAndStandardTheFileNames(string name, int black, int red, int green, int blue)
    {
        using var decoder = new VideoDecoder(File(name));
        Assert.True(decoder.DecodeFrame(out _));

        byte[] pixels = Copy(decoder, topRowFirst: true);
        Check((black, black, black), Pixel(pixels, 48, 4));
        Check((red, green, blue), Pixel(pixels, 48, 40));

        // What the shader does.
        byte[] planes = [];
        VideoPlanes layout = decoder.CopyPlanes(ref planes);
        Check((black, black, black), Shade(planes, layout, 48, 4));
        Check((red, green, blue), Shade(planes, layout, 48, 40));

        static void Check((int R, int G, int B) expected, (int R, int G, int B, int A) actual)
        {
            Assert.InRange(actual.R, expected.R - 3, expected.R + 3);
            Assert.InRange(actual.G, expected.G - 3, expected.G + 3);
            Assert.InRange(actual.B, expected.B - 3, expected.B + 3);
        }

        static (int, int, int, int) Shade(byte[] planes, in VideoPlanes layout, int x, int y)
        {
            int u = Width * Height, v = u + (layout.ChromaWidth * layout.ChromaHeight), chroma = (y / 2 * layout.ChromaWidth) + (x / 2);
            var yuv = new Float4(planes[(y * Width) + x] / 255f, planes[u + chroma] / 255f, planes[v + chroma] / 255f, 1);
            return (Component(layout.Red), Component(layout.Green), Component(layout.Blue), 255);
            int Component(Float4 row) => (int)Math.Round(Math.Clamp(Float4.Dot(row, yuv), 0, 1) * 255);
        }
    }

    [Fact]
    public void Planes_AreAllThere()
    {
        using var decoder = new VideoDecoder(File("vp9_alpha_opus.webm"));
        decoder.DecodeFrame(out _);
        byte[] planes = [];
        VideoPlanes layout = decoder.CopyPlanes(ref planes);

        Assert.Equal((Width, Height, Width / 2, Height / 2, true),
            (layout.Width, layout.Height, layout.ChromaWidth, layout.ChromaHeight, layout.HasAlpha));
        Assert.Equal((Width * Height * 2) + (Width * Height / 2), layout.Size);
        int alpha = layout.Size - (Width * Height);
        Assert.InRange(planes[alpha + (4 * Width)], 0, 5);
        Assert.InRange(planes[alpha + (40 * Width)], 250, 255);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.5, 15)]
    [InlineData(0.52, 15)] // The one still showing, not the next.
    [InlineData(0.35, 10)]
    [InlineData(5, 29)]    // Past the end is the last.
    public void Seek_GoesToTheFrameShownThen(double time, int expected)
    {
        using var decoder = new VideoDecoder(File("vp9_alpha_opus.webm"));
        decoder.Seek(0.9);
        decoder.DecodeFrame(out _);

        decoder.Seek(time);
        Assert.True(decoder.DecodeFrame(out _));
        Assert.Equal(expected, FrameNumber(Copy(decoder)));
    }

    [Theory]
    [InlineData(48000, 1)]
    [InlineData(48000, 2)]
    [InlineData(44100, 2)]
    [InlineData(96000, 6)]
    public void ReadAudio_ConvertsWithoutLosingTime(int rate, int channels)
    {
        using var decoder = new VideoDecoder(File("vp9_alpha_opus.webm"));
        decoder.SetAudioFormat(rate, channels);

        var left = new List<float>();
        float[] block = new float[700 * channels];
        for (int read; (read = decoder.ReadAudio(block, channels)) > 0;)
            for (int i = 0; i < read; i++) left.Add(block[i * channels]);

        // 51 packets of 20 ms, less what the encoder adds before the first.
        Assert.InRange(left.Count / (double)rate, 1.010, 1.020);
        // The tone changes where it should, whatever the rate.
        ReadOnlySpan<float> samples = left.ToArray();
        Assert.Equal(440, Frequency(samples[(rate / 10)..(rate * 4 / 10)]) * rate / Rate, 5.0);
        Assert.Equal(880, Frequency(samples[(rate * 6 / 10)..(rate * 9 / 10)]) * rate / Rate, 5.0);
        Assert.InRange(samples[(rate / 10)..].ToArray().Max(), 0.4f, 0.6f);
    }

    [Fact]
    public void Decoder_RefusesWhatItCannotPlay()
    {
        Assert.Throws<VideoException>(() => new VideoDecoder([]));
        Assert.Throws<VideoException>(() => new VideoDecoder(new byte[4096]));
        Assert.Throws<VideoException>(() => new VideoDecoder("no such file.webm"));

        var decoder = new VideoDecoder(File("vp8.webm"));
        Assert.Throws<VideoException>(() => decoder.CopyFrame(new byte[16], Width)); // Nothing decoded.
        decoder.DecodeFrame(out _);
        Assert.Throws<VideoException>(() => decoder.CopyFrame(new byte[16], Width));
        decoder.Dispose();
        Assert.Throws<ObjectDisposedException>(() => decoder.DecodeFrame(out _));
    }

    [Fact]
    public void Decoder_PlaysAFileCutShortAsFarAsItGoes()
    {
        byte[] whole = File("vp9_alpha_opus.webm");
        using var decoder = new VideoDecoder(whole[..(whole.Length / 2)]);

        int frames = 0;
        while (decoder.DecodeFrame(out _)) frames++;
        Assert.InRange(frames, 5, 25);
    }

    #endregion

    #region Clip

    [Fact]
    public void Clip_KeepsTheVideoWhenSaved()
    {
        byte[] data = File("vp9_alpha_opus.webm");
        var clip = new VideoClip(data);

        VideoClip loaded = Echo.Serializer.Deserialize<VideoClip>(Echo.Serializer.Serialize(clip))!;

        Assert.Equal(clip.Info, loaded.Info);
        Assert.Equal(data.Length, loaded.DataSize);
        using VideoDecoder decoder = loaded.OpenDecoder();
        Assert.True(decoder.DecodeFrame(out _));
    }

    #endregion

    #region Stream

    private static VideoStream Open(bool loop = false, double start = 0, int rate = Rate, string name = "vp9_alpha_opus.webm")
        => new(threads => new VideoDecoder(File(name), threads), loop, start, rate, 1);

    private static void Wait(Func<bool> until)
    {
        var timer = Stopwatch.StartNew();
        while (!until())
        {
            Assert.True(timer.Elapsed.TotalSeconds < 20, "Timed out.");
            Thread.Sleep(1);
        }
    }

    // Plays as a game would, 60 frames a second and a block of sound for each, though not in real time.
    private static (List<int> Shown, float[] Sound) Play(VideoStream stream, double from, double to, List<double>? loopStarts = null)
    {
        var shown = new List<int>();
        var sound = new List<float>();
        float[] block = new float[Rate / 60];
        Wait(() => stream.IsReady);
        stream.Running = true;

        for (int i = 0; i < (to - from) * 60; i++)
        {
            double clock = from + (i / 60.0) + 0.001;
            VideoStream.Frame? frame = null;
            // Time to decode it, as this asks for frames faster than they would be shown.
            Thread.Sleep(3);
            frame = stream.TakeFrame(clock);
            if (frame != null)
            {
                shown.Add((int)Math.Round((frame.Pixels[((Height - 13) * Width) + 12] - 16) / 7.0)); // From its luma.
                if (loopStarts?.LastOrDefault(-1) != frame.LoopStart) loopStarts?.Add(frame.LoopStart);
                stream.Recycle(frame);
            }
            stream.ReadAudio(block, 1);
            sound.AddRange(block);
        }
        return (shown, sound.ToArray());
    }

    [Fact]
    public void Stream_ShowsEveryFrameThenEnds()
    {
        using VideoStream stream = Open();

        (List<int> shown, _) = Play(stream, 0, 1.05);

        Assert.Equal(Enumerable.Range(0, 30), shown);
        Wait(() => stream.EndTime != null);
        Assert.InRange(stream.EndTime!.Value, 1.0, 1.02);
    }

    [Fact]
    public void Stream_LoopsWithoutAGap()
    {
        using VideoStream stream = Open(loop: true, name: "vp8.webm");

        (List<int> shown, _) = Play(stream, 0, 2.9);

        Assert.Equal(Enumerable.Range(0, shown.Count).Select(i => i % 30), shown);
        Assert.True(shown.Count > 80);
        Assert.Null(stream.EndTime);
    }

    [Fact]
    public void Stream_LoopsItsSoundInStepWithThePicture()
    {
        using VideoStream stream = Open(loop: true);

        var starts = new List<double>();
        (_, float[] sound) = Play(stream, 0, 2.4, starts);

        // The sound outlasts the picture a little, and the picture waits for it.
        Assert.Equal(3, starts.Count);
        Assert.Equal(1.0135, starts[1], 0.0005);
        Assert.Equal(starts[1] * 2, starts[2], 0.0005);
        int length = (int)(starts[1] * Rate);
        foreach (int start in (int[])[0, length, length * 2])
            Assert.Equal(440, Frequency(sound.AsSpan(start + (Rate / 10), Rate / 5)), 8.0);
        Assert.Equal(880, Frequency(sound.AsSpan(length + (Rate * 6 / 10), Rate / 5)), 8.0);
    }

    [Fact]
    public void Stream_SeeksPictureAndSoundTogether()
    {
        using VideoStream stream = Open();
        Play(stream, 0, 0.2);

        stream.Seek(0.6);
        (List<int> shown, float[] sound) = Play(stream, 0.6, 0.8);

        Assert.Equal(18, shown[0]);
        Assert.Equal(880, Frequency(sound), 15.0);
    }

    [Fact]
    public void Stream_IsSilentWhilePaused_AndLosesNothing()
    {
        using VideoStream stream = Open();
        Wait(() => stream.IsReady);
        float[] block = new float[1024];
        Array.Fill(block, 1f);

        stream.Running = false;
        stream.ReadAudio(block, 1);

        Assert.All(block, s => Assert.Equal(0f, s));
        Assert.False(stream.TryGetAudioTime(1, out _));
        (_, float[] sound) = Play(stream, 0, 0.4);
        Assert.Equal(440, Frequency(sound.AsSpan(Rate / 10)), 8.0);
    }

    [Fact]
    public void Stream_SkipsSoundToKeepUpWithoutADevice()
    {
        using VideoStream stream = Open();
        Wait(() => stream.IsReady);
        for (double clock = 0; clock < 0.7; clock += 0.01)
        {
            if (stream.TakeFrame(clock) is { } frame) stream.Recycle(frame);
            stream.SkipAudio(clock);
            Thread.Sleep(2);
        }

        stream.Running = true;
        float[] block = new float[Rate / 10];
        stream.ReadAudio(block, 1);
        Assert.Equal(880, Frequency(block), 25.0);
    }

    [Fact]
    public void Stream_ReportsWhyItCannotPlay()
    {
        using var stream = new VideoStream(threads => new VideoDecoder(new byte[64], threads), false, 0, Rate, 1);
        Wait(() => stream.Error != null);
        Assert.Contains("WebM", stream.Error);
    }

    #endregion

    #region Player

    private VideoPlayer CreatePlayer(out Scene scene, bool renderer = false, string name = "vp8.webm")
    {
        scene = CreateScene(enable: true);
        GameObject go = CreateGameObject("Screen");
        if (renderer) go.AddComponent<MeshRenderer>();
        VideoPlayer player = go.AddComponent<VideoPlayer>();
        player.PlayOnStart = false;
        player.Clip = new VideoClip(File(name));
        scene.Add(go);
        return player;
    }

    private void TickUntilSlowly(Scene scene, Func<bool> until) => Wait(() =>
    {
        Tick(scene);
        return until();
    });

    [Fact]
    public void Player_PlaysToTheEnd_AndAgain()
    {
        VideoPlayer player = CreatePlayer(out Scene scene);
        int ended = 0, frames = 0;
        player.Ended += () => ended++;
        player.FrameReady += () => frames++;

        player.Play();
        Assert.True(player.IsPlaying);
        TickUntilSlowly(scene, () => ended == 1);

        Assert.False(player.IsPlaying);
        Assert.True(frames > 5);
        Assert.Equal(((uint)Width, (uint)Height), (player.Texture!.Width, player.Texture.Height));
        Assert.True(player.Texture.Srgb);
        Assert.Equal(1.0, player.PlaybackTime, 1);

        player.Play();
        Assert.Equal(0, player.PlaybackTime);
        TickUntilSlowly(scene, () => ended == 2);
    }

    [Fact]
    public void Player_ShowsTheFrameSoughtToWhilePaused()
    {
        VideoPlayer player = CreatePlayer(out Scene scene);
        player.Play();
        TickUntilSlowly(scene, () => player.Texture.IsValid());
        player.Pause();

        int frames = 0;
        player.FrameReady += () => frames++;
        player.PlaybackTime = 0.5;
        TickUntilSlowly(scene, () => frames > 0);
        Tick(scene, 20);

        Assert.Equal(1, frames);
        Assert.True(player.IsPaused);
        Assert.Equal(0.5, player.PlaybackTime, 3);
    }

    [Fact]
    public void Player_BorrowsTheRenderersMaterial_AndGivesItBack()
    {
        VideoPlayer player = CreatePlayer(out Scene scene, renderer: true);
        MeshRenderer renderer = player.GetComponent<MeshRenderer>()!;
        var original = new Material(Shader.LoadDefault(DefaultShader.Unlit));
        renderer.Material = original;

        player.Play();
        TickUntilSlowly(scene, () => player.Texture.IsValid());

        Assert.NotSame(original, renderer.Material);
        Assert.Same(player.Texture, renderer.Material!.GetTexture("base_color_map"));
        Assert.NotSame(player.Texture, original.GetTexture("base_color_map"));

        player.Enabled = false;
        Assert.Same(original, renderer.Material);
    }

    [Fact]
    public void Player_AddsASourceForItsSound()
    {
        VideoPlayer player = CreatePlayer(out Scene scene, name: "vp9_alpha_opus.webm");
        player.Speed = 2;
        player.Play();
        TickUntilSlowly(scene, () => player.IsPrepared);

        AudioSource source = player.GetComponent<AudioSource>()!;
        Assert.False(source.Spatial);
        Assert.Equal(2f, source.Pitch);

        // With no device it plays on in silence.
        bool ended = false;
        player.Ended += () => ended = true;
        TickUntilSlowly(scene, () => ended);
    }

    [Fact]
    public void Player_StopsOnAFileItCannotOpen()
    {
        VideoPlayer player = CreatePlayer(out Scene scene);
        player.Clip = null;
        player.FilePath = "missing.webm";
        player.Play();
        TickUntilSlowly(scene, () => !player.IsPlaying);
        Assert.False(player.IsPrepared);
    }

    #endregion
}

/// <summary>What of the video package needs no native library.</summary>
public class VideoFrameShaderTests
{
    [Fact]
    public void Compiles() => HeadlessGraphicsTests.Compile(VideoTexture.LoadShader().Passes!, int.MaxValue);
}
