// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Prowl.Quill;

/// <summary>
/// A growable array that hands out its backing store directly, so renderer backends can upload
/// canvas geometry without copying it out first. <see cref="System.Collections.Generic.List{T}"/> cannot do this on netstandard2.1,
/// which has no CollectionsMarshal.
/// </summary>
internal sealed class GeometryBuffer<T>
{
    private const int MinimumCapacity = 256;

    internal T[] _array;
    internal int _count;
    public int Count => _count;

    internal GeometryBuffer(int capacity = MinimumCapacity)
    {
        _array = new T[capacity < MinimumCapacity ? MinimumCapacity : capacity];
    }

    internal ReadOnlySpan<T> AsReadOnlySpan() => new ReadOnlySpan<T>(_array, 0, _count);
    internal Span<T> AsSpan() => _array.AsSpan(0, _count);


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(in T item)
    {
        if (_count == _array.Length)
            Grow(_count + 1);

        _array[_count++] = item;
    }

    internal void AddRange(List<T> items)
    {
        int count = items.Count;
        Reserve(count);
        items.CopyTo(_array, _count);
        _count += count;
    }

    internal void SetCount(int count)
    {
        if (count > _array.Length)
            Grow(count);
        else if (count < _count && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(_array, count, _count - count);

        _count = count;
    }


    /// <summary>Ensures room for <paramref name="additional"/> more items without reallocating.</summary>
    internal void Reserve(int additional)
    {
        int needed = _count + additional;
        if (needed > _array.Length)
            Grow(needed);
    }

    internal void Clear()
    {
        if (RuntimeHelpers.IsReferenceOrContainsReferences<T>())
            Array.Clear(_array, 0, _count);
        _count = 0;
    }

    private void Grow(int needed)
    {
        int capacity = _array.Length;
        while (capacity < needed)
            capacity *= 2;

        System.Array.Resize(ref _array, capacity);
    }
}


/// <summary>
/// Provides reusable temporary storage for values of type <typeparamref name="T"/>.
/// Values are not preserved when the buffer grows, and callers should initialize elements before reading them.
/// </summary>
internal sealed class ScratchBuffer<T> : IDisposable
{
    static readonly bool s_isManagedType = RuntimeHelpers.IsReferenceOrContainsReferences<T>();

    T[]? _items;

    int _minCapacity = 16;

    public ScratchBuffer() { }

    /// <summary>
    /// Creates a scratch buffer with the specified minimum capacity.
    /// </summary>
    /// <param name="minimumCapacity">The minimum capacity; must be non-negative.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="minimumCapacity"/> is negative.</exception>
    public ScratchBuffer(int minimumCapacity)
    {
        if (minimumCapacity < 0)
            throw new ArgumentOutOfRangeException(nameof(minimumCapacity));

        _minCapacity = minimumCapacity;
    }

    /// <summary>
    /// Ensures that the backing buffer has capacity for at least the specified number of elements.
    /// </summary>
    /// <param name="min">The minimum capacity; must be non-negative.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="min"/> is negative.</exception>
    public void EnsureCapacity(int min)
    {
        if (min < 0)
            throw new ArgumentOutOfRangeException(nameof(min));

        min = Math.Max(min, _minCapacity);
        _items ??= new T[min];

        if (_items.Length < min)
        {
            // Grow with conservative over-allocation to reduce future allocations and keep
            // temporary large request from over-allocation in excess
            int newCapacity = (min + (min >> 3) + 6) & ~3; // Python
            if ((uint)newCapacity > int.MaxValue)
                newCapacity = int.MaxValue;

            if (newCapacity < min)
                newCapacity = min;

            Clear();
            _items = new T[newCapacity];
        }
    }

    /// <summary>
    /// Gets temporary storage of the requested length. Its contents are unspecified and may be from
    /// a previous use; callers must write each element before reading it.
    /// </summary>
    /// <param name="length">The number of elements to expose; must be non-negative.</param>
    /// <returns>A span over scratch storage with the requested length.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
    public Span<T> GetSpan(int length)
    {
        EnsureCapacity(length);
        return _items.AsSpan(0, length);
    }

    /// <summary>
    /// Copies a collection into the buffer and returns a span over the copied elements.
    /// Returns an empty span when <paramref name="collection"/> is null.
    /// </summary>
    public Span<T> GetSpanFrom<TCol>(TCol? collection) where TCol : IList<T>
    {
        if (collection is null)
            return Span<T>.Empty;

        EnsureCapacity(collection.Count);
        collection.CopyTo(_items!,0);
        return _items!.AsSpan(0, collection.Count);
    }

    /// <summary>
    /// Clears the buffer when its elements are or contain references; otherwise, does nothing.
    /// </summary>
    public void Clear()
    {
        if (_items is not null && s_isManagedType)
            Array.Clear(_items, 0, _items.Length);
    }

    /// <summary>
    /// Clears references from the buffer and releases its backing array.
    /// </summary>
    public void Dispose()
    {
        Clear();
        _items = null;
    }
}
