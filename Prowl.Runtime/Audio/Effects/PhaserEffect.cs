// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Echo;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>Six stage phase shifter with a swept notch.</summary>
public sealed class PhaserEffect : AudioEffect
{
    [SerializeField, Tooltip("How much of the shifted signal is mixed back in.")]
    private float _depth = 1.0f;
    [SerializeField, Range(0f, 1f), Tooltip("How much output is fed back into the input.")]
    private float _feedback = 0.7f;
    [SerializeField, Tooltip("Lowest frequency the sweep reaches, in hertz.")]
    private float _minimum = 440.0f;
    [SerializeField, Tooltip("Highest frequency the sweep reaches, in hertz.")]
    private float _maximum = 1600.0f;
    [SerializeField, Tooltip("Sweep speed in hertz.")]
    private float _rate = 5.0f;

    // A phaser carries allpass state and an LFO. One instance shared by every channel smears them
    // together and advances the sweep once per sample per channel.
    private Phaser[] _phasers = [];

    /// <summary>How much of the shifted signal is mixed back in.</summary>
    public float Depth
    {
        get => _depth;
        set { _depth = RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Depth = value; }
    }

    /// <summary>How much output is fed back into the input.</summary>
    public float Feedback
    {
        get => _feedback;
        set { _feedback = RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Feedback = value; }
    }

    /// <summary>Lowest frequency the sweep reaches, in hertz.</summary>
    public float Minimum
    {
        get => _minimum;
        set { _minimum = RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Minimum = value; }
    }

    /// <summary>Highest frequency the sweep reaches, in hertz.</summary>
    public float Maximum
    {
        get => _maximum;
        set { _maximum = RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Maximum = value; }
    }

    /// <summary>Sweep speed in hertz.</summary>
    public float Rate
    {
        get => _rate;
        set { _rate = RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Rate = value; }
    }

    /// <inheritdoc/>
    protected override void OnInitialize() => Allocate(Channels);

    /// <inheritdoc/>
    public override void OnValidate()
    {
        foreach (Phaser phaser in _phasers)
            Configure(phaser);
    }

    /// <inheritdoc/>
    protected override void OnProcess(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, ref uint frameCountOut, uint channels)
    {
        if (channels == 0)
            return;

        // Said out loud rather than quietly building the missing state here. This runs on the audio
        // thread, where allocating is a dropout, and it would restart the sweep and the allpass
        // state of every channel mid stream to do it.
        if (channels > _phasers.Length)
        {
            Debug.LogWarningOnce("Audio.PhaserChannels",
                $"A PhaserEffect built for {_phasers.Length} channels was handed {channels}, so it passes audio through untouched. Each channel needs its own allpass state and sweep.");
            return;
        }

        int frames = (int)frameCountIn;
        int available = Math.Min(framesIn.Length, framesOut.Length) / (int)channels;

        if (frames > available)
            frames = available;

        for (int frame = 0; frame < frames; frame++)
        {
            int start = frame * (int)channels;

            for (int channel = 0; channel < channels; channel++)
            {
                int i = start + channel;
                framesOut[i] = _phasers[channel].Process(framesIn[i]);
            }
        }
    }

    private void Allocate(int channels)
    {
        _phasers = new Phaser[Math.Max(1, channels)];

        for (int i = 0; i < _phasers.Length; i++)
        {
            _phasers[i] = new Phaser();
            Configure(_phasers[i]);
        }
    }

    private void Configure(Phaser phaser)
    {
        phaser.Depth = _depth;
        phaser.Feedback = _feedback;
        phaser.Minimum = _minimum;
        phaser.Maximum = _maximum;
        phaser.Rate = _rate;
        // Last: its setter recomputes the sweep increment and the normalised sweep range.
        phaser.SampleRate = SampleRate > 0 ? SampleRate : AudioContext.SampleRate;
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
}
