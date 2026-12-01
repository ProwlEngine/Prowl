// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace Prowl.Runtime.Audio.Effects;

/// <summary>
/// Runs an ordered set of effects over one block of audio, on behalf of an <see cref="AudioSource"/> or
/// an <see cref="AudioMixerGroup"/>.
/// </summary>
/// <remarks>
/// The chain works in buffers it owns rather than passing the node graph's own input and output back
/// and forth. Doing that only worked while the two frame counts happened to be equal: the copy in one
/// direction needs the input to fit the output and the copy back needs the opposite, so any block where
/// the graph handed over different counts threw. It also meant writing into the upstream node's output
/// buffer, which is not ours to modify.
///
/// Everything here runs on the audio thread. It allocates only when the block size grows past what it
/// has already seen, and never blocks.
/// </remarks>
internal sealed class AudioEffectChain
{
    // Swapped as a whole array so the audio thread always walks a consistent set, with no lock.
    private volatile AudioEffect[] _chain = [];

    // Bumped once as a block starts and once as it ends, so it is odd while one is running and moves
    // on as soon as that block is over, whether or not another starts straight after. Lets the game
    // thread wait out the one block that may still hold an array it has just replaced, rather than
    // waiting for a gap between blocks that a busy chain may hardly ever leave. Relies on there never
    // being more than one block per chain at a time, which there is not: each chain is one node's.
    private int _blockState;

    private float[] _scratchA = [];
    private float[] _scratchB = [];

    /// <summary>The effects that will run, in order.</summary>
    public AudioEffect[] Current => _chain;

    /// <summary>
    /// Republishes the chain from <paramref name="effects"/>, dropping empty entries. Bypassed effects
    /// stay in, because bypassing is tested per block so that toggling it needs no republish.
    /// </summary>
    public void Publish(List<AudioEffect> effects) => _chain = [.. effects.Where(e => e != null)];

    /// <summary>
    /// Claims <paramref name="effect"/> for <paramref name="owner"/>, binds it to the current format and adds it.
    /// False when it already belongs to another chain, since an effect carries its own state.
    /// </summary>
    public bool Add(List<AudioEffect> effects, AudioEffect effect, object owner)
    {
        if (!effect.TryClaim(owner))
            return false;

        effects.Add(effect);
        effect.Initialize(AudioContext.SampleRate, AudioContext.Channels);
        Publish(effects);
        return true;
    }

    /// <summary>Takes <paramref name="effect"/> out and destroys it once the audio thread has let go of it.</summary>
    public void Remove(List<AudioEffect> effects, AudioEffect effect)
    {
        if (!effects.Remove(effect))
            return;

        Publish(effects);
        WaitForIdle();
        Retire(effect);
    }

    /// <summary>Takes every effect out and destroys them once the audio thread has let go of them.</summary>
    public void Clear(List<AudioEffect> effects)
    {
        AudioEffect[] removed = [.. effects];
        effects.Clear();
        Publish(effects);
        WaitForIdle();

        foreach (AudioEffect effect in removed)
            if (effect != null)
                Retire(effect);
    }

    /// <summary>
    /// Binds every effect to the current audio format, drops any that belong to another chain (logging
    /// <paramref name="foreignError"/>), republishes, and destroys effects that were published before and
    /// are no longer listed.
    /// </summary>
    /// <remarks>
    /// The inspector replaces the whole list rather than editing it, so an effect deleted there never passes
    /// through <see cref="Remove"/>. What was published last is the record of what the chain used to hold,
    /// and Publish always swaps in a new array, so it stays exactly that.
    /// </remarks>
    public void Refresh(List<AudioEffect> effects, object owner, string foreignError)
    {
        AudioEffect[] previous = _chain;

        for (int i = effects.Count - 1; i >= 0; i--)
        {
            AudioEffect effect = effects[i];
            if (effect == null) continue;

            if (!effect.TryClaim(owner))
            {
                Debug.LogError(foreignError);
                effects.RemoveAt(i);
                continue;
            }

            // Re-bound rather than just re-validated when the format has moved, which reopening the
            // device on a different rate or channel count does. The DSP state is sized to a format.
            if (!effect.IsInitialized || effect.SampleRate != AudioContext.SampleRate || effect.Channels != AudioContext.Channels)
                effect.Initialize(AudioContext.SampleRate, AudioContext.Channels);
            else
                effect.OnValidate();
        }

        Publish(effects);

        // Only waited for when something was actually dropped.
        bool waited = false;
        foreach (AudioEffect effect in previous)
        {
            if (effect == null || effects.Contains(effect))
                continue;

            if (!waited)
            {
                WaitForIdle();
                waited = true;
            }

            Retire(effect);
        }
    }

    private static void Retire(AudioEffect effect)
    {
        effect.Release();
        effect.OnDestroy();
    }

    /// <summary>
    /// Waits until a block that may still be walking a chain published before the last
    /// <see cref="Publish"/> has finished, so an effect that was dropped from it can be destroyed
    /// without the audio thread running it halfway through.
    /// </summary>
    /// <returns>
    /// <c>true</c> once no block can still be walking an earlier chain; <c>false</c> if the wait gave
    /// up because the block in flight never finished.
    /// </returns>
    /// <remarks>
    /// Never called from the audio thread, and the audio thread never waits for this: it only counts
    /// itself in and out. Only the block already running when this is called is waited for, since any
    /// block that starts afterwards reads the new chain. That is a block long at most, and the wait
    /// gives up after a tenth of a second so a stalled device cannot hold the game thread.
    /// </remarks>
    public bool WaitForIdle()
    {
        // Pairs with the increment at the start of Process. Either the audio thread reads the new
        // chain, or this sees its block as started, and which it was cannot be left to store buffering.
        Interlocked.MemoryBarrier();

        int state = Volatile.Read(ref _blockState);

        // Even: no block is running, and the next one will read the new chain.
        if ((state & 1) == 0)
            return true;

        long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;    // 0.1s
        var spin = new SpinWait();

        // Any change means the block that was running has ended.
        while (Volatile.Read(ref _blockState) == state)
        {
            if (Stopwatch.GetTimestamp() >= deadline)
                return false;

            spin.SpinOnce();
        }

        return true;
    }

    /// <summary>
    /// Runs every effect over one block and writes the result to <paramref name="framesOut"/>.
    /// Returns how many frames were written, which is what the caller should report to the graph.
    /// </summary>
    /// <remarks>
    /// With no effect changing the count that is the smaller of the two frame counts, because a one to
    /// one chain cannot produce more audio than it was given. Reporting the requested count instead
    /// would mean claiming frames that were never written.
    /// </remarks>
    public uint Process(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, uint frameCountOut, uint channels)
    {
        // Wraps around eventually, which keeps the parity and so changes nothing.
        Interlocked.Increment(ref _blockState);

        try
        {
            return ProcessBlock(framesIn, frameCountIn, framesOut, frameCountOut, channels);
        }
        finally
        {
            Interlocked.Increment(ref _blockState);
        }
    }

    /// <summary>Does the work of <see cref="Process"/>, which only counts it in and out.</summary>
    private uint ProcessBlock(ReadOnlySpan<float> framesIn, uint frameCountIn, Span<float> framesOut, uint frameCountOut, uint channels)
    {
        int channelCount = (int)Math.Max(1u, channels);
        int inSamples = (int)frameCountIn * channelCount;
        int outSamples = (int)frameCountOut * channelCount;

        // Nowhere to write, so there is nothing for any of this to do.
        if (outSamples <= 0)
            return 0;

        AudioEffect[] chain = _chain;

        // Nothing to run, so the block passes through untouched.
        if (chain.Length == 0)
            return (uint)(Copy(framesIn, framesOut, inSamples, outSamples) / channelCount);

        int capacity = Math.Max(inSamples, outSamples);
        EnsureScratch(capacity);

        Span<float> source = _scratchA.AsSpan(0, capacity);
        Span<float> destination = _scratchB.AsSpan(0, capacity);

        Copy(framesIn, source, inSamples, capacity);

        uint countIn = frameCountIn;

        for (int i = 0; i < chain.Length; i++)
        {
            int stageSamples = (int)countIn * channelCount;

            // Seeded from the stage before it. An effect is free to write nothing, or to write
            // only part of the block, and several built-in ones do exactly that when they are not
            // configured for the format they were handed. Without this they would promote a buffer
            // holding whatever was in it two blocks ago instead of passing audio through.
            Copy(source, destination, stageSamples, capacity);

            // What a one to one stage produces, which is what every built-in effect is. Anything
            // that resamples or pads writes its own answer here.
            uint produced = countIn;

            // A bypassed effect leaves both buffers as the previous stage left them, so there is
            // nothing to carry forward either.
            if (!chain[i].Process(source.Slice(0, stageSamples), countIn, destination, ref produced, channels))
                continue;

            // An effect is allowed to change the count, but not past what the scratch can hold.
            if ((int)produced * channelCount > capacity)
                produced = (uint)(capacity / channelCount);

            Span<float> previous = source;
            source = destination;
            destination = previous;

            countIn = produced;
        }

        return (uint)(Copy(source, framesOut, (int)countIn * channelCount, outSamples) / channelCount);
    }

    /// <summary>Copies as much as fits and returns how many samples that was.</summary>
    private static int Copy(ReadOnlySpan<float> source, Span<float> destination, int sourceSamples, int destinationSamples)
    {
        int samples = Math.Min(Math.Min(sourceSamples, destinationSamples), Math.Min(source.Length, destination.Length));

        if (samples > 0)
            source.Slice(0, samples).CopyTo(destination);

        return samples;
    }

    /// <summary>
    /// Grows the working buffers to hold a block. Only ever grows, so the allocation happens on the
    /// first block of a given size and never again.
    /// </summary>
    private void EnsureScratch(int capacity)
    {
        if (_scratchA.Length >= capacity)
            return;

        _scratchA = new float[capacity];
        _scratchB = new float[capacity];
    }
}
