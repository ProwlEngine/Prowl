// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Vector;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>The response shape of a <see cref="Filter"/>.</summary>
public enum FilterType
{
    /// <summary>Passes frequencies below the cutoff.</summary>
    Lowpass,
    /// <summary>Passes frequencies above the cutoff.</summary>
    Highpass,
    /// <summary>Passes frequencies around the centre frequency.</summary>
    Bandpass,
    /// <summary>Boosts or cuts frequencies below the corner frequency.</summary>
    Lowshelf,
    /// <summary>Boosts or cuts frequencies above the corner frequency.</summary>
    Highshelf,
    /// <summary>Boosts or cuts a band around the centre frequency.</summary>
    Peak,
    /// <summary>Rejects frequencies around the centre frequency.</summary>
    Notch
}

/// <summary>A biquad filter that processes interleaved audio, keeping separate state for each channel.</summary>
public sealed class Filter
{
    private FilterType type;
    private int sampleRate;
    private float frequency;
    private float q;
    private float gainDB;
    private float a0;
    private float a1;
    private float a2;
    private float b1;
    private float b2;
    // One delay pair per channel. A biquad carries state, so running an interleaved stereo stream
    // through a single pair is not a stereo filter, it is one filter fed two unrelated signals.
    private float[] z1;
    private float[] z2;

    /// <summary>
    /// Which response this filter has. Changing it re-picks the coefficient set and leaves the delay
    /// state alone, so a live filter can change shape without restarting.
    /// </summary>
    public FilterType Type
    {
        get => type;
        set
        {
            if (type == value)
                return;

            type = value;
            Recalculate();
        }
    }
    
    /// <summary>Cutoff or centre frequency, clamped to the range the coefficients stay stable over.</summary>
    public float Frequency
    {
        get => frequency;
        set
        {
            frequency = ClampFrequency(value);
            Recalculate();
        }
    }

    /// <summary>Resonance. Clamped away from zero, which the coefficients divide by.</summary>
    public float Q
    {
        get => q;
        set
        {
            q = ClampQ(value);
            Recalculate();
        }
    }

    /// <summary>Shelf or peak gain in decibels. Negative cuts, positive boosts. Only the Lowshelf,
    /// Highshelf and Peak types use it.</summary>
    public float GainDB
    {
        get => gainDB;
        set
        {
            gainDB = value;
            Recalculate();
        }
    }

    /// <summary>
    /// Out of range values are clamped rather than rejected. These are live parameters that gameplay
    /// drives from sliders and curves, so an exception out of a setter or a constructor is a crash
    /// where a sane limit is what the caller wanted.
    /// </summary>
    public Filter(FilterType type, float frequency, float q, float gainDB, int sampleRate = 0, int channels = 0)
    {
        this.type = type;
        this.sampleRate = sampleRate > 0 ? sampleRate : AudioContext.SampleRate;
        this.frequency = ClampFrequency(frequency);
        this.q = ClampQ(q);
        this.gainDB = gainDB;
        AllocateState(channels > 0 ? channels : AudioContext.Channels);
        Recalculate();
    }

    // The coefficients run the frequency through tan(pi * f / sampleRate), which runs away as it
    // approaches Nyquist, so the top of the range keeps a margin below it.
    private float ClampFrequency(float value) => Maths.Clamp(value, 1.0f, sampleRate * 0.49f);

    private static float ClampQ(float value) => Maths.Max(value, 0.01f);

    /// <summary>Filters one sample of a single stream, using the first channel's state.</summary>
    public float Process(float input)
    {
        float output = input * a0 + z1[0];
        z1[0] = input * a1 + z2[0] - b1 * output;
        z2[0] = input * a2 - b2 * output;
        return output;
    }

    /// <summary>Filters <paramref name="frameCount"/> interleaved frames, each channel against its own state.</summary>
    /// <param name="framesIn">The interleaved input samples.</param>
    /// <param name="framesOut">The interleaved buffer that receives the filtered samples.</param>
    /// <param name="frameCount">How many frames to filter. Clamped to what both buffers can hold.</param>
    /// <param name="channels">The number of interleaved channels. Must not exceed the count the filter was built for.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channels"/> is more than the filter holds state for.</exception>
    public void Process(ReadOnlySpan<float> framesIn, Span<float> framesOut, ulong frameCount, int channels)
    {
        if (channels <= 0)
            return;
        if (channels > z1.Length)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, $"The filter was built for {z1.Length} channels.");

        int frames = (int)frameCount;
        int available = Math.Min(framesIn.Length, framesOut.Length) / channels;

        if (frames > available)
            frames = available;

        for(int frame = 0; frame < frames; frame++)
        {
            int start = frame * channels;

            for(int channel = 0; channel < channels; channel++)
            {
                int i = start + channel;
                float input = framesIn[i];
                float output = input * a0 + z1[channel];
                z1[channel] = input * a1 + z2[channel] - b1 * output;
                z2[channel] = input * a2 - b2 * output;
                framesOut[i] = output;
            }
        }
    }

    private void AllocateState(int channels)
    {
        z1 = new float[Math.Max(1, channels)];
        z2 = new float[Math.Max(1, channels)];
    }

    /// <summary>
    /// Works the coefficients out for the filter's current shape and parameters.
    /// </summary>
    /// <remarks>
    /// Dispatched here rather than through a delegate picked when the shape changes. A delegate is a
    /// field like any other, and cloning an object graph does not carry one across: a filter that
    /// arrived by being copied, which is what instantiating a prefab does to every effect on it, then
    /// threw on the first parameter it was given.
    /// </remarks>
    private void Recalculate()
    {
        float k = (float)Maths.Tan(Maths.PI * frequency / sampleRate);
        switch (type)
        {
            case FilterType.Lowshelf: CalculateLowshelf(k); return;
            case FilterType.Highshelf: CalculateHighshelf(k); return;
            case FilterType.Peak: CalculatePeak(k); return;
        }

        float norm = 1.0f / (1.0f + k / q + k * k);
        b1 = 2.0f * (k * k - 1.0f) * norm;
        b2 = (1.0f - k / q + k * k) * norm;
        switch (type)
        {
            case FilterType.Lowpass: a0 = k * k * norm; a1 = 2.0f * a0; a2 = a0; break;
            case FilterType.Highpass: a0 = norm; a1 = -2.0f * a0; a2 = a0; break;
            case FilterType.Bandpass: a0 = k / q * norm; a1 = 0.0f; a2 = -a0; break;
            case FilterType.Notch: a0 = (1.0f + k * k) * norm; a1 = b1; a2 = a0; break;
        }
    }

    private void CalculateLowshelf(float k)
    {
        const float sqrt2 = 1.4142135623730951f;
        float v = (float)Maths.Pow(10.0f, Maths.Abs(gainDB) / 20.0f);
        float norm;
        if (gainDB >= 0.0f) {
            // boost
            norm = 1.0f / (1.0f + sqrt2 * k + k * k);
            a0 = (1.0f + (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
            a1 = 2.0f * (v * k * k - 1.0f) * norm;
            a2 = (1.0f - (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
            b1 = 2.0f * (k * k - 1.0f) * norm;
            b2 = (1.0f - sqrt2 * k + k * k) * norm;
        } else {
            // cut
            norm = 1.0f / (1.0f + (float)Maths.Sqrt(2.0f * v) * k + v * k * k);
            a0 = (1.0f + sqrt2 * k + k * k) * norm;
            a1 = 2.0f * (k * k - 1.0f) * norm;
            a2 = (1.0f - sqrt2 * k + k * k) * norm;
            b1 = 2.0f * (v * k * k - 1.0f) * norm;
            b2 = (1.0f - (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
        }
    }

    private void CalculateHighshelf(float k)
    {
        const float sqrt2 = 1.4142135623730951f;
        float v = (float)Maths.Pow(10.0f, Maths.Abs(gainDB) / 20.0f);
        float norm;
        if (gainDB >= 0) {
            // boost
            norm = 1.0f / (1.0f + sqrt2 * k + k * k);
            a0 = (v + (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
            a1 = 2.0f * (k * k - v) * norm;
            a2 = (v - (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
            b1 = 2.0f * (k * k - 1.0f) * norm;
            b2 = (1.0f - sqrt2 * k + k * k) * norm;
        } else {
            // cut
            norm = 1.0f / (v + (float)Maths.Sqrt(2.0f * v) * k + k * k);
            a0 = (1.0f + sqrt2 * k + k * k) * norm;
            a1 = 2.0f * (k * k - 1.0f) * norm;
            a2 = (1.0f - sqrt2 * k + k * k) * norm;
            b1 = 2.0f * (k * k - v) * norm;
            b2 = (v - (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
        }
    }

    private void CalculatePeak(float k)
    {
        float v = (float)Maths.Pow(10, Maths.Abs(gainDB) / 20.0f);
        float norm;
        if (gainDB >= 0.0f) {
            //boost
            norm = 1.0f / (1.0f + 1.0f / q * k + k * k);
            a0 = (1.0f + v / q * k + k * k) * norm;
            a1 = 2.0f * (k * k - 1.0f) * norm;
            a2 = (1.0f - v / q * k + k * k) * norm;
            b1 = a1;
            b2 = (1.0f - 1.0f / q * k + k * k) * norm;
        } else {
            //cut
            norm = 1.0f / (1.0f + v / q * k + k * k);
            a0 = (1.0f + 1.0f / q * k + k * k) * norm;
            a1 = 2.0f * (k * k - 1.0f) * norm;
            a2 = (1.0f - 1.0f / q * k + k * k) * norm;
            b1 = a1;
            b2 = (1.0f - v / q * k + k * k) * norm;
        }
    }
}
