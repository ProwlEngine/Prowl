// Pool to avoid allocations (from libuv2k & Mirror)

using System;
using System.Collections.Generic;

namespace Prowl.Courier.Transports.Kcp.Protocol;

public sealed class Pool<T>
{
    // some types might need additional parameters in their constructor, so
    // we use a Func<T> generator
    private readonly Func<T> _objectGenerator;

    // some types might need additional cleanup for returned objects
    private readonly Action<T> _objectResetter;

    // Mirror is single threaded, no need for concurrent collections
    private readonly Stack<T> _objects = new();

    // Returned objects beyond this are dropped, so a burst can't pin memory forever.
    private readonly int _maxCapacity;

    public Pool(Func<T> objectGenerator, Action<T> objectResetter, int initialCapacity, int maxCapacity = int.MaxValue)
    {
        this._objectGenerator = objectGenerator;
        this._objectResetter = objectResetter;
        this._maxCapacity = maxCapacity;

        // allocate an initial pool so we have fewer (if any)
        // allocations in the first few frames (or seconds).
        for (int i = 0; i < initialCapacity; ++i)
        {
            _objects.Push(objectGenerator());
        }
    }

    // count to see how many objects are in the pool. useful for tests.
    public int Count => _objects.Count;

    // take an element from the pool, or create a new one if empty
    public T Take() => _objects.Count > 0 ? _objects.Pop() : _objectGenerator();

    // return an element to the pool
    public void Return(T item)
    {
        if (_objects.Count >= _maxCapacity)
        {
            return;
        }

        _objectResetter(item);
        _objects.Push(item);
    }

    // clear the pool
    public void Clear() => _objects.Clear();

    // drop pooled objects until at most 'keep' remain
    public void Trim(int keep)
    {
        while (_objects.Count > keep)
        {
            _objects.Pop();
        }
    }
}
