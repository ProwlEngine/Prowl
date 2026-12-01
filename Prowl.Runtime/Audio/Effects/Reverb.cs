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

    private uint channels;
    private float gain;
    private float roomsize, roomsize1;
    private float damp, damp1;
    private float wet, wet1, wet2;
    private float dry;
    private float width;
    private float input_width;
    private float mode;

    private CombFilter[] combL;
    private CombFilter[] combR;

    private AllPassFilter[] allpassL;
    private AllPassFilter[] allpassR;

    /// <summary>
    /// Apparent size of the space, 0 to 1. Clamped, because the comb feedback is derived from it and
    /// a value past 1 gives a room that returns more than it was given.
    /// </summary>
    public float RoomSize
    {
        get => (roomsize - OFFSET_ROOM) / SCALE_ROOM;
        set
        {
            roomsize = (Maths.Clamp(value, 0.0f, 1.0f) * SCALE_ROOM) + OFFSET_ROOM;
            Update();
        }
    }

    /// <summary>How quickly high frequencies are absorbed, from 0 to 1.</summary>
    public float Damping
    {
        get => damp / SCALE_DAMP;
        set
        {
            damp = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_DAMP;
            Update();
        }
    }

    /// <summary>Level of the reverberated signal, from 0 to 1.</summary>
    public float Wet
    {
        get => wet / SCALE_WET;
        set
        {
            wet = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_WET;
            Update();
        }
    }

    /// <summary>Level of the untouched signal, from 0 to 1.</summary>
    public float Dry
    {
        get => dry / SCALE_DRY;
        set => dry = Maths.Clamp(value, 0.0f, 1.0f) * SCALE_DRY;
    }

    /// <summary>Stereo spread of the reverb tail, from 0 to 1.</summary>
    public float Width
    {
        get => width;
        set
        {
            width = Maths.Clamp(value, 0.0f, 1.0f);
            Update();
        }
    }

    /// <summary>Widens or narrows the stereo image going in. 0 sums it to mono.</summary>
    public float InputWidth
    {
        get => input_width;
        set => input_width = Maths.Max(0.0f, value);
    }

    /// <summary>1 holds the tail forever instead of letting it decay; 0 is normal operation.</summary>
    public float Mode
    {
        get => mode >= FREEZE_MODE ? 1.0f : 0.0f;
        set
        {
            mode = value;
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
            if (mode >= FREEZE_MODE)
            {
                return 0; /* Freeze mode creates an infinite decay. */
            }

            /* Attenuation per pass through the comb, in decibels. Maths.Log is the natural log, and a
               decibel figure needs log10, so this was reading about 2.3 times short. */
            float attenuation = Maths.Abs(-20.0f * MathF.Log10(1.0f / roomsize1));

            /* A room size of 1 loses nothing per pass, so the log is zero and the tail is endless. */
            if (roomsize1 <= 0.0f || attenuation <= 0.0f || !float.IsFinite(attenuation))
            {
                return 0;
            }

            float decay = SILENCE_THRESHOLD / attenuation;
            decay *= (float)(combR[7].bufsize * 2);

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

        this.channels = channels;

        combL = new CombFilter[NUM_COMBS];
        combR = new CombFilter[NUM_COMBS];

        /* Allpass filters */
        allpassL = new AllPassFilter[NUM_ALLPASSES];
        allpassR = new AllPassFilter[NUM_ALLPASSES];

        for (int i = 0; i < NUM_COMBS; i++)
        {
            int tuning = s_combTuning[i];
            combL[i].Initialize(tuning * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning));
            combR[i].Initialize((tuning + STEREO_SPREAD) * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning + STEREO_SPREAD));
        }
        for (int i = 0; i < NUM_ALLPASSES; i++)
        {
            int tuning = s_allPassTuning[i];
            allpassL[i].Initialize(tuning * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning));
            allpassR[i].Initialize((tuning + STEREO_SPREAD) * MAX_SAMPLERATE_MULTIPLIER, GetScaledBufferSize(sampleRate, tuning + STEREO_SPREAD));
        }

        /* Set default values. */
        for (int i = 0; i < NUM_ALLPASSES; i++)
        {
            allpassL[i].feedback = 0.5f;
            allpassR[i].feedback = 0.5f;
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

        int frameSize = (int)Math.Max(1u, channels);
        uint available = (uint)(Math.Min(inputBuffer.Length, outputBuffer.Length) / frameSize);

        if (frames > available)
            frames = available;

        if (channels == 1)
        {
            while (frames-- > 0)
            {
                outL = 0.0f;
                input = (inputBuffer[0] * 2.0f) * gain;

                /* Accumulate comb filters in parallel. */
                for (i = 0; i < NUM_COMBS; i++)
                {
                    outL += combL[i].Process(input);
                }

                /* Feed through allpasses in series. */
                for (i = 0; i < NUM_ALLPASSES; i++)
                {
                    outL = allpassL[i].Process(outL);
                }

                /* Calculate output REPLACING anything already there. */
                outputBuffer[0] = outL * wet1 + inputBuffer[0] * dry;

                /* Increment sample pointers. */
                inputBuffer = inputBuffer[1..];
                outputBuffer = outputBuffer[1..];
            }
        }
        else if (channels == 2)
        {
            if (input_width > 0.0f) /* Stereo input is widened or narrowed. */
            {

                /*
                * The stereo mid/side code is derived from:
                * https://www.musicdsp.org/en/latest/Effects/256-stereo-width-control-obtained-via-transfromation-matrix.html
                * The description of the code on the above page says:
                *
                * This work is hereby placed in the public domain for all purposes, including
                * use in commercial applications.
                */

                float tmp = 1.0f / (float)Maths.Max(1 + input_width, 2);
                float coef_mid = 1 * tmp;
                float coef_side = input_width * tmp;

                while (frames-- > 0)
                {
                    float mid = (inputBuffer[0] + inputBuffer[1]) * coef_mid;
                    float side = (inputBuffer[1] - inputBuffer[0]) * coef_side;
                    float input_left = (mid - side) * (gain * 2.0f);
                    float input_right = (mid + side) * (gain * 2.0f);

                    outL = outR = 0.0f;

                    /* Accumulate comb filters in parallel. */
                    for (i = 0; i < NUM_COMBS; i++)
                    {
                        outL += combL[i].Process(input_left);
                        outR += combR[i].Process(input_right);
                    }

                    /* Feed through allpasses in series. */
                    for (i = 0; i < NUM_ALLPASSES; i++)
                    {
                        outL = allpassL[i].Process(outL);
                        outR = allpassR[i].Process(outR);
                    }

                    /* Calculate output REPLACING anything already there. */
                    outputBuffer[0] = outL * wet1 + outR * wet2 + inputBuffer[0] * dry;
                    outputBuffer[1] = outR * wet1 + outL * wet2 + inputBuffer[1] * dry;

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
                    input = (inputBuffer[0] + inputBuffer[1]) * gain;

                    /* Accumulate comb filters in parallel. */
                    for (i = 0; i < NUM_COMBS; i++)
                    {
                        outL += combL[i].Process(input);
                        outR += combR[i].Process(input);
                    }

                    /* Feed through allpasses in series. */
                    for (i = 0; i < NUM_ALLPASSES; i++)
                    {
                        outL = allpassL[i].Process(outL);
                        outR = allpassR[i].Process(outR);
                    }

                    /* Calculate output REPLACING anything already there. */
                    outputBuffer[0] = outL * wet1 + outR * wet2 + inputBuffer[0] * dry;
                    outputBuffer[1] = outR * wet1 + outL * wet2 + inputBuffer[1] * dry;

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

        wet1 = wet * (width / 2.0f + 0.5f);
        wet2 = wet * ((1.0f - width) / 2.0f);

        if (mode >= FREEZE_MODE)
        {
            roomsize1 = 1.0f;
            damp1 = 0.0f;
            gain = MUTED;
        }
        else
        {
            roomsize1 = roomsize;
            damp1 = damp;
            gain = FIXED_GAIN;
        }

        for (i = 0; i < NUM_COMBS; i++)
        {
            combL[i].feedback = roomsize1;
            combR[i].feedback = roomsize1;
            combL[i].SetDamp(damp1);
            combR[i].SetDamp(damp1);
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
            combL[i].Mute();
            combR[i].Mute();
        }
        for (i = 0; i < NUM_ALLPASSES; i++)
        {
            allpassL[i].Mute();
            allpassR[i].Mute();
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
        public float[] buffer;
        public float feedback;
        public int bufsize;
        public int bufidx;

        public void Initialize(int bufferSize, int size)
        {
            buffer = new float[bufferSize];
            bufsize = size;
            bufidx = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input)
        {
            float output;
            float bufout;

            bufout = buffer[bufidx];
            bufout = Undenormalize(bufout);

            output = -input + bufout;
            buffer[bufidx] = input + (bufout * feedback);

            if (++bufidx >= bufsize)
            {
                bufidx = 0;
            }

            return output;
        }

        public void Mute() => Array.Clear(buffer, 0, bufsize);
    }

    private struct CombFilter
    {
        public float[] buffer;
        public float feedback;
        public float filterstore;
        public float damp1;
        public float damp2;
        public int bufsize;
        public int bufidx;

        public void Initialize(int bufferSize, int size)
        {
            buffer = new float[bufferSize];
            bufsize = size;
            filterstore = 0.0f;
            bufidx = 0;
        }

        public void Mute() => Array.Clear(buffer, 0, bufsize);

        public void SetDamp(float val)
        {
            damp1 = val;
            damp2 = 1.0f - val;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public float Process(float input)
        {
            float output;

            output = buffer[bufidx];
            output = Undenormalize(output);

            filterstore = (output * damp2) + (filterstore * damp1);
            filterstore = Undenormalize(filterstore);

            buffer[bufidx] = input + (filterstore * feedback);

            if (++bufidx >= bufsize)
            {
                bufidx = 0;
            }

            return output;
        }
    }
}
