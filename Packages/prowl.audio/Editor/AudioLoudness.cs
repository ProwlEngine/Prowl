// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

namespace Prowl.Editor.Importers;

/// <summary>
/// Measures perceived loudness by ITU-R BS.1770-4 integrated loudness, in LUFS, and computes a
/// non-destructive linear playback gain capped to a sample peak ceiling.
/// </summary>
internal static class AudioLoudness
{
    /// <summary>Default target loudness in LUFS for general game audio and sound effects.</summary>
    public const float DefaultTargetLufs = -23.0f;

    /// <summary>Default maximum allowed sample peak in dBFS when normalizing a clip.</summary>
    public const float DefaultPeakCeilingDbfs = -1.0f;

    /// <summary>Lowest selectable target loudness in LUFS.</summary>
    public const float MinTargetLufs = -40.0f;

    /// <summary>Highest selectable target loudness in LUFS.</summary>
    public const float MaxTargetLufs = -6.0f;

    // Gated blocks are 400 ms long and advance in 100 ms steps.
    private const double StepSeconds = 0.1;
    private const int StepsPerBlock = 4;
    private const double LufsOffset = -0.691;
    private const double AbsoluteGateLufs = -70.0;
    private const double RelativeGateOffsetLu = -10.0;

    // High-pass a0 at 48 kHz (BS.1770-4 Table 2 leaves the numerator [1, -2, 1] unnormalized here).
    private const double ReferenceSampleRate = 48000.0;
    private const double HighPassFrequency = 38.13547087602444;
    private const double HighPassQ = 0.5003270373238773;
    private static readonly double s_referenceHighPassA0 = ComputeHighPassA0(ReferenceSampleRate, HighPassFrequency);

    /// <summary>
    /// Measures the integrated loudness of interleaved floating-point samples in LUFS.
    /// Returns <see cref="float.NegativeInfinity"/> when the input is empty, invalid, or no block
    /// exceeds the -70 LUFS absolute gate. Clips shorter than 400 ms are measured as one block.
    /// </summary>
    /// <param name="samples">Interleaved floating-point samples across all channels.</param>
    /// <param name="channels">Number of interleaved channels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    public static float MeasureIntegratedLufs(ReadOnlySpan<float> samples, int channels, int sampleRate)
    {
        if (channels <= 0 || sampleRate <= 0 || samples.Length < channels)
        {
            return float.NegativeInfinity;
        }

        int frames = samples.Length / channels;
        int step = Math.Max(1, (int)Math.Round(sampleRate * StepSeconds));

        KWeighting template = new KWeighting(sampleRate);
        KWeighting[] filters = new KWeighting[channels];
        double[] weights = new double[channels];
        for (int c = 0; c < channels; c++)
        {
            filters[c] = template;
            weights[c] = ChannelWeight(channels, c);
        }

        List<double> stepSums = new List<double>(Math.Max(1, frames / step));
        double stepSum = 0.0;
        int framesInStep = 0;

        for (int frame = 0; frame < frames; frame++)
        {
            int frameOffset = frame * channels;
            for (int c = 0; c < channels; c++)
            {
                double weight = weights[c];
                if (weight <= 0.0)
                {
                    continue;
                }

                float raw = samples[frameOffset + c];
                double input = float.IsFinite(raw) ? raw : 0.0;
                double weighted = filters[c].Next(input);
                stepSum += weight * weighted * weighted;
            }

            framesInStep++;
            if (framesInStep == step)
            {
                stepSums.Add(stepSum);
                stepSum = 0.0;
                framesInStep = 0;
            }
        }

        double absGatePower = Math.Pow(10.0, (AbsoluteGateLufs - LufsOffset) / 10.0);

        if (stepSums.Count < StepsPerBlock)
        {
            double totalSum = stepSum;
            for (int i = 0; i < stepSums.Count; i++)
            {
                totalSum += stepSums[i];
            }

            double meanPower = totalSum / frames;
            return meanPower > absGatePower ? (float)PowerToLufs(meanPower) : float.NegativeInfinity;
        }

        int blockFrames = step * StepsPerBlock;
        int blockCount = stepSums.Count - StepsPerBlock + 1;
        double BlockPower(int i) => (stepSums[i] + stepSums[i + 1] + stepSums[i + 2] + stepSums[i + 3]) / blockFrames;

        double absSum = 0.0;
        int absCount = 0;
        for (int i = 0; i < blockCount; i++)
        {
            double blockPower = BlockPower(i);
            if (blockPower > absGatePower)
            {
                absSum += blockPower;
                absCount++;
            }
        }

        if (absCount == 0)
        {
            return float.NegativeInfinity;
        }

        double relGatePower = Math.Max(absGatePower, (absSum / absCount) * Math.Pow(10.0, RelativeGateOffsetLu / 10.0));

        double relSum = 0.0;
        int relCount = 0;
        for (int i = 0; i < blockCount; i++)
        {
            double blockPower = BlockPower(i);
            if (blockPower > relGatePower)
            {
                relSum += blockPower;
                relCount++;
            }
        }

        return relCount > 0 ? (float)PowerToLufs(relSum / relCount) : float.NegativeInfinity;
    }

    /// <summary>
    /// Returns the largest finite absolute sample magnitude in <paramref name="samples"/>, or 0 if
    /// empty or containing only non-finite values.
    /// </summary>
    /// <param name="samples">Interleaved floating-point samples.</param>
    public static float MeasureSamplePeak(ReadOnlySpan<float> samples)
    {
        float peak = 0.0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float sample = samples[i];
            if (float.IsFinite(sample))
            {
                float magnitude = MathF.Abs(sample);
                if (magnitude > peak)
                {
                    peak = magnitude;
                }
            }
        }

        return peak;
    }

    /// <summary>
    /// Computes the linear playback gain required to bring <paramref name="samples"/> to
    /// <paramref name="targetLufs"/> without exceeding <see cref="DefaultPeakCeilingDbfs"/>.
    /// Returns 1 when the clip is too quiet to measure or invalid.
    /// </summary>
    /// <param name="samples">Interleaved floating-point samples across all channels.</param>
    /// <param name="channels">Number of interleaved channels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    /// <param name="targetLufs">Desired integrated loudness in LUFS.</param>
    public static float ComputeNormalizationGain(ReadOnlySpan<float> samples, int channels, int sampleRate, float targetLufs)
    {
        return ComputeNormalizationGain(samples, channels, sampleRate, targetLufs, DefaultPeakCeilingDbfs, out _, out _);
    }

    /// <summary>
    /// Computes the linear playback gain required to bring <paramref name="samples"/> to
    /// <paramref name="targetLufs"/> without exceeding <paramref name="peakCeilingDbfs"/>.
    /// Returns 1 when the clip is too quiet to measure or invalid.
    /// </summary>
    /// <param name="samples">Interleaved floating-point samples across all channels.</param>
    /// <param name="channels">Number of interleaved channels.</param>
    /// <param name="sampleRate">Sample rate in hertz.</param>
    /// <param name="targetLufs">Desired integrated loudness in LUFS.</param>
    /// <param name="peakCeilingDbfs">Maximum allowed sample peak level in dBFS.</param>
    /// <param name="integratedLufs">Measured integrated loudness of the unscaled samples, in LUFS.</param>
    /// <param name="peakLimited">True when the peak ceiling prevented reaching <paramref name="targetLufs"/>.</param>
    public static float ComputeNormalizationGain(
        ReadOnlySpan<float> samples,
        int channels,
        int sampleRate,
        float targetLufs,
        float peakCeilingDbfs,
        out float integratedLufs,
        out bool peakLimited)
    {
        integratedLufs = MeasureIntegratedLufs(samples, channels, sampleRate);
        float peak = MeasureSamplePeak(samples);

        if (!float.IsFinite(integratedLufs) || peak <= 0.0f || !float.IsFinite(targetLufs) || !float.IsFinite(peakCeilingDbfs))
        {
            peakLimited = false;
            return 1.0f;
        }

        double wantedDb = targetLufs - integratedLufs;
        double allowedDb = peakCeilingDbfs - 20.0 * Math.Log10(peak);
        peakLimited = allowedDb < wantedDb;
        double gainDb = Math.Min(wantedDb, allowedDb);

        float gain = (float)Math.Pow(10.0, gainDb / 20.0);
        if (!float.IsFinite(gain))
        {
            peakLimited = false;
            return 1.0f;
        }

        return gain;
    }

    private static double PowerToLufs(double meanPower) => LufsOffset + 10.0 * Math.Log10(meanPower);

    private static double ComputeHighPassA0(double sampleRate, double frequency)
    {
        double k = Math.Tan(Math.PI * frequency / sampleRate);
        return 1.0 + k / HighPassQ + k * k;
    }

    // Channel weights per ITU-R BS.1770-4 (Microsoft/WAV order). miniaudio's decoder uses
    // ma_decoder_config_init_default (pChannelMapOut = NULL), so it shuffles Vorbis/FLAC surround
    // formats into Microsoft/WAV order before GetSampleData returns. Mono is weighted as dual-mono
    // (2.0) because miniaudio upmixes mono to both stereo channels at full level.
    private static double ChannelWeight(int channels, int channel)
    {
        return channels switch
        {
            1 => 2.0,
            5 => channel is 3 or 4 ? 1.41 : 1.0,
            6 => channel switch
            {
                3 => 0.0,
                4 or 5 => 1.41,
                _ => 1.0,
            },
            8 => channel switch
            {
                3 => 0.0,
                6 or 7 => 1.41,
                _ => 1.0,
            },
            _ => 1.0,
        };
    }

    /// <summary>ITU-R BS.1770 K-weighting filter: high shelf followed by high-pass.</summary>
    private struct KWeighting
    {
        private Biquad _shelf;
        private Biquad _highPass;

        public KWeighting(int sampleRate)
        {
            // Analog prototype derived by inverse bilinear transform of ITU-R BS.1770-4 Tables 1 & 2 (48 kHz).
            double nyquistGuard = sampleRate * 0.45;

            double f0 = Math.Min(1681.974450955533, nyquistGuard);
            double q = 0.7071752369554196;
            double vh = Math.Pow(10.0, 3.999843853973347 / 20.0);
            double vb = Math.Pow(vh, 0.4996667741545416);
            double k = Math.Tan(Math.PI * f0 / sampleRate);
            double a0 = 1.0 + k / q + k * k;
            _shelf = new Biquad(
                (vh + vb * k / q + k * k) / a0,
                2.0 * (k * k - vh) / a0,
                (vh - vb * k / q + k * k) / a0,
                2.0 * (k * k - 1.0) / a0,
                (1.0 - k / q + k * k) / a0);

            f0 = Math.Min(HighPassFrequency, nyquistGuard);
            k = Math.Tan(Math.PI * f0 / sampleRate);
            a0 = 1.0 + k / HighPassQ + k * k;
            // Scale numerator by a0(48 kHz) / a0(rate) to keep passband gain matched to Table 2 at all rates.
            double hpScale = s_referenceHighPassA0 / a0;
            _highPass = new Biquad(
                hpScale,
                -2.0 * hpScale,
                hpScale,
                2.0 * (k * k - 1.0) / a0,
                (1.0 - k / HighPassQ + k * k) / a0);
        }

        public double Next(double input) => _highPass.Next(_shelf.Next(input));
    }

    /// <summary>Direct Form II transposed second-order IIR filter.</summary>
    private struct Biquad
    {
        private readonly double _b0;
        private readonly double _b1;
        private readonly double _b2;
        private readonly double _a1;
        private readonly double _a2;
        private double _z1;
        private double _z2;

        public Biquad(double b0, double b1, double b2, double a1, double a2)
        {
            _b0 = b0;
            _b1 = b1;
            _b2 = b2;
            _a1 = a1;
            _a2 = a2;
        }

        public double Next(double input)
        {
            double output = _b0 * input + _z1;
            _z1 = _b1 * input - _a1 * output + _z2;
            _z2 = _b2 * input - _a2 * output;
            return output;
        }
    }
}
