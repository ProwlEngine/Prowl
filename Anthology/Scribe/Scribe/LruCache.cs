// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

namespace Prowl.Scribe;

sealed class LruCache<TK, TV> where TK : notnull
{
    int _capacity;
    readonly Dictionary<TK, LinkedListNode<(TK key, TV val)>> _map = [];
    readonly LinkedList<(TK key, TV val)> _lru = new LinkedList<(TK key, TV val)>();

    public LruCache(int capacity) { _capacity = Math.Max(1, capacity); }
    public int Capacity { get => _capacity; set { _capacity = Math.Max(1, value); Trim(); } }

    public bool TryGetValue(TK k, out TV v)
    {
        if (_map.TryGetValue(k, out LinkedListNode<(TK key, TV val)>? node))
        {
            _lru.Remove(node); _lru.AddFirst(node);
            v = node.Value.val; return true;
        }
        v = default!; return false;
    }

    public void Add(TK k, TV v)
    {
        if (_map.TryGetValue(k, out LinkedListNode<(TK key, TV val)>? node))
        {
            node.Value = (k, v);
            _lru.Remove(node); _lru.AddFirst(node);
        }
        else
        {
            var nn = new LinkedListNode<(TK, TV)>((k, v));
            _lru.AddFirst(nn);
            _map[k] = nn;
            Trim();
        }
    }

    void Trim()
    {
        while (_map.Count > _capacity)
        {
            LinkedListNode<(TK key, TV val)>? last = _lru.Last; if (last == null) break;
            _map.Remove(last.Value.key);
            _lru.RemoveLast();
        }
    }

    public void Clear() { _map.Clear(); _lru.Clear(); }
}
