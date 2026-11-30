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
    private float zm1;
    private float depth;
    private float lfoInc;
    private float lfoPhase;
    private float feedback;
    private float rate;
    private float minimum;
    private float maximum;
    private float min;
    private float max;
    private float sampleRate;
    private readonly AllPass[] _allpassDelay = new AllPass[6];

    private const float KDenorm = 1E-25f;

    /// <summary>Creates a phaser with default settings at 44100 Hz.</summary>
    public Phaser()
    {
        sampleRate = 44100f;
        feedback = 0.7f;
        lfoPhase = 0;
        depth = 1;
        zm1 = 0;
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
        float d = min + (max - min) * ((Maths.Sin(lfoPhase) + 1) / 2);
        lfoPhase += lfoInc;
        if (lfoPhase >= Maths.PI * 2)
            lfoPhase -= Maths.PI * 2;

        // Update filter coeffs
        for (int i = 0; i < _allpassDelay.Length; i++)
            _allpassDelay[i].Delay = d;

        // Calculate output
        float result = _allpassDelay[0].Process(
                       _allpassDelay[1].Process(
                       _allpassDelay[2].Process(
                       _allpassDelay[3].Process(
                       _allpassDelay[4].Process(
                       _allpassDelay[5].Process(KDenorm + x + zm1 * feedback))))));

        zm1 = (float)Math.Tanh(result);

        return (float)Math.Tanh(1.4f * (x + result * depth));
    }

    // The lowest normalised sweep position allowed, a couple of hertz at common rates.
    private const float MinSweep = 1E-4f;

    /// <summary>Converts the sweep range to the normalised positions the allpass stages use.</summary>
    private void Calculate()
    {
        min = Math.Max(minimum / (sampleRate / 2), MinSweep);
        max = Math.Max(maximum / (sampleRate / 2), MinSweep);
    }

    /// <summary>Converts the sweep speed to a phase step per sample.</summary>
    private void CalculateRate()
    {
        // A negative speed would only run the sweep backwards, and anything past Nyquist is no longer
        // a sweep, so both are clamped rather than let the phase run away from the wrap below.
        float clamped = Math.Clamp(rate, 0f, sampleRate / 2);
        lfoInc = 2 * (float)Maths.PI * (clamped / sampleRate);
    }

    /// <summary>The sample rate in hertz. Changing it rescales the sweep.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is NaN, infinite, zero or negative.</exception>
    public float SampleRate
    {
        get => sampleRate;
        set
        {
            if (!float.IsFinite(value) || value <= 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "The sample rate must be a positive, finite number.");

            sampleRate = value;
            CalculateRate();
            Calculate();
        }
    }

    /// <summary>How much of the shifted signal is mixed back in.</summary>
    public float Depth
    {
        get => depth;
        set => depth = RequireFinite(value, nameof(value));
    }

    /// <summary>How much output is fed back into the input.</summary>
    public float Feedback
    {
        get => feedback;
        set => feedback = RequireFinite(value, nameof(value));
    }

    /// <summary>
    /// Lowest frequency the sweep reaches, in hertz.
    /// </summary>
    public float Minimum
    {
        get => minimum;
        set
        {
            minimum = RequireFinite(value, nameof(value));
            Calculate();
        }
    }

    /// <summary>
    /// Highest frequency the sweep reaches, in hertz.
    /// </summary>
    public float Maximum
    {
        get => maximum;
        set
        {
            maximum = RequireFinite(value, nameof(value));
            Calculate();
        }
    }

    /// <summary>Sweep speed in hertz. The speed used is held between 0 and half the sample rate.</summary>
    public float Rate
    {
        get => rate;
        set
        {
            rate = RequireFinite(value, nameof(value));
            CalculateRate();
        }
    }

    /// <summary>
    /// Throws if <paramref name="value"/> is NaN or infinite. Either would reach the allpass state and
    /// stay there, so the effect would be silence or noise until it was rebuilt.
    /// </summary>
    private static float RequireFinite(float value, string name)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(name, value, "The value must be a finite number.");
        return value;
    }

    private class AllPass
    {
        private float _delay;
        private float _a1, _zm1;
        private float _sampleRate;

        public AllPass()
        {
            _a1 = 0;
            _zm1 = 0;
            _delay = 0;
            _sampleRate = 44100f;
        }

        public float Process(float x)
        {
            float result = x * -_a1 + _zm1;
            _zm1 = result * _a1 + x;
            return result;
        }

        public float SampleRate
        {
            get => _sampleRate;
            set => _sampleRate = value;
        }

        public float Delay
        {
            get => _delay;
            set
            {
                _delay = value;
                _a1 = (1 - value) / (1 + value);
            }
        }
    }
}
