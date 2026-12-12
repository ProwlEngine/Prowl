// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

//  Verblib version 0.5 - 2022-10-25
//
//  Philip Bennefall - philip@blastbay.com
//
//  This reverb is based on Freeverb, a public domain reverb written by Jezar at Dreampoint.
//
//  IMPORTANT: The reverb currently only works with 1 or 2 channels, at sample rates of 22050 HZ and above.

using System;
using System.Runtime.CompilerServices;

using Prowl.Vector;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>A Freeverb style reverb built from parallel comb filters feeding series allpass filters. Works with one or two channels at sample rates of 22050 Hz and above.</summary>
public class Reverb
{
    private const int MAX_SAMPLERATE_MULTIPLIER = 4;
    private const float SILENCE_THRESHOLD = 80.0f; /* In dB (absolute). */
    private const int NUM_COMBS = 8;
    private const int NUM_ALLPASSES = 4;
    private const float MUTED = 0.0f;
    private const float FIXED_GAIN = 0.015f;
    private const float SCALE_WET = 3.0f;
    private const float SCALE_DRY = 2.0f;
    private const float SCALE_DAMP = 0.8f;
    private const float SCALE_ROOM = 0.28f;
    private const float OFFSET_ROOM = 0.7f;
    private const float INITIAL_ROOM = 0.5f;
    private const float INITIAL_DAMP = 0.25f;
    private const float INITIAL_WET = 1.0f / SCALE_WET;
    private const float INITIAL_DRY = 0.0f;
    private const float INITIAL_WIDTH = 1.0f;
    private const float INITIAL_INPUT_WIDTH = 0.0f;
    private const float INITIAL_MODE = 0.0f;
    private const float FREEZE_MODE = 0.5f;
    private const int STEREO_SPREAD = 23;

    private static readonly int[] s_combTuning = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
    private static readonly int[] s_allPassTuning = [556, 441, 341, 225];

    private uint _channels;
    private float _gain;
    private float _roomsize, _roomsize1;
    private float _damp, _damp1;
    private float _wet, _wet1, _wet2;
    private float _dry;
    private float _width;
    private float _input_width;
    private float _mode;

    private CombFilter[] _combL;
    private CombFilter[] _combR;

    private AllPassFilter[] _allpassL;
    private AllPassFilter[] _allpassR;

    /// <summary>
    /// Apparent size of the space, 0 to 1. Clamped, because the comb feedback is derived from it and
    /// a value past 1 gives a room that returns more than it was given.
    /// </summary>
    public float RoomSize
    {
        get => (_roomsize - OFFSET_ROOM) / SCALE_ROOM;
        set
        {
            _roomsize = (Maths.Clamp(value, 0.0f, 1.0f) * SCALE_ROOM) + OFFSET_ROOM;
            Update();
        }
    }

    /// <summary>How quickly high frequencies are absorbed, from 0 to 1.</summary>
    public float Damping
    {
        get => _damp / SCALE_DAMP;
        set
        {
            _damp = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_DAMP;
            Update();
        }
    }

    /// <summary>Level of the reverberated signal, from 0 to 1.</summary>
    public float Wet
    {
        get => _wet / SCALE_WET;
        set
        {
            _wet = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_WET;
            Update();
        }
    }

    /// <summary>Level of the untouched signal, from 0 to 1.</summary>
    public float Dry
    {
        get => _dry / SCALE_DRY;
        set => _dry = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_DRY;
    }

    /// <summary>Stereo spread of the reverb tail, from 0 to 1.</summary>
    public float Width
    {
        get => _width;
        set
        {
            _width = Maths.Clamp(value, 0.0f, 1.0f);
            Update();
        }
    }

    /// <summary>Widens or narrows the stereo image going in. 0 sums it to mono.</summary>
    public float InputWidth
    {
        get => _input_width;
        set => _input_width = Maths.Max(0.0f, value);
    }

    /// <summary>1 holds the tail forever instead of letting it decay; 0 is normal operation.</summary>
    public float Mode
    {
        get => _mode >= FREEZE_MODE ? 1.0f : 0.0f;
        set
        {
            _mode = value;
            Update();
        }
    }

    /// <summary>
    /// How long the tail takes to fall below audibility, in frames. Zero means it never does, which
    /// is what freezing asks for and what a room that returns every pass unattenuated amounts to.
    /// </summary>
    public ulong DecayTimeInFrames
    {
        get
        {
            if (_mode >= FREEZE_MODE)
            {
                return 0; /* Freeze mode creates an infinite decay. */
            }

            /* Attenuation per pass through the comb, in decibels. Maths.Log is the natural log, and a
               decibel figure needs log10, so this was reading about 2.3 times short. */
            float attenuation = Maths.Abs(-20.0f * MathF.Log10(1.0f / _roomsize1));

            /* A room size of 1 loses nothing per pass, so the log is zero and the tail is endless. */
            if (_roomsize1 <= 0.0f || attenuation <= 0.0f || !float.IsFinite(attenuation))
            {
                return 0;
            }

            float decay = SILENCE_THRESHOLD / attenuation;
            decay *= (float)(_combR[7].Bufsize * 2);

            return float.IsFinite(decay) && decay > 0.0f ? (ulong)decay : 0;
        }
    }

    /// <summary>Creates a reverb for a sample rate and channel count.</summary>
    /// <param name="sampleRate">The sample rate in hertz.</param>
    /// <param name="channels">The number of interleaved channels. Must be 1 or 2.</param>
    /// <exception cref="ArgumentException"><paramref name="channels"/> is not 1 or 2.</exception>
    public Reverb(uint sampleRate, uint channels)
    {
        if (channels != 1 && channels != 2)
        {
            throw new ArgumentException("Currently supports only 1 or 2 channels");
        }
        if (sampleRate < 22050)
        {
            throw new ArgumentException("The minimum supported sample rate is 22050 HZ");
        }
        else if (sampleRate > 44100 * MAX_SAMPLERATE_MULTIPLIER)
        {
            throw new ArgumentException("The sample rate is too high");
        }

        this._channels = channels;

        _combL = new CombFilter[NUM_COMBS];
        _combR = new CombFilter[NUM_COMBS];

        /* Allpass filters */
        _allpassL = new AllPassFilter[NUM_ALLPASSES];
        _allpassR = new AllPassFilter[NUM_ALLPASSES];

        for (int i = 0; i < NUM_COMBS; i++)
        {
            int tuning = s_combTuning[i];
            _combL[i].Initialize(tuning * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning));
            _combR[i].Initialize((tuning + STEREO_SPREAD) * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning + STEREO_SPREAD));
        }
        for (int i = 0; i < NUM_ALLPASSES; i++)
        {
            int tuning = s_allPassTuning[i];
            _allpassL[i].Initialize(tuning * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning));
            _allpassR[i].Initialize((tuning + STEREO_SPREAD) * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning + STEREO_SPREAD));
        }

        /* Set default values. */
        for (int i = 0; i < NUM_ALLPASSES; i++)
        {
            _allpassL[i].Feedback = 0.5f;
            _allpassR[i].Feedback = 0.5f;
        }

        Wet = INITIAL_WET;
        RoomSize = INITIAL_ROOM;
        Dry = INITIAL_DRY;
        Damping = INITIAL_DAMP;
        Width = INITIAL_WIDTH;
        InputWidth = INITIAL_INPUT_WIDTH;
        Mode = INITIAL_MODE;

        /* The buffers will be full of rubbish - so we MUST mute them. */
        Mute();
    }

    /// <summary>
    /// Runs the reverb over interleaved audio, replacing whatever <paramref name="outputBuffer"/> held.
    /// </summary>
    /// <param name="inputBuffer">The interleaved input samples.</param>
    /// <param name="outputBuffer">The interleaved buffer that receives the processed samples.</param>
    /// <param name="frames">How many frames to process. Clamped to what both buffers can hold.</param>
    public void Process(ReadOnlySpan<float> inputBuffer, Span<float> outputBuffer, uint frames)
    {
        int i;
        float outL, outR, input;

        int frameSize = (int)Math.Max(1u, _channels);
        uint available = (uint)(Math.Min(inputBuffer.Length, outputBuffer.Length) / frameSize);

        if (frames > available)
            frames = available;

        if (_channels == 1)
        {
            while (frames-- > 0)
            {
                outL = 0.0f;
                input = (inputBuffer[0] * 2.0f) * _gain;

                /* Accumulate comb filters in parallel. */
                for (i = 0; i < NUM_COMBS; i++)
                {
                    outL += _combL[i].Process(input);
                }

                /* Feed through allpasses in series. */
                for (i = 0; i < NUM_ALLPASSES; i++)
                {
                    outL = _allpassL[i].Process(outL);
                }

                /* Calculate output REPLACING anything already there. */
                outputBuffer[0] = outL * _wet1 + inputBuffer[0] * _dry;

                /* Increment sample pointers. */
                inputBuffer = inputBuffer[1..];
                outputBuffer = outputBuffer[1..];
            }
        }
        else if (_channels == 2)
        {
            if (_input_width > 0.0f) /* Stereo input is widened or narrowed. */
            {

                /*
                * The stereo mid/side code is derived from:
                * https://www.musicdsp.org/en/latest/Effects/256-stereo-width-control-obtained-via-transfromation-matrix.html
                * The description of the code on the above page says:
                *
                * This work is hereby placed in the public domain for all purposes, including
                * use in commercial applications.
                */

                float tmp = 1.0f / (float)Maths.Max(1 + _input_width, 2);
                float coef_mid = 1 * tmp;
                float coef_side = _input_width * tmp;

                while (frames-- > 0)
                {
                    float mid = (inputBuffer[0] + inputBuffer[1]) * coef_mid;
                    float side = (inputBuffer[1] - inputBuffer[0]) * coef_side;
                    float input_left = (mid - side) * (_gain * 2.0f);
                    float input_right = (mid + side) * (_gain * 2.0f);

                    outL = outR = 0.0f;

                    /* Accumulate comb filters in parallel. */
                    for (i = 0; i < NUM_COMBS; i++)
                    {
                        outL += _combL[i].Process(input_left);
                        outR += _combR[i].Process(input_right);
                    }

                    /* Feed through allpasses in series. */
                    for (i = 0; i < NUM_ALLPASSES; i++)
                    {
                        outL = _allpassL[i].Process(outL);
                        outR = _allpassR[i].Process(outR);
                    }

                    /* Calculate output REPLACING anything already there. */
                    outputBuffer[0] = outL * _wet1 + outR * _wet2 + inputBuffer[0] * _dry;
                    outputBuffer[1] = outR * _wet1 + outL * _wet2 + inputBuffer[1] * _dry;

                    /* Increment sample pointers. */
                    inputBuffer = inputBuffer[2..];
                    outputBuffer = outputBuffer[2..];
                }
            }
            else /* Stereo input is summed to mono. */
            {
                while (frames-- > 0)
                {
                    outL = outR = 0.0f;
                    input = (inputBuffer[0] + inputBuffer[1]) * _gain;

                    /* Accumulate comb filters in parallel. */
                    for (i = 0; i < NUM_COMBS; i++)
                    {
                        outL += _combL[i].Process(input);
                        outR += _combR[i].Process(input);
                    }

                    /* Feed through allpasses in series. */
                    for (i = 0; i < NUM_ALLPASSES; i++)
                    {
                        outL = _allpassL[i].Process(outL);
                        outR = _allpassR[i].Process(outR);
                    }

                    /* Calculate output REPLACING anything already there. */
                    outputBuffer[0] = outL * _wet1 + outR * _wet2 + inputBuffer[0] * _dry;
                    outputBuffer[1] = outR * _wet1 + outL * _wet2 + inputBuffer[1] * _dry;

                    /* Increment sample pointers. */
                    inputBuffer = inputBuffer[2..];
                    outputBuffer = outputBuffer[2..];
                }
            }
        }
    }

    private void Update()
    {
        /* Recalculate internal values after parameter change. */
        int i;

        _wet1 = _wet * (_width / 2.0f + 0.5f);
        _wet2 = _wet * ((1.0f - _width) / 2.0f);

        if (_mode >= FREEZE_MODE)
        {
            _roomsize1 = 1.0f;
            _damp1 = 0.0f;
            _gain = MUTED;
        }
        else
        {
            _roomsize1 = _roomsize;
            _damp1 = _damp;
            _gain = FIXED_GAIN;
        }

        for (i = 0; i < NUM_COMBS; i++)
        {
            _combL[i].Feedback = _roomsize1;
            _combR[i].Feedback = _roomsize1;
            _combL[i].SetDamp(_damp1);
            _combR[i].SetDamp(_damp1);
        }
    }

    private void Mute()
    {
        int i;
        if (Mode >= FREEZE_MODE)
        {
            return;
        }

        for (i = 0; i < NUM_COMBS; i++)
        {
            _combL[i].Mute();
            _combR[i].Mute();
        }
        for (i = 0; i < NUM_ALLPASSES; i++)
        {
            _allpassL[i].Mute();
            _allpassR[i].Mute();
        }
    }

    private static int GetScaledBufferSize(uint sampleRate, int value) => (int)MathF.Max(1.0f, value * (sampleRate / 44100.0f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Undenormalize(float sample)
    {
        sample += 1.0f;
        sample -= 1.0f;
        return sample;
    }

    private struct AllPassFilter
    {
        public float[] Buffer;
        public float Feedback;
        public int Bufsize;
        public int Bufidx;

        public void Initialize(int bufferSize, int size)
        {
            Buffer = new float[bufferSize];
            Bufsize = size;
            Bufidx = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input)
        {
            float output;
            float bufout;

            bufout = Buffer[Bufidx];
            bufout = Undenormalize(bufout);

            output = -input + bufout;
            Buffer[Bufidx] = input + (bufout * Feedback);

            if (++Bufidx >= Bufsize)
            {
                Bufidx = 0;
            }

            return output;
        }

        public void Mute() => Array.Clear(Buffer, 0, Bufsize);
    }

    private struct CombFilter
    {
        public float[] Buffer;
        public float Feedback;
        public float Filterstore;
        public float Damp1;
        public float Damp2;
        public int Bufsize;
        public int Bufidx;

        public void Initialize(int bufferSize, int size)
        {
            Buffer = new float[bufferSize];
            Bufsize = size;
            Filterstore = 0.0f;
            Bufidx = 0;
        }

        public void Mute() => Array.Clear(Buffer, 0, Bufsize);

        public void SetDamp(float val)
        {
            Damp1 = val;
            Damp2 = 1.0f - val;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input)
        {
            float output;

            output = Buffer[Bufidx];
            output = Undenormalize(output);

            Filterstore = (output * Damp2) + (Filterstore * Damp1);
            Filterstore = Undenormalize(Filterstore);

            Buffer[Bufidx] = input + (Filterstore * Feedback);

            if (++Bufidx >= Bufsize)
            {
                Bufidx = 0;
            }

            return output;
        }
    }
}
