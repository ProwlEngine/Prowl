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
    // A description not rented for this many executions loses its free entries, so sizes a resized view left behind are freed within frames
    internal const ulong RetentionExecutions = 4;

    // Spare entries of a description still being rented last longer, as a GPU that falls behind for a moment needs them again
    internal const ulong SpareRetentionExecutions = 120;

    private readonly GraphicsDevice _device = device;
    private readonly Func<TDesc, TResource> _create = create;
    private readonly Action<TResource> _dispose = dispose;
    private readonly string _name = name;
    private readonly object _lock = new();
    private readonly Dictionary<TDesc, FreeList> _free = [];
    private readonly List<Entry> _rented = [];
    private ulong _lastEvictionExecutionId;
    private bool _disposed;

    public TResource Rent(in TDesc desc, ulong executionId)
    {
        lock (_lock)
        {
            if (_disposed)
                throw new RenderException($"Cannot rent from a disposed {_name} pool.");

            ReclaimCompleted();
            FreeList free = FreeListOf(desc);
            free.LastRentedExecutionId = Math.Max(free.LastRentedExecutionId, executionId);
            EvictUnused(executionId);

            Entry entry;
            if (free.Entries.Count > 0)
            {
                entry = free.Entries[^1];
                free.Entries.RemoveAt(free.Entries.Count - 1);
            }
            else
            {
                entry = new Entry(_create(desc), desc);
            }

            entry.LastRentedExecutionId = executionId;
            _rented.Add(entry);
            return entry.Resource;
        }
    }

    private void ReclaimCompleted()
    {
        for (int i = _rented.Count - 1; i >= 0; i--)
        {
            Entry entry = _rented[i];
            if (!_device.IsExecutionIdComplete(entry.LastRentedExecutionId))
                continue;

            _rented.RemoveAt(i);
            FreeListOf(entry.Desc).Entries.Add(entry);
        }
    }

    private FreeList FreeListOf(in TDesc desc)
    {
        if (!_free.TryGetValue(desc, out FreeList? free))
            _free[desc] = free = new FreeList();
        return free;
    }

    private void EvictUnused(ulong executionId)
    {
        if (executionId == _lastEvictionExecutionId)
            return;

        _lastEvictionExecutionId = executionId;
        foreach ((TDesc desc, FreeList free) in _free)
        {
            bool unused = free.LastRentedExecutionId + RetentionExecutions < executionId;
            for (int i = free.Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = free.Entries[i];
                if (!unused && entry.LastRentedExecutionId + SpareRetentionExecutions >= executionId)
                    continue;

                free.Entries.RemoveAt(i);
                _dispose(entry.Resource);
            }

            if (unused)
                _free.Remove(desc);
        }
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

            foreach (FreeList free in _free.Values)
                foreach (Entry entry in free.Entries)
                    _dispose(entry.Resource);
            _free.Clear();
        }
    }

    private sealed class FreeList
    {
        public readonly List<Entry> Entries = [];
        public ulong LastRentedExecutionId;
    }

    private sealed class Entry(TResource resource, TDesc desc)
    {
        public TResource Resource { get; } = resource;
        public TDesc Desc { get; } = desc;
        public ulong LastRentedExecutionId;
    }
}
