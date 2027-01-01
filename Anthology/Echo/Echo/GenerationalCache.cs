// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Concurrent;

namespace Prowl.Echo;

// A thread-safe cache whose Clear also discards values that were still being computed when it ran.
// ConcurrentDictionary.GetOrAdd stores a value after computing it, so a value worked out from stale state
// (such as an unloaded script assembly) could be stored just after a Clear and stay cached. Here each entry
// records the generation it was computed in, Clear starts a new generation, and older entries count as misses.
internal sealed class GenerationalCache<TKey, TValue> where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private int _generation;

    private readonly struct Entry(TValue value, int generation)
    {
        public readonly TValue Value = value;
        public readonly int Generation = generation;
    }

    /// <summary>Returns the value cached for the key, computing and caching it if it is missing or stale.</summary>
    public TValue GetOrAdd(TKey key, Func<TKey, TValue> factory) => GetOrAdd(key, static (k, f) => f(k), factory);

    /// <summary>Returns the value cached for the key, computing it with <c>factory(key, arg)</c> if it is missing or stale.</summary>
    public TValue GetOrAdd<TArg>(TKey key, Func<TKey, TArg, TValue> factory, TArg arg)
    {
        // Read the generation before computing, so everything the factory reads is at least as new as it.
        int generation = Volatile.Read(ref _generation);
        if (_entries.TryGetValue(key, out Entry entry) && entry.Generation == generation)
            return entry.Value;

        TValue value = factory(key, arg);

        // If Clear ran meanwhile this value may be stale, but it keeps the old generation so later lookups skip it.
        _entries[key] = new Entry(value, generation);
        return value;
    }

    /// <summary>Discards every cached value, including any still being computed.</summary>
    public void Clear()
    {
        Interlocked.Increment(ref _generation);
        _entries.Clear();
    }
}
