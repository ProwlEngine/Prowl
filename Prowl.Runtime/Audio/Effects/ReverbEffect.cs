// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Echo;
using Prowl.Runtime.Audio.Native;
using Prowl.Vector;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>Freeverb style reverb. Supports mono and stereo chains only.</summary>
/// <remarks>
/// An insert, so it defaults to the untouched signal with a tail on top of it. Sending a source to a
/// reverb and hearing back only the tail is what a send bus is for, and this chain is not one: with
/// no dry signal, as this used to default, dropping a reverb on a source removed the sound.
/// </remarks>
public sealed class ReverbEffect : AudioEffect
{
    [SerializeField, Range(0f, 1f), Tooltip("Apparent size of the space.")]
    private float _roomSize = 0.5f;
    [SerializeField, Range(0f, 1f), Tooltip("How quickly high frequencies are absorbed.")]
    private float _damping = 0.25f;
    [SerializeField, Range(0f, 1f), Tooltip("Level of the reverberated signal.")]
    private float _wet = 1.0f / 3.0f;
    [SerializeField, Range(0f, 1f), Tooltip("Level of the untouched signal.")]
    private float _dry = 1.0f;
    [SerializeField, Range(0f, 1f), Tooltip("Stereo spread of the reverb tail.")]
    private float _width = 1.0f;
    [SerializeField, Tooltip("Widens or narrows the stereo image going in. 0 sums it to mono.")]
    private float _inputWidth = 0.0f;
    [SerializeField, Tooltip("Holds the tail forever instead of letting it decay.")]
    private bool _freeze = false;

    private Reverb _reverb;

    /// <summary>Apparent size of the space, from 0 to 1.</summary>
    public float RoomSize
    {
        get => _roomSize;
        set { _roomSize = Maths.Clamp(value, 0.0f, 1.0f); if (_reverb != null) _reverb.RoomSize = _roomSize; }
    }

    /// <summary>How quickly high frequencies are absorbed, from 0 to 1.</summary>
    public float Damping
    {
        get => _damping;
        set { _damping = Maths.Clamp(value, 0.0f, 1.0f); if (_reverb != null) _reverb.Damping = _damping; }
    }

    /// <summary>Level of the reverberated signal, from 0 to 1.</summary>
    public float Wet
    {
        get => _wet;
        set { _wet = Maths.Clamp(value, 0.0f, 1.0f); if (_reverb != null) _reverb.Wet = _wet; }
    }

    /// <summary>Level of the untouched signal, from 0 to 1.</summary>
    public float Dry
    {
        get => _dry;
        set { _dry = Maths.Clamp(value, 0.0f, 1.0f); if (_reverb != null) _reverb.Dry = _dry; }
    }

    /// <summary>Stereo spread of the reverb tail, from 0 to 1.</summary>
    public float Width
    {
        get => _width;
        set { _width = Maths.Clamp(value, 0.0f, 1.0f); if (_reverb != null) _reverb.Width = _width; }
    }

    /// <summary>Widens or narrows the stereo image going in. 0 sums it to mono.</summary>
    public float InputWidth
    {
        get => _inputWidth;
        set { _inputWidth = Maths.Max(0.0f, value); if (_reverb != null) _reverb.InputWidth = _inputWidth; }
    }

    /// <summary>Holds the tail forever instead of letting it decay.</summary>
    public bool Freeze
    {
        get => _freeze;
        set { _freeze = value; if (_reverb != null) _reverb.Mode = value ? 1.0f : 0.0f; }
    }

    /// <summary>How long the tail takes to fall below audibility. Zero while frozen.</summary>
    public ulong DecayTimeInFrames => _reverb?.DecayTimeInFrames ?? 0;

    /// <inheritdoc/>
    protected override void OnInitialize()
    {
        _reverb = null;

        // The comb and allpass tunings are only defined for one or two channels, and the buffer
        // scaling only holds over a bounded range of rates.
        if (Channels is not (1 or 2) || SampleRate < 22050 || SampleRate > 176400)
        {
            Debug.LogWarningOnce("Audio.ReverbFormat",
                $"ReverbEffect supports 1 or 2 channels at 22050 to 176400 Hz. This chain is {Channels} channels at {SampleRate} Hz, so the effect passes audio through untouched.");
            return;
        }

        _reverb = new Reverb((uint)SampleRate, (uint)Channels);
        OnValidate();
    }

    /// <inheritdoc/>
    public override void OnValidate()
    {
        if (_reverb == null)
            return;

        _reverb.RoomSize = _roomSize;
        _reverb.Damping = _damping;
        _reverb.Wet = _wet;
        _reverb.Dry = _dry;
        _reverb.Width = _width;
        _reverb.InputWidth = _inputWidth;
        _reverb.Mode = _freeze ? 1.0f : 0.0f;
    }

    /// <inheritdoc/>
    protected override void OnProcess(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, ref uint frameCountOut, uint channels)
    {
        if (_reverb == null)
            return;

        // The reverb's comb and allpass state is laid out for the channel count it was built with, so
        // a chain that disagrees would run it over a block it was never sized for.
        if (channels != (uint)Channels)
        {
            Debug.LogWarningOnce("Audio.ReverbChannels",
                $"A ReverbEffect built for {Channels} channels was handed {channels}, so it passes audio through untouched.");
            return;
        }

        uint available = (uint)(Math.Min(framesIn.Length, framesOut.Length) / (int)Math.Max(1, channels));
        _reverb.Process(framesIn, framesOut, Math.Min(frameCountIn, available));
    }
}
