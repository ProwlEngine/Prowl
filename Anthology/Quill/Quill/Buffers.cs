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

    internal GeometryBuffer(int capacity = MinimumCapacity)
    {
        _array = new T[capacity < MinimumCapacity ? MinimumCapacity : capacity];
    }

    internal ReadOnlySpan<T> AsSpan() => new ReadOnlySpan<T>(_array, 0, _count);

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

    /// <summary>Ensures room for <paramref name="additional"/> more items without reallocating.</summary>
    internal void Reserve(int additional)
    {
        int needed = _count + additional;
        if (needed > _array.Length)
            Grow(needed);
    }

    internal void Clear() => _count = 0;

    private void Grow(int needed)
    {
        int capacity = _array.Length;
        while (capacity < needed)
            capacity *= 2;

        System.Array.Resize(ref _array, capacity);
    }
}


/// <summary>
/// Provides a reusable temporary buffer for values of type <typeparamref name="T"/>.
/// </summary>
internal sealed class ScratchBuffer<T> : IDisposable
{
    static readonly bool s_isManagedType = RuntimeHelpers.IsReferenceOrContainsReferences<T>();

    T[]? _items;

    int _minCapacity = 16;

    public ScratchBuffer() { }

    public ScratchBuffer(int minimumCapacity) => _minCapacity = minimumCapacity;


    /// <summary>
    /// Ensures that the backing buffer has capacity for at least the specified number of elements.
    /// </summary>
    public void EnsureCapacity(int min)
    {
        if (min < 0)
            throw new ArgumentOutOfRangeException("Parameter index cannot be negative.");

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
    /// Gets a span of the requested length. Its contents may be from a previous use of the buffer.
    /// </summary>
    public Span<T> GetSpan(int length)
    {
        EnsureCapacity(length);
        return _items.AsSpan(0, length);
    }

    /// <summary>
    /// Copies a collection into the buffer and returns a span over the copied elements.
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
