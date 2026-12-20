// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.
//
// Phaser built on TPT one-pole allpass stages (Zavalishin, "The Art of VA Filter Design", ch. 3 and 5), after
// J. O. Smith, "Physical Audio Signal Processing", "Phasing with First-Order Allpass Filters".

using System;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>Multi-stage first-order TPT allpass phaser with swept exponential tuning and feedback.</summary>
public sealed class Phaser
{
    private const int MinStages = 2;
    private const int MaxStages = 12;
    private const float MinFrequencyHz = 10.0f;
    private const float MaxFrequencyRatio = 0.45f;
    private const float MaxFeedbackMagnitude = 0.95f;
    private const float SmoothingTimeSeconds = 0.010f;
    private const float DenormalThreshold = 1e-20f;

    // Sized for the maximum stage count up front so changing Stages never allocates on the audio thread.
    private readonly float[] _states = new float[MaxStages];

    private float _sampleRate = 48000.0f;
    private float _depth = 1.0f;
    private float _feedback = 0.7f;
    private float _minimum = 440.0f;
    private float _maximum = 1600.0f;
    private float _rate = 5.0f;
    private int _stages = 6;
    private float _phaseOffset;

    private float _cachedSampleRate;
    private float _smoothAlpha;
    private float _smoothMin;
    private float _smoothMax;
    private float _smoothDepth;
    private float _smoothFeedback;
    private float _lastWet;
    private float _lastG;
    private double _lfoPhase;
    private float _currentFrequency;
    private int _previousStages;

    /// <summary>Initializes a new phaser in the reset state.</summary>
    public Phaser() => Reset();

    /// <summary>Sample rate in hertz. Must be finite and greater than zero.</summary>
    public float SampleRate
    {
        get => _sampleRate;
        set
        {
            if (!float.IsFinite(value) || value <= 0.0f)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Sample rate must be finite and greater than zero.");

            _sampleRate = value;
        }
    }

    /// <summary>Wet mix depth, clamped internally to [0, 1].</summary>
    public float Depth
    {
        get => _depth;
        set => _depth = RequireFinite(value, nameof(value));
    }

    /// <summary>Feedback from the end of the allpass chain back to its input, clamped internally to [-0.95, 0.95].</summary>
    public float Feedback
    {
        get => _feedback;
        set => _feedback = RequireFinite(value, nameof(value));
    }

    /// <summary>Lower tuning frequency bound in hertz.</summary>
    public float Minimum
    {
        get => _minimum;
        set => _minimum = RequireFinite(value, nameof(value));
    }

    /// <summary>Upper tuning frequency bound in hertz.</summary>
    public float Maximum
    {
        get => _maximum;
        set => _maximum = RequireFinite(value, nameof(value));
    }

    /// <summary>LFO sweep rate in hertz. Zero holds a static filter.</summary>
    public float Rate
    {
        get => _rate;
        set => _rate = RequireFinite(value, nameof(value));
    }

    /// <summary>Number of allpass stages, clamped internally to [2, 12] and rounded down to even.</summary>
    public int Stages
    {
        get => _stages;
        set => _stages = value;
    }

    /// <summary>LFO phase offset in degrees.</summary>
    public float PhaseOffset
    {
        get => _phaseOffset;
        set => _phaseOffset = RequireFinite(value, nameof(value));
    }

    /// <summary>Smoothed tuning frequency in hertz used for the current sample.</summary>
    public float CurrentFrequency => _currentFrequency;

    /// <summary>Clears filter and feedback state, snaps smoothed parameters to targets, and resets the LFO phase to 0.</summary>
    public void Reset()
    {
        Array.Clear(_states, 0, _states.Length);
        _lastWet = 0.0f;
        _lastG = 0.0f;
        _lfoPhase = 0.0;

        float sampleRate = _sampleRate;
        _cachedSampleRate = sampleRate;
        _smoothAlpha = ComputeSmoothingAlpha(sampleRate);

        GetClampedTargets(sampleRate, out _smoothMin, out _smoothMax, out _smoothDepth, out _smoothFeedback);
        _previousStages = ClampStages(_stages);
        _currentFrequency = EvaluateSweepFrequency(_smoothMin, _smoothMax, _lfoPhase, _phaseOffset);
    }

    /// <summary>Processes one input sample through the phaser.</summary>
    public float Process(float x)
    {
        float sampleRate = _sampleRate;

        if (sampleRate != _cachedSampleRate)
        {
            _cachedSampleRate = sampleRate;
            _smoothAlpha = ComputeSmoothingAlpha(sampleRate);

            GetFrequencyBounds(sampleRate, out float minBound, out float maxBound);
            _smoothMin = Math.Clamp(_smoothMin, minBound, maxBound);
            _smoothMax = Math.Clamp(_smoothMax, minBound, maxBound);
        }

        GetClampedTargets(sampleRate, out float targetMin, out float targetMax, out float targetDepth, out float targetFeedback);

        float alpha = _smoothAlpha;
        _smoothMin += alpha * (targetMin - _smoothMin);
        _smoothMax += alpha * (targetMax - _smoothMax);
        _smoothDepth += alpha * (targetDepth - _smoothDepth);
        _smoothFeedback += alpha * (targetFeedback - _smoothFeedback);

        int stages = ClampStages(_stages);
        if (stages < _previousStages)
        {
            for (int i = stages; i < _previousStages; i++)
                _states[i] = 0.0f;
        }
        _previousStages = stages;

        // Evaluate before advancing phase so the first sample after Reset sits at Minimum.
        float frequency = EvaluateSweepFrequency(_smoothMin, _smoothMax, _lfoPhase, _phaseOffset);
        _currentFrequency = frequency;

        float g = MathF.Tan(MathF.PI * frequency / sampleRate);
        float bigG = g / (1.0f + g);

        // Preserve stage energy (s^2 / g) across cutoff changes so rapid LFO modulation stays passive.
        float scale = (_lastG > 0.0f && g != _lastG) ? MathF.Sqrt(g / _lastG) : 1.0f;
        if (g > 0.0f)
            _lastG = g;

        float signal = x + _smoothFeedback * _lastWet;
        for (int i = 0; i < stages; i++)
        {
            float state = _states[i] * scale;
            float v = (signal - state) * bigG;
            float lp = v + state;
            _states[i] = FlushDenormal(lp + v);
            signal = 2.0f * lp - signal;
        }

        _lastWet = FlushDenormal(signal);

        float rate = Math.Clamp(_rate, 0.0f, 0.5f * sampleRate);
        _lfoPhase += rate / (double)sampleRate;
        if (_lfoPhase >= 1.0)
            _lfoPhase -= 1.0;

        return (x + _smoothDepth * signal) / (1.0f + _smoothDepth);
    }

    internal static float RequireFinite(float value, string name)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, value, "Value must be finite.");

        return value;
    }

    private void GetClampedTargets(float sampleRate, out float minFreq, out float maxFreq, out float depth, out float feedback)
    {
        GetFrequencyBounds(sampleRate, out float minBound, out float maxBound);
        minFreq = Math.Clamp(_minimum, minBound, maxBound);
        maxFreq = Math.Clamp(_maximum, minBound, maxBound);

        if (minFreq > maxFreq)
            (minFreq, maxFreq) = (maxFreq, minFreq);

        depth = Math.Clamp(_depth, 0.0f, 1.0f);
        feedback = Math.Clamp(_feedback, -MaxFeedbackMagnitude, MaxFeedbackMagnitude);
    }

    private static void GetFrequencyBounds(float sampleRate, out float minBound, out float maxBound)
    {
        maxBound = MaxFrequencyRatio * sampleRate;
        // Guards Math.Clamp when a tiny SampleRate puts 0.45 * SampleRate below 10 Hz.
        minBound = MathF.Min(MinFrequencyHz, maxBound);
    }

    private static int ClampStages(int stages) => Math.Clamp(stages, MinStages, MaxStages) & ~1;

    private static float ComputeSmoothingAlpha(float sampleRate)
        => (float)(1.0 - Math.Exp(-1.0 / (SmoothingTimeSeconds * (double)sampleRate)));

    private static float EvaluateSweepFrequency(float minFreq, float maxFreq, double lfoPhase, float phaseOffsetDegrees)
    {
        if (minFreq >= maxFreq || minFreq <= 0.0f)
            return minFreq;

        double phase = lfoPhase + phaseOffsetDegrees / 360.0;
        double u = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * phase);
        float frequency = (float)(minFreq * Math.Pow((double)maxFreq / minFreq, u));
        return Math.Clamp(frequency, minFreq, maxFreq);
    }

    private static float FlushDenormal(float value)
        => MathF.Abs(value) < DenormalThreshold ? 0.0f : value;
}
