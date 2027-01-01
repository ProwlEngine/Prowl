// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

namespace Prowl.PaperUI;

/// <summary>
/// Pairs a captured value with a handler that takes it, as a delegate of the event's own shape.
/// Instances and their delegates are pooled, so registering a stateful handler every frame doesn't
/// allocate a closure and a delegate each time. The <see cref="Paper"/> that rented one disposes it,
/// which returns it to the pool, when it begins its next frame.
/// </summary>
internal sealed class StateHandler<TState, TEvent> : IDisposable
{
    // One pool per thread, so renting never locks even with several Paper instances around.
    [ThreadStatic] private static Stack<StateHandler<TState, TEvent>>? s_pool;

    private readonly Action<TEvent> _invoke;
    private TState _state = default!;
    private Action<TState, TEvent>? _handler;

    private StateHandler() => _invoke = Invoke;

    private void Invoke(TEvent e) => _handler?.Invoke(_state, e);

    /// <summary>Rents a delegate that calls <paramref name="handler"/> with <paramref name="state"/>, valid until <paramref name="paper"/> begins its next frame.</summary>
    public static Action<TEvent> Rent(Paper paper, TState state, Action<TState, TEvent> handler)
    {
        Stack<StateHandler<TState, TEvent>> pool = s_pool ??= new Stack<StateHandler<TState, TEvent>>();
        StateHandler<TState, TEvent> instance = pool.Count > 0 ? pool.Pop() : new StateHandler<TState, TEvent>();
        instance._state = state;
        instance._handler = handler;
        paper.TrackPooledHandler(instance);
        return instance._invoke;
    }

    // Disposing clears the handler and returns it to its pool, ready to be rented again.
    void IDisposable.Dispose()
    {
        _state = default!;
        _handler = null;
        (s_pool ??= new Stack<StateHandler<TState, TEvent>>()).Push(this);
    }
}

/// <summary>
/// Pairs a captured value with a two-argument handler that takes it, as a delegate of the event's
/// own shape. Pooled like <see cref="StateHandler{TState, TEvent}"/>.
/// </summary>
internal sealed class StateHandler<TState, TArg1, TArg2> : IDisposable
{
    [ThreadStatic] private static Stack<StateHandler<TState, TArg1, TArg2>>? s_pool;

    private readonly Action<TArg1, TArg2> _invoke;
    private TState _state = default!;
    private Action<TState, TArg1, TArg2>? _handler;

    private StateHandler() => _invoke = Invoke;

    private void Invoke(TArg1 arg1, TArg2 arg2) => _handler?.Invoke(_state, arg1, arg2);

    /// <summary>Rents a delegate that calls <paramref name="handler"/> with <paramref name="state"/>, valid until <paramref name="paper"/> begins its next frame.</summary>
    public static Action<TArg1, TArg2> Rent(Paper paper, TState state, Action<TState, TArg1, TArg2> handler)
    {
        Stack<StateHandler<TState, TArg1, TArg2>> pool = s_pool ??= new Stack<StateHandler<TState, TArg1, TArg2>>();
        StateHandler<TState, TArg1, TArg2> instance = pool.Count > 0 ? pool.Pop() : new StateHandler<TState, TArg1, TArg2>();
        instance._state = state;
        instance._handler = handler;
        paper.TrackPooledHandler(instance);
        return instance._invoke;
    }

    // Disposing clears the handler and returns it to its pool, ready to be rented again.
    void IDisposable.Dispose()
    {
        _state = default!;
        _handler = null;
        (s_pool ??= new Stack<StateHandler<TState, TArg1, TArg2>>()).Push(this);
    }
}
