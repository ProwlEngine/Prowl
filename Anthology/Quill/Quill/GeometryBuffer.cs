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
