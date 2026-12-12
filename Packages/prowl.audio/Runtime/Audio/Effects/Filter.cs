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
    private FilterType _type;
    private int _sampleRate;
    private float _frequency;
    private float _q;
    private float _gainDB;
    private float _a0;
    private float _a1;
    private float _a2;
    private float _b1;
    private float _b2;
    // One delay pair per channel. A biquad carries state, so running an interleaved stereo stream
    // through a single pair is not a stereo filter, it is one filter fed two unrelated signals.
    private float[] _z1;
    private float[] _z2;

    /// <summary>
    /// Which response this filter has. Changing it re-picks the coefficient set and leaves the delay
    /// state alone, so a live filter can change shape without restarting.
    /// </summary>
    public FilterType Type
    {
        get => _type;
        set
        {
            if (_type == value)
                return;

            _type = value;
            Recalculate();
        }
    }
    
    /// <summary>Cutoff or centre frequency, clamped to the range the coefficients stay stable over.</summary>
    public float Frequency
    {
        get => _frequency;
        set
        {
            _frequency = ClampFrequency(value);
            Recalculate();
        }
    }

    /// <summary>Resonance. Clamped away from zero, which the coefficients divide by.</summary>
    public float Q
    {
        get => _q;
        set
        {
            _q = ClampQ(value);
            Recalculate();
        }
    }

    /// <summary>Shelf or peak gain in decibels. Negative cuts, positive boosts. Only the Lowshelf,
    /// Highshelf and Peak types use it.</summary>
    public float GainDB
    {
        get => _gainDB;
        set
        {
            _gainDB = value;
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
        this._type = type;
        this._sampleRate = sampleRate > 0 ? sampleRate : AudioContext.SampleRate;
        this._frequency = ClampFrequency(frequency);
        this._q = ClampQ(q);
        this._gainDB = gainDB;
        AllocateState(channels > 0 ? channels : AudioContext.Channels);
        Recalculate();
    }

    // The coefficients run the frequency through tan(pi * f / sampleRate), which runs away as it
    // approaches Nyquist, so the top of the range keeps a margin below it.
    private float ClampFrequency(float value) => Maths.Clamp(value, 1.0f, _sampleRate * 0.49f);

    private static float ClampQ(float value) => Maths.Max(value, 0.01f);

    /// <summary>Filters one sample of a single stream, using the first channel's state.</summary>
    public float Process(float input)
    {
        float output = input * _a0 + _z1[0];
        _z1[0] = input * _a1 + _z2[0] - _b1 * output;
        _z2[0] = input * _a2 - _b2 * output;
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
        if (channels > _z1.Length)
            throw new ArgumentOutOfRangeException(nameof(channels), channels, $"The filter was built for {_z1.Length} channels.");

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
                float output = input * _a0 + _z1[channel];
                _z1[channel] = input * _a1 + _z2[channel] - _b1 * output;
                _z2[channel] = input * _a2 - _b2 * output;
                framesOut[i] = output;
            }
        }
    }

    private void AllocateState(int channels)
    {
        _z1 = new float[Math.Max(1, channels)];
        _z2 = new float[Math.Max(1, channels)];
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
        float k = (float)Maths.Tan(Maths.PI * _frequency / _sampleRate);
        switch (_type)
        {
            case FilterType.Lowshelf: CalculateLowshelf(k); return;
            case FilterType.Highshelf: CalculateHighshelf(k); return;
            case FilterType.Peak: CalculatePeak(k); return;
        }

        float norm = 1.0f / (1.0f + k / _q + k * k);
        _b1 = 2.0f * (k * k - 1.0f) * norm;
        _b2 = (1.0f - k / _q + k * k) * norm;
        switch (_type)
        {
            case FilterType.Lowpass: _a0 = k * k * norm; _a1 = 2.0f * _a0; _a2 = _a0; break;
            case FilterType.Highpass: _a0 = norm; _a1 = -2.0f * _a0; _a2 = _a0; break;
            case FilterType.Bandpass: _a0 = k / _q * norm; _a1 = 0.0f; _a2 = -_a0; break;
            case FilterType.Notch: _a0 = (1.0f + k * k) * norm; _a1 = _b1; _a2 = _a0; break;
        }
    }

    private void CalculateLowshelf(float k)
    {
        const float Sqrt2 = 1.4142135623730951f;
        float v = (float)Maths.Pow(10.0f, Maths.Abs(_gainDB) / 20.0f);
        float norm;
        if (_gainDB >= 0.0f) {
            // boost
            norm = 1.0f / (1.0f + Sqrt2 * k + k * k);
            _a0 = (1.0f + (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
            _a1 = 2.0f * (v * k * k - 1.0f) * norm;
            _a2 = (1.0f - (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
            _b1 = 2.0f * (k * k - 1.0f) * norm;
            _b2 = (1.0f - Sqrt2 * k + k * k) * norm;
        } else {
            // cut
            norm = 1.0f / (1.0f + (float)Maths.Sqrt(2.0f * v) * k + v * k * k);
            _a0 = (1.0f + Sqrt2 * k + k * k) * norm;
            _a1 = 2.0f * (k * k - 1.0f) * norm;
            _a2 = (1.0f - Sqrt2 * k + k * k) * norm;
            _b1 = 2.0f * (v * k * k - 1.0f) * norm;
            _b2 = (1.0f - (float)Maths.Sqrt(2.0f * v) * k + v * k * k) * norm;
        }
    }

    private void CalculateHighshelf(float k)
    {
        const float Sqrt2 = 1.4142135623730951f;
        float v = (float)Maths.Pow(10.0f, Maths.Abs(_gainDB) / 20.0f);
        float norm;
        if (_gainDB >= 0) {
            // boost
            norm = 1.0f / (1.0f + Sqrt2 * k + k * k);
            _a0 = (v + (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
            _a1 = 2.0f * (k * k - v) * norm;
            _a2 = (v - (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
            _b1 = 2.0f * (k * k - 1.0f) * norm;
            _b2 = (1.0f - Sqrt2 * k + k * k) * norm;
        } else {
            // cut
            norm = 1.0f / (v + (float)Maths.Sqrt(2.0f * v) * k + k * k);
            _a0 = (1.0f + Sqrt2 * k + k * k) * norm;
            _a1 = 2.0f * (k * k - 1.0f) * norm;
            _a2 = (1.0f - Sqrt2 * k + k * k) * norm;
            _b1 = 2.0f * (k * k - v) * norm;
            _b2 = (v - (float)Maths.Sqrt(2.0f * v) * k + k * k) * norm;
        }
    }

    private void CalculatePeak(float k)
    {
        float v = (float)Maths.Pow(10, Maths.Abs(_gainDB) / 20.0f);
        float norm;
        if (_gainDB >= 0.0f) {
            //boost
            norm = 1.0f / (1.0f + 1.0f / _q * k + k * k);
            _a0 = (1.0f + v / _q * k + k * k) * norm;
            _a1 = 2.0f * (k * k - 1.0f) * norm;
            _a2 = (1.0f - v / _q * k + k * k) * norm;
            _b1 = _a1;
            _b2 = (1.0f - 1.0f / _q * k + k * k) * norm;
        } else {
            //cut
            norm = 1.0f / (1.0f + v / _q * k + k * k);
            _a0 = (1.0f + 1.0f / _q * k + k * k) * norm;
            _a1 = 2.0f * (k * k - 1.0f) * norm;
            _a2 = (1.0f - 1.0f / _q * k + k * k) * norm;
            _b1 = _a1;
            _b2 = (1.0f - v / _q * k + k * k) * norm;
        }
    }
}
