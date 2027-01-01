// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Runtime.CompilerServices;

using Prowl.Ember;

namespace Prowl.Runtime;

/// <summary>
/// A list of listeners that is invoked without allocating, as a replacement for a hot path event.
/// <see cref="Add"/> returns a handle that removes the listener in O(1), and listeners can be added or
/// removed while the list is being invoked.
/// </summary>
public sealed class ListenerList<T> where T : class
{
    /// <summary>The handle <see cref="Add"/> returns for a null listener, and a safe default for stored handles.</summary>
    public const int InvalidHandle = -1;

    private const int MinNullsBeforeCompact = 8;

    [ReloadIgnore]
    private static readonly bool s_useValueEquality = typeof(Delegate).IsAssignableFrom(typeof(T));

    private T?[] _listeners;
    private int[] _slotToHandle;
    private int[] _handleToSlot;
    private int[] _freeHandles;

    private int _count;
    private int _nullCount;
    private int _handleCount;
    private int _freeHandleCount;
    private int _invokeDepth;
    private readonly Action<T> _invoke;

    /// <summary>How many listeners are registered.</summary>
    public int Count => _count - _nullCount;

    /// <param name="invoke">Calls one listener, run for each listener by <see cref="Invoke"/>.</param>
    /// <param name="capacity">Listeners to make room for up front.</param>
    public ListenerList(Action<T> invoke, int capacity = 0)
    {
        _invoke = invoke;
        _listeners = capacity > 0 ? new T[capacity] : [];
        _slotToHandle = capacity > 0 ? new int[capacity] : [];
        _handleToSlot = capacity > 0 ? new int[capacity] : [];
        _freeHandles = capacity > 0 ? new int[capacity] : [];
    }

    /// <summary>Adds a listener and returns the handle that removes it through <see cref="RemoveAt"/>.</summary>
    public int Add(T? listener)
    {
        if (listener == null)
            return InvalidHandle;

        if (_invokeDepth == 0 && ShouldCompact())
            Compact();

        if (_count == _listeners.Length)
            EnsureSlotCapacity();

        int handle = RentHandle();

        _listeners[_count] = listener;
        _slotToHandle[_count] = handle;
        _handleToSlot[handle] = _count;
        _count++;

        return handle;
    }

    /// <summary>
    /// Removes a listener by the handle <see cref="Add"/> returned. O(1) when the handle still points at
    /// <paramref name="listener"/>, otherwise it falls back to <see cref="Remove"/>.
    /// </summary>
    public void RemoveAt(int handle, T? listener)
    {
        if (listener == null)
            return;

        if ((uint)handle < (uint)_handleCount)
        {
            int slot = _handleToSlot[handle];
            if ((uint)slot < (uint)_count && Matches(_listeners[slot], listener))
            {
                FreeSlot(slot);
                return;
            }
        }

        Remove(listener);
    }

    /// <summary>Removes the most recently added match for <paramref name="listener"/>, searching the list.</summary>
    public void Remove(T? listener)
    {
        if (listener == null)
            return;

        T?[] listeners = _listeners;

        for (int i = _count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(listeners[i], listener))
                continue;

            FreeSlot(i);
            return;
        }

        if (!s_useValueEquality)
            return;

        for (int i = _count - 1; i >= 0; i--)
        {
            T? current = listeners[i];
            if (current == null || !current.Equals(listener))
                continue;

            FreeSlot(i);
            return;
        }
    }

    /// <summary>Calls every listener. Ones added during the call wait for the next one.</summary>
    public void Invoke()
    {
        int count = _count;
        _invokeDepth++;

        try
        {
            for (int i = 0; i < count; i++)
            {
                T? listener = _listeners[i];
                if (listener != null)
                    _invoke(listener);
            }
        }
        finally
        {
            if (--_invokeDepth == 0 && ShouldCompact())
                Compact();
        }
    }

    /// <summary>Reclaims the slots of removed listeners now. Does nothing while invoking.</summary>
    public void CompactNow()
    {
        if (_invokeDepth == 0 && _nullCount > 0)
            Compact();
    }

    /// <summary>Removes every listener.</summary>
    public void Clear()
    {
        if (_invokeDepth > 0)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_listeners[i] != null)
                    FreeSlot(i);
            }
            return;
        }

        for (int i = 0; i < _count; i++)
        {
            int handle = _slotToHandle[i];
            if (handle != InvalidHandle)
                _handleToSlot[handle] = InvalidHandle;
        }

        Array.Clear(_listeners, 0, _count);
        _count = 0;
        _nullCount = 0;
        _handleCount = 0;
        _freeHandleCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Matches(T? listener, T other)
    {
        if (ReferenceEquals(listener, other))
            return true;

        return s_useValueEquality && listener != null && listener.Equals(other);
    }

    private void FreeSlot(int slot)
    {
        int handle = _slotToHandle[slot];

        if (handle != InvalidHandle)
        {
            _handleToSlot[handle] = InvalidHandle;
            _freeHandles[_freeHandleCount++] = handle;
        }

        _listeners[slot] = null;
        _slotToHandle[slot] = InvalidHandle;
        _nullCount++;
    }

    private int RentHandle()
    {
        if (_freeHandleCount > 0)
            return _freeHandles[--_freeHandleCount];

        if (_handleCount == _handleToSlot.Length)
        {
            int size = _handleToSlot.Length == 0 ? 4 : _handleToSlot.Length * 2;
            Array.Resize(ref _handleToSlot, size);
            Array.Resize(ref _freeHandles, size);
        }

        return _handleCount++;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ShouldCompact() => _nullCount >= MinNullsBeforeCompact && _nullCount * 2 >= _count;

    private void EnsureSlotCapacity()
    {
        if (_invokeDepth == 0 && _nullCount > 0)
        {
            Compact();
            if (_count < _listeners.Length)
                return;
        }

        int size = _listeners.Length == 0 ? 4 : _listeners.Length * 2;
        Array.Resize(ref _listeners, size);
        Array.Resize(ref _slotToHandle, size);
    }

    private void Compact()
    {
        T?[] listeners = _listeners;
        int[] slotToHandle = _slotToHandle;
        int count = _count;
        int write = 0;

        for (int read = 0; read < count; read++)
        {
            T? listener = listeners[read];
            if (listener == null)
                continue;

            int handle = slotToHandle[read];
            listeners[write] = listener;
            slotToHandle[write] = handle;
            _handleToSlot[handle] = write;
            write++;
        }

        Array.Clear(listeners, write, count - write);
        _count = write;
        _nullCount = 0;
    }
}
