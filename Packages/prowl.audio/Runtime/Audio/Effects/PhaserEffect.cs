// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Echo;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>Multi-stage phase shifter with swept notches.</summary>
[MovedFrom("Prowl.Runtime")]
public sealed class PhaserEffect : AudioEffect
{
    [SerializeField, Tooltip("How much of the shifted signal is mixed back in.")]
    private float _depth = 1.0f;
    [SerializeField, Range(-1f, 1f), Tooltip("How much shifted output is fed back into the input. Negative values shift the resonant peaks.")]
    private float _feedback = 0.7f;
    [SerializeField, Tooltip("Lowest frequency the allpass stages tune to, in hertz. Notches sit around this frequency.")]
    private float _minimum = 440.0f;
    [SerializeField, Tooltip("Highest frequency the allpass stages tune to, in hertz. Notches sit around this frequency.")]
    private float _maximum = 1600.0f;
    [SerializeField, Tooltip("Sweep speed in hertz.")]
    private float _rate = 5.0f;
    [SerializeField, Range(2, 12), Tooltip("Number of allpass stages. More stages add more notches; odd counts round down to even.")]
    private int _stages = 6;
    [SerializeField, Range(0f, 180f), Tooltip("Sweep phase offset between adjacent channels, in degrees.")]
    private float _stereoPhase = 90.0f;

    // A phaser carries allpass state and an LFO. One instance shared by every channel smears them
    // together and advances the sweep once per sample per channel.
    private Phaser[] _phasers = [];

    /// <summary>How much of the shifted signal is mixed back in.</summary>
    public float Depth
    {
        get => _depth;
        set { _depth = Phaser.RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Depth = value; }
    }

    /// <summary>How much shifted output is fed back into the input. Negative values shift the resonant peaks.</summary>
    public float Feedback
    {
        get => _feedback;
        set { _feedback = Phaser.RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Feedback = value; }
    }

    /// <summary>Lowest frequency the allpass stages tune to, in hertz. Notches sit around this frequency.</summary>
    public float Minimum
    {
        get => _minimum;
        set { _minimum = Phaser.RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Minimum = value; }
    }

    /// <summary>Highest frequency the allpass stages tune to, in hertz. Notches sit around this frequency.</summary>
    public float Maximum
    {
        get => _maximum;
        set { _maximum = Phaser.RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Maximum = value; }
    }

    /// <summary>Sweep speed in hertz.</summary>
    public float Rate
    {
        get => _rate;
        set { _rate = Phaser.RequireFinite(value, nameof(value)); foreach (Phaser phaser in _phasers) phaser.Rate = value; }
    }

    /// <summary>Number of allpass stages. More stages add more notches; odd counts round down to even.</summary>
    public int Stages
    {
        get => _stages;
        set { _stages = value; foreach (Phaser phaser in _phasers) phaser.Stages = value; }
    }

    /// <summary>Sweep phase offset between adjacent channels, in degrees.</summary>
    public float StereoPhase
    {
        get => _stereoPhase;
        set
        {
            _stereoPhase = Phaser.RequireFinite(value, nameof(value));
            for (int i = 0; i < _phasers.Length; i++)
                _phasers[i].PhaseOffset = i * _stereoPhase;
        }
    }

    /// <inheritdoc/>
    protected override void OnInitialize() => Allocate(Channels);

    /// <inheritdoc/>
    public override void OnValidate()
    {
        for (int i = 0; i < _phasers.Length; i++)
            Configure(_phasers[i], i);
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
            Configure(_phasers[i], i);
            _phasers[i].Reset();
        }
    }

    private void Configure(Phaser phaser, int channel)
    {
        phaser.Depth = _depth;
        phaser.Feedback = _feedback;
        phaser.Minimum = _minimum;
        phaser.Maximum = _maximum;
        phaser.Rate = _rate;
        phaser.Stages = _stages;
        phaser.PhaseOffset = channel * _stereoPhase;
        phaser.SampleRate = SampleRate > 0 ? SampleRate : AudioContext.SampleRate;
    }
}
