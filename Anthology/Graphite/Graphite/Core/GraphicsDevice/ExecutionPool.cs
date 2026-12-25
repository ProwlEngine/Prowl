using System;
using System.Collections.Generic;

namespace Prowl.Graphite;

internal sealed class ExecutionPool<TDesc, TResource>(
    GraphicsDevice device,
    Func<TDesc, TResource> create,
    Action<TResource> dispose,
    string name) : IDisposable
    where TDesc : notnull
    where TResource : class
{
    // Free entries not rented for this many executions go, so sizes a resized view left behind are freed within frames
    internal const ulong RetentionExecutions = 4;

    // Spares of a description still being rented stay this long, as how many are needed varies with how far behind the GPU is
    internal const ulong SpareRetentionExecutions = 480;

    private readonly GraphicsDevice _device = device;
    private readonly Func<TDesc, TResource> _create = create;
    private readonly Action<TResource> _dispose = dispose;
    private readonly string _name = name;
    private readonly object _lock = new();
    private readonly Dictionary<TDesc, FreeList> _free = [];
    private readonly List<Entry> _rented = [];
    private readonly List<TDesc> _emptyKeys = [];
    private ulong _lastEvictionExecutionId;
    private bool _disposed;

    public TResource Rent(in TDesc desc, ulong executionId)
    {
        lock (_lock)
        {
            if (_disposed)
                throw new RenderException($"Cannot rent from a disposed {_name} pool.");

            ReclaimCompleted();
            EvictUnused(executionId);

            Entry entry;
            if (_free.TryGetValue(desc, out FreeList? list) && list.Count > 0)
            {
                entry = list[^1];
                list.RemoveAt(list.Count - 1);
            }
            else
            {
                entry = new Entry(_create(desc), desc);
            }

            entry.RentedExecutionId = executionId;
            entry.LastRentedExecutionId = executionId;
            _rented.Add(entry);
            if (list != null)
                list.LastRentedExecutionId = executionId;
            return entry.Resource;
        }
    }

    private void ReclaimCompleted()
    {
        for (int i = _rented.Count - 1; i >= 0; i--)
        {
            Entry entry = _rented[i];
            if (!_device.IsExecutionIdComplete(entry.RentedExecutionId))
                continue;

            _rented.RemoveAt(i);
            entry.RentedExecutionId = 0;

            if (!_free.TryGetValue(entry.Desc, out FreeList? list))
            {
                list = [];
                _free[entry.Desc] = list;
            }
            list.LastRentedExecutionId = Math.Max(list.LastRentedExecutionId, entry.LastRentedExecutionId);
            list.Add(entry);
        }
    }

    private void EvictUnused(ulong executionId)
    {
        if (executionId == _lastEvictionExecutionId)
            return;

        _lastEvictionExecutionId = executionId;
        foreach (KeyValuePair<TDesc, FreeList> pair in _free)
        {
            FreeList list = pair.Value;
            ulong retention = executionId - list.LastRentedExecutionId <= RetentionExecutions ? SpareRetentionExecutions : RetentionExecutions;
            bool evicted = false;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                Entry entry = list[i];
                if (executionId - entry.LastRentedExecutionId <= retention)
                    continue;

                list.RemoveAt(i);
                _dispose(entry.Resource);
                evicted = true;
            }

            // A list Rent emptied keeps its key, as its entries come back when their execution completes
            if (evicted && list.Count == 0)
                _emptyKeys.Add(pair.Key);
        }

        foreach (TDesc key in _emptyKeys)
            _free.Remove(key);
        _emptyKeys.Clear();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            foreach (Entry entry in _rented)
                _dispose(entry.Resource);
            _rented.Clear();

            foreach (FreeList list in _free.Values)
                foreach (Entry entry in list)
                    _dispose(entry.Resource);
            _free.Clear();
        }
    }

    private sealed class FreeList : List<Entry>
    {
        public ulong LastRentedExecutionId;
    }

    private sealed class Entry(TResource resource, TDesc desc)
    {
        public TResource Resource { get; } = resource;
        public TDesc Desc { get; } = desc;
        public ulong RentedExecutionId;
        public ulong LastRentedExecutionId;
    }
}
