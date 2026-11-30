// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Prowl.Echo;
using Prowl.Runtime.Audio.Native;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>
/// Base class for effects in an <see cref="AudioSource"/>'s processing chain.
/// </summary>
/// <remarks>
/// Parameters belong in serialized fields so the effect can be authored in the inspector and saved
/// with the scene. Anything derived from the audio format belongs in <see cref="OnInitialize"/>,
/// which runs once the sample rate and channel count are known, rather than in a constructor that
/// makes the caller pass in values the engine already has.
///
/// <see cref="OnProcess"/> runs on the audio thread. It must not allocate, block, or take a lock: a
/// garbage collection or a contended lock there is an audible dropout, not a slow frame.
/// </remarks>
public abstract class AudioEffect
{
    [SerializeField, Tooltip("Pass audio through untouched, without taking the effect out of the chain.")]
    private bool _bypass;

    /// <summary>
    /// Passes audio through untouched while leaving the effect in the chain. Takes effect on the next
    /// block, from any thread.
    /// </summary>
    /// <remarks>
    /// Tested per block rather than filtered out when the chain is built, so toggling this from
    /// gameplay works without anything having to republish the chain afterwards. The audio thread may
    /// read a value one block stale, which is inaudible, and the alternative was a toggle that only
    /// worked from the inspector.
    /// </remarks>
    public bool Bypass
    {
        get => _bypass;
        set => _bypass = value;
    }

    /// <summary>Sample rate of the chain this effect is in. Valid from <see cref="OnInitialize"/> onward.</summary>
    public int SampleRate { get; private set; }

    /// <summary>Channel count of the chain this effect is in. Valid from <see cref="OnInitialize"/> onward.</summary>
    public int Channels { get; private set; }

    /// <summary>
    /// The source or mixer group this effect belongs to. An effect carries its own filter state, so
    /// one instance cannot be in two chains: they would drive the same delay lines from two audio
    /// callbacks and destroy it twice.
    /// </summary>
    private object _owner;

    /// <summary>Takes this effect for <paramref name="owner"/>, false if it belongs to someone else.</summary>
    internal bool TryClaim(object owner)
    {
        if (ReferenceEquals(_owner, owner))
            return true;

        if (_owner is not null)
            return false;

        _owner = owner;
        return true;
    }

    /// <summary>Gives the effect up, so it can be added somewhere else.</summary>
    internal void Release() => _owner = null;

    /// <summary>True once <see cref="OnInitialize"/> has run and the DSP state exists.</summary>
    public bool IsInitialized { get; private set; }

    /// <summary>
    /// Binds the effect to an audio format and builds its DSP state. Safe to call more than once: it
    /// is what a source or bus calls when the effect joins it, and again whenever the format changes.
    /// </summary>
    /// <remarks>
    /// Public so an effect can be driven outside a chain, for an offline render or a test of its own
    /// DSP. Until this runs there is no state for <see cref="Process"/> to work with, so an effect
    /// used that way does nothing at all.
    /// </remarks>
    public void Initialize(int sampleRate, int channels)
    {
        SampleRate = Math.Max(1, sampleRate);
        Channels = Math.Max(1, channels);
        OnInitialize();
        IsInitialized = true;
    }

    /// <summary>Build DSP state sized to <see cref="SampleRate"/> and <see cref="Channels"/> here.</summary>
    protected virtual void OnInitialize() { }

    /// <summary>
    /// Pushes the current parameter values into the DSP state. Called after the inspector or a script
    /// edits the serialized fields directly, since those never go through the property setters.
    /// </summary>
    public virtual void OnValidate() { }

    /// <summary>
    /// Runs the effect over one block unless it is bypassed, and reports whether it did. Chains call
    /// this rather than <see cref="OnProcess"/>, so bypassing is honoured the same way everywhere.
    /// </summary>
    /// <param name="framesIn">The interleaved samples produced by the previous stage.</param>
    /// <param name="frameCountIn">How many frames of <paramref name="framesIn"/> are valid.</param>
    /// <param name="framesOut">The interleaved buffer that receives this stage's output.</param>
    /// <param name="frameCountOut">The number of frames written; set it only when the effect changes the count.</param>
    /// <param name="channels">The number of interleaved channels.</param>
    /// <returns><c>true</c> if the effect ran; <c>false</c> if it was bypassed.</returns>
    public bool Process(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, ref uint frameCountOut, uint channels)
    {
        if (_bypass)
            return false;

        OnProcess(framesIn, frameCountIn, framesOut, ref frameCountOut, channels);
        return true;
    }

    /// <summary>
    /// Processes one block on the audio thread. Leaving <paramref name="framesOut"/> untouched passes
    /// the previous stage's output through unchanged.
    /// </summary>
    /// <param name="framesIn">The interleaved samples produced by the previous stage.</param>
    /// <param name="frameCountIn">How many frames of <paramref name="framesIn"/> are valid.</param>
    /// <param name="framesOut">The interleaved buffer that receives this stage's output.</param>
    /// <param name="frameCountOut">The number of frames written; set it only when the effect changes the count.</param>
    /// <param name="channels">The number of interleaved channels.</param>
    protected abstract void OnProcess(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, ref uint frameCountOut, uint channels);

    /// <summary>Called when the effect is removed from its source, or the source is destroyed.</summary>
    public virtual void OnDestroy() { }
}
