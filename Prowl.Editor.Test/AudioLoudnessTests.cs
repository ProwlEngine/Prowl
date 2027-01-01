// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Importers;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Integrated loudness measurement and peak-limited gain calculation performed by <see cref="AudioLoudness"/>.
/// </summary>
public class AudioLoudnessTests
{
    private const int TestSampleRate = 44100;

    private static float[] MakeSine(float hertz, float amplitude, int frames, int channels, int sampleRate)
    {
        float[] samples = new float[frames * channels];
        float step = 2f * MathF.PI * hertz / sampleRate;

        for (int i = 0; i < frames; i++)
        {
            float value = amplitude * MathF.Sin(step * i);
            for (int c = 0; c < channels; c++)
                samples[i * channels + c] = value;
        }

        return samples;
    }

    [Theory]
    [InlineData(1, 8000)]
    [InlineData(1, 44100)]
    [InlineData(1, 48000)]
    [InlineData(1, 96000)]
    [InlineData(2, 8000)]
    [InlineData(2, 44100)]
    [InlineData(2, 48000)]
    [InlineData(2, 96000)]
    public void SineWave_MatchesDualMonoLevelAcrossSampleRates(int channels, int sampleRate)
    {
        float amplitude = MathF.Pow(10f, -20.0f / 20f);
        float[] quiet = MakeSine(1000f, amplitude, sampleRate, channels, sampleRate);
        float[] louder = MakeSine(1000f, amplitude * 2f, sampleRate, channels, sampleRate);

        float lufsQuiet = AudioLoudness.MeasureIntegratedLufs(quiet, channels, sampleRate);
        float lufsLouder = AudioLoudness.MeasureIntegratedLufs(louder, channels, sampleRate);

        // Doubling amplitude raises loudness by 20*log10(2) = 6.0206 LU.
        Assert.InRange(lufsLouder - lufsQuiet, 5.95f, 6.10f);
        // Mono is weighted as dual-mono (2.0) to match miniaudio's full-level stereo upmix, so a
        // -20 dBFS 1 kHz sine measures -20.0 LUFS in both mono and stereo (8 kHz shelf warping is ~0.2 LU).
        float tolerance = sampleRate == 8000 ? 0.25f : 0.1f;
        Assert.InRange(lufsQuiet, -20.0f - tolerance, -20.0f + tolerance);
    }

    [Fact]
    public void ComputeNormalizationGain_HitsTargetForQuietAndLoudClips()
    {
        float[] quiet = MakeSine(1000f, 0.05f, TestSampleRate, 2, TestSampleRate);
        float quietLufs = AudioLoudness.MeasureIntegratedLufs(quiet, 2, TestSampleRate);
        float quietGain = AudioLoudness.ComputeNormalizationGain(quiet, 2, TestSampleRate, -23.0f);

        Assert.True(quietGain > 1.0f);
        Assert.InRange(quietLufs + 20f * MathF.Log10(quietGain), -23.05f, -22.95f);

        float[] loud = MakeSine(1000f, 0.8f, TestSampleRate, 2, TestSampleRate);
        float loudLufs = AudioLoudness.MeasureIntegratedLufs(loud, 2, TestSampleRate);
        float loudGain = AudioLoudness.ComputeNormalizationGain(loud, 2, TestSampleRate, -23.0f);

        Assert.True(loudGain < 1.0f);
        Assert.InRange(loudLufs + 20f * MathF.Log10(loudGain), -23.05f, -22.95f);
    }

    [Fact]
    public void PeakCeiling_LimitsBoostOnSpikyClip()
    {
        int frames = TestSampleRate;
        float[] samples = MakeSine(1000f, 0.01f, frames, 2, TestSampleRate);
        // Inject a sharp transient spike at 0.5 amplitude (-6 dBFS).
        samples[frames] = 0.5f;
        samples[frames + 1] = 0.5f;

        float lufs = AudioLoudness.MeasureIntegratedLufs(samples, 2, TestSampleRate);
        float gain = AudioLoudness.ComputeNormalizationGain(samples, 2, TestSampleRate, -14.0f);
        float peak = AudioLoudness.MeasureSamplePeak(samples);
        float ceiling = MathF.Pow(10f, AudioLoudness.DefaultPeakCeilingDbfs / 20f);

        Assert.True(lufs + 20f * MathF.Log10(gain) < -14.0f);
        Assert.InRange(peak * gain, ceiling - 1e-3f, ceiling + 1e-3f);
    }

    [Fact]
    public void PeakCeiling_AttenuatesWhenPeakExceedsCeilingEvenAtTargetLufs()
    {
        // 0.071 stereo 1 kHz sine sits at ~-23.0 LUFS; inject a 0.99 spike (-0.09 dBFS).
        float[] samples = MakeSine(1000f, 0.071f, TestSampleRate, 2, TestSampleRate);
        samples[TestSampleRate] = 0.99f;
        samples[TestSampleRate + 1] = 0.99f;

        float lufs = AudioLoudness.MeasureIntegratedLufs(samples, 2, TestSampleRate);
        float gain = AudioLoudness.ComputeNormalizationGain(samples, 2, TestSampleRate, -23.0f);
        float ceiling = MathF.Pow(10f, AudioLoudness.DefaultPeakCeilingDbfs / 20f);

        Assert.InRange(lufs, -23.2f, -22.8f);
        Assert.True(gain < 1.0f);
        Assert.InRange(0.99f * gain, ceiling - 1e-3f, ceiling + 1e-3f);
    }

    [Fact]
    public void ShortClip_IsMeasuredAndNormalized()
    {
        int frames = TestSampleRate / 25; // 40 ms (< 400 ms block)
        float[] samples = MakeSine(1000f, 0.05f, frames, 1, TestSampleRate);

        float lufs = AudioLoudness.MeasureIntegratedLufs(samples, 1, TestSampleRate);
        float gain = AudioLoudness.ComputeNormalizationGain(samples, 1, TestSampleRate, -23.0f);

        Assert.True(float.IsFinite(lufs));
        Assert.InRange(lufs + 20f * MathF.Log10(gain), -23.05f, -22.95f);
    }

    [Fact]
    public void TrailingPartialStep_IsDroppedForLongClips()
    {
        int fullFrames = TestSampleRate; // 1.0 s = 10 complete 100 ms steps
        int extraFrames = TestSampleRate / 20; // 50 ms partial step
        float[] baseClip = MakeSine(1000f, 0.1f, fullFrames, 1, TestSampleRate);
        float[] withPartial = new float[fullFrames + extraFrames];
        Array.Copy(baseClip, withPartial, baseClip.Length);
        Array.Fill(withPartial, 0.9f, fullFrames, extraFrames);

        float baseLufs = AudioLoudness.MeasureIntegratedLufs(baseClip, 1, TestSampleRate);
        float partialLufs = AudioLoudness.MeasureIntegratedLufs(withPartial, 1, TestSampleRate);

        Assert.Equal(baseLufs, partialLufs, 5);
    }

    [Fact]
    public void Gating_ExcludesSilentAndQuietBlocks()
    {
        float[] active = MakeSine(1000f, 0.25f, TestSampleRate, 1, TestSampleRate);
        float[] padded = new float[TestSampleRate * 3];
        Array.Copy(active, padded, active.Length);

        // 1s active + 2s silence leaves 7 full blocks plus 3 straddling blocks (0.75, 0.50, 0.25)
        // above the -10 LU relative gate: 10*log10(8.5/10) = -0.71 LU below the active-only clip.
        float activeLufs = AudioLoudness.MeasureIntegratedLufs(active, 1, TestSampleRate);
        float paddedLufs = AudioLoudness.MeasureIntegratedLufs(padded, 1, TestSampleRate);
        Assert.InRange(paddedLufs - activeLufs, -0.85f, -0.55f);

        // Relative gate (-10 LU): 1s loud (0.5) + 1s quiet (0.05, -20 dB below loud) excludes the
        // quiet-only blocks (same ~-0.7 LU drop from the 3 straddling transition blocks).
        float[] loud = MakeSine(1000f, 0.5f, TestSampleRate, 1, TestSampleRate);
        float[] quiet = MakeSine(1000f, 0.05f, TestSampleRate, 1, TestSampleRate);
        float[] combined = new float[TestSampleRate * 2];
        Array.Copy(loud, combined, loud.Length);
        Array.Copy(quiet, 0, combined, loud.Length, quiet.Length);

        float loudLufs = AudioLoudness.MeasureIntegratedLufs(loud, 1, TestSampleRate);
        float combinedLufs = AudioLoudness.MeasureIntegratedLufs(combined, 1, TestSampleRate);
        Assert.InRange(combinedLufs - loudLufs, -0.85f, -0.55f);
    }

    [Fact]
    public void InvalidOrSilentInput_ReturnsNeutralGain()
    {
        float[] silence = new float[TestSampleRate];

        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs([], 2, TestSampleRate));
        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(silence, 0, TestSampleRate));
        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(silence, 1, 0));
        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(silence, 1, TestSampleRate));

        Assert.Equal(1.0f, AudioLoudness.ComputeNormalizationGain(silence, 1, TestSampleRate, -23.0f));
    }

    [Fact]
    public void SurroundLayouts_IgnoreLfeAndWeightSurrounds()
    {
        int frames = TestSampleRate / 2;
        float step = 2f * MathF.PI * 1000f / TestSampleRate;

        float[] Solo(int channels, int activeChannel)
        {
            float[] buffer = new float[frames * channels];
            for (int i = 0; i < frames; i++)
                buffer[i * channels + activeChannel] = 0.25f * MathF.Sin(step * i);
            return buffer;
        }

        // Surround weight 1.41 adds 10*log10(1.41) ~= 1.49 LU.
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(5, 3), 5, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(5, 0), 5, TestSampleRate),
            1.35f, 1.65f);

        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(Solo(6, 3), 6, TestSampleRate));
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(6, 4), 6, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(6, 0), 6, TestSampleRate),
            1.35f, 1.65f);

        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(Solo(7, 3), 7, TestSampleRate));
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(7, 5), 7, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(7, 0), 7, TestSampleRate),
            1.35f, 1.65f);
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(7, 4), 7, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(7, 0), 7, TestSampleRate),
            -0.05f, 0.05f);

        Assert.Equal(float.NegativeInfinity, AudioLoudness.MeasureIntegratedLufs(Solo(8, 3), 8, TestSampleRate));
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(8, 6), 8, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(8, 0), 8, TestSampleRate),
            1.35f, 1.65f);
        Assert.InRange(
            AudioLoudness.MeasureIntegratedLufs(Solo(8, 4), 8, TestSampleRate)
            - AudioLoudness.MeasureIntegratedLufs(Solo(8, 0), 8, TestSampleRate),
            -0.05f, 0.05f);
    }

    [Fact]
    public void LowSampleRateAndNonFiniteSamples_StayFinite()
    {
        float[] samples = MakeSine(400f, 0.2f, 2000, 1, 2000);
        samples[10] = float.NaN;
        samples[20] = float.PositiveInfinity;
        samples[30] = float.NegativeInfinity;

        float lufs = AudioLoudness.MeasureIntegratedLufs(samples, 1, 2000);
        float peak = AudioLoudness.MeasureSamplePeak(samples);

        Assert.True(float.IsFinite(lufs));
        Assert.True(float.IsFinite(peak));
        Assert.True(peak > 0.0f && peak <= 0.21f);
    }

    [Fact]
    public void ExtremeTargetValues_StaySafe()
    {
        float[] samples = MakeSine(1000f, 0.1f, TestSampleRate, 1, TestSampleRate);
        float ceiling = MathF.Pow(10f, AudioLoudness.DefaultPeakCeilingDbfs / 20f);

        Assert.Equal(1.0f, AudioLoudness.ComputeNormalizationGain(samples, 1, TestSampleRate, float.NaN));
        Assert.Equal(1.0f, AudioLoudness.ComputeNormalizationGain(samples, 1, TestSampleRate, float.PositiveInfinity));

        float cappedGain = AudioLoudness.ComputeNormalizationGain(samples, 1, TestSampleRate, 10000f);
        Assert.InRange(0.1f * cappedGain, ceiling - 1e-3f, ceiling + 1e-3f);
    }
}
