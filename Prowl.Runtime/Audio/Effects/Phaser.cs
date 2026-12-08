// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

// based on https://www.musicdsp.org/en/latest/Effects/78-phaser-code.html
//     purpose: Phaser is a six stage phase shifter, intended to reproduce the
//              sound of a traditional analogue phaser effect.
//      Author: Thaddy de Koning, based on a musicdsp.pdf C++ Phaser by
//              Ross Bencina.http://www.musicdsp.org/musicdsp.pdf
//   Copyright: This version (c) 2003, Thaddy de Koning
//              Copyrighted Freeware

//     Remarks: his implementation uses six first order all-pass filters in
//              series, with delay time modulated by a sinusoidal.
//              This implementation was created to be clear, not efficient.
//              Obvious modifications include using a table lookup for the lfo,
//              not updating the filter delay times every sample, and not
//              tuning all of the filters to the same delay time.

//              It sounds sensationally good!

using System;

using Prowl.Vector;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>A phaser: a bank of allpass filters whose centre frequency is swept by a low frequency oscillator. Processes one channel; use one instance per channel.</summary>
public sealed class Phaser
{
    private float _zm1;
    private float _depth;
    private float _lfoInc;
    private float _lfoPhase;
    private float _feedback;
    private float _rate;
    private float _minimum;
    private float _maximum;
    private float _min;
    private float _max;
    private float _sampleRate;
    private readonly AllPass[] _allpassDelay = new AllPass[6];

    private const float KDenorm = 1E-25f;

    /// <summary>Creates a phaser with default settings at 44100 Hz.</summary>
    public Phaser()
    {
        _sampleRate = 44100f;
        _feedback = 0.7f;
        _depth = 1;
        Minimum = 440f;
        Maximum = 1600f;
        Rate = 5f;
        for (int i = 0; i < _allpassDelay.Length; i++)
            _allpassDelay[i] = new AllPass();
    }

    /// <summary>Runs one sample through the phaser.</summary>
    /// <param name="x">The input sample.</param>
    /// <returns>The processed sample.</returns>
    public float Process(float x)
    {
        // Calculate and update phaser sweep LFO
        float d = _min + (_max - _min) * ((Maths.Sin(_lfoPhase) + 1) / 2);
        _lfoPhase += _lfoInc;
        if (_lfoPhase >= Maths.PI * 2)
            _lfoPhase -= Maths.PI * 2;

        // Update filter coeffs
        for (int i = 0; i < _allpassDelay.Length; i++)
            _allpassDelay[i].SetDelay(d);

        // Calculate output
        float result = _allpassDelay[0].Process(
                       _allpassDelay[1].Process(
                       _allpassDelay[2].Process(
                       _allpassDelay[3].Process(
                       _allpassDelay[4].Process(
                       _allpassDelay[5].Process(KDenorm + x + _zm1 * _feedback))))));

        _zm1 = (float)Math.Tanh(result);

        return (float)Math.Tanh(1.4f * (x + result * _depth));
    }

    // The lowest normalised sweep position allowed, a couple of hertz at common rates.
    private const float MinSweep = 1E-4f;

    /// <summary>Converts the sweep range to the normalised positions the allpass stages use.</summary>
    private void Calculate()
    {
        _min = Math.Max(_minimum / (_sampleRate / 2), MinSweep);
        _max = Math.Max(_maximum / (_sampleRate / 2), MinSweep);
    }

    /// <summary>Converts the sweep speed to a phase step per sample.</summary>
    private void CalculateRate()
    {
        // A negative speed would only run the sweep backwards, and anything past Nyquist is no longer
        // a sweep, so both are clamped rather than let the phase run away from the wrap below.
        float clamped = Math.Clamp(_rate, 0f, _sampleRate / 2);
        _lfoInc = 2 * (float)Maths.PI * (clamped / _sampleRate);
    }

    /// <summary>The sample rate in hertz. Changing it rescales the sweep.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is NaN, infinite, zero or negative.</exception>
    public float SampleRate
    {
        get => _sampleRate;
        set
        {
            if (!float.IsFinite(value) || value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "The sample rate must be a positive, finite number.");

            _sampleRate = value;
            CalculateRate();
            Calculate();
        }
    }

    /// <summary>How much of the shifted signal is mixed back in.</summary>
    public float Depth
    {
        get => _depth;
        set => _depth = RequireFinite(value, nameof(value));
    }

    /// <summary>How much output is fed back into the input.</summary>
    public float Feedback
    {
        get => _feedback;
        set => _feedback = RequireFinite(value, nameof(value));
    }

    /// <summary>
    /// Lowest frequency the sweep reaches, in hertz.
    /// </summary>
    public float Minimum
    {
        get => _minimum;
        set
        {
            _minimum = RequireFinite(value, nameof(value));
            Calculate();
        }
    }

    /// <summary>
    /// Highest frequency the sweep reaches, in hertz.
    /// </summary>
    public float Maximum
    {
        get => _maximum;
        set
        {
            _maximum = RequireFinite(value, nameof(value));
            Calculate();
        }
    }

    /// <summary>Sweep speed in hertz. The speed used is held between 0 and half the sample rate.</summary>
    public float Rate
    {
        get => _rate;
        set
        {
            _rate = RequireFinite(value, nameof(value));
            CalculateRate();
        }
    }

    /// <summary>
    /// Throws if <paramref name="value"/> is NaN or infinite. Either would reach the allpass state and
    /// stay there, so the effect would be silence or noise until it was rebuilt.
    /// </summary>
    internal static float RequireFinite(float value, string name)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, value, "The value must be a finite number.");
        return value;
    }

    private class AllPass
    {
        private float _a1, _zm1;

        public float Process(float x)
        {
            float result = x * -_a1 + _zm1;
            _zm1 = result * _a1 + x;
            return result;
        }

        public void SetDelay(float delay) => _a1 = (1 - delay) / (1 + delay);
    }
}
