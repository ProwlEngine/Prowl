using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Security.Cryptography;
using Prowl.Graphite.Debugger.Trace;

namespace Prowl.Graphite.Debugger.Data;

/// <summary>In-memory content-addressed blob store keyed by SHA-256.</summary>
public sealed class ContentStore
{
    private readonly object _gate = new();
    private readonly Dictionary<BlobRef, byte[]> _blobs = new();
    private ulong _totalBytes;

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _blobs.Count;
            }
        }
    }

    public ulong TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    public BlobRef Put(ReadOnlySpan<byte> data)
    {
        byte[] hash = SHA256.HashData(data);
        BlobRef key = new(new EquatableArray<byte>(ImmutableArray.Create(hash)), (ulong)data.Length);
        lock (_gate)
        {
            if (!_blobs.ContainsKey(key))
            {
                _blobs.Add(key, data.ToArray());
                _totalBytes += (ulong)data.Length;
            }
        }

        return key;
    }

    public KeyValuePair<BlobRef, byte[]>[] Snapshot()
    {
        lock (_gate)
        {
            return _blobs.ToArray();
        }
    }

    public bool Contains(BlobRef blob)
    {
        lock (_gate)
        {
            return _blobs.ContainsKey(blob);
        }
    }

    public bool TryGet(BlobRef blob, out byte[] data)
    {
        lock (_gate)
        {
            if (_blobs.TryGetValue(blob, out byte[]? found))
            {
                data = found;
                return true;
            }
        }

        data = Array.Empty<byte>();
        return false;
    }
}
