using System.Collections.Generic;

namespace Prowl.Graphite;

internal sealed class GraphTextureStates
{
    private static readonly Dictionary<Texture, TextureState> s_none = [];

    private readonly Dictionary<Texture, TextureState> _states;
    private readonly Dictionary<Texture, TextureState> _allowed;
    private readonly Dictionary<Texture, TextureState>? _moved;
    private readonly bool _reusable;

    internal uint Version { get; private set; }

    internal GraphTextureStates(Dictionary<Texture, TextureState> states, Dictionary<Texture, TextureState>? allowed = null)
    {
        _states = [with(states)];
        _allowed = allowed ?? s_none;
    }

    internal GraphTextureStates(
        Dictionary<Texture, TextureState> sharedStates,
        Dictionary<Texture, TextureState>? sharedAllowed,
        bool reusable)
    {
        _states = sharedStates;
        _allowed = sharedAllowed ?? s_none;
        _moved = reusable ? [] : null;
        _reusable = reusable;
    }

    private GraphTextureStates(GraphTextureStates from, Texture texture, TextureState state)
    {
        _states = from._states;
        _allowed = from._allowed;
        _moved = from._moved is null ? [] : [with(from._moved)];
        _moved[texture] = state;
    }

    internal void Reset()
    {
        _moved?.Clear();
        Version++;
    }

    internal TextureState? StateOf(Texture texture)
    {
        if (_moved is not null && _moved.TryGetValue(texture, out TextureState moved))
            return moved;
        return _states.TryGetValue(texture, out TextureState state) ? state : null;
    }

    internal bool Allows(Texture texture, TextureState state)
        => _allowed.TryGetValue(texture, out TextureState allowed) && (allowed & state) != 0;

    /// <summary>Returns states with one texture moved; reusable pass states update in place and bump <see cref="Version"/>.</summary>
    internal GraphTextureStates With(Texture texture, TextureState state)
    {
        if (_reusable)
        {
            _moved![texture] = state;
            Version++;
            return this;
        }
        return new(this, texture, state);
    }

    internal void CopyTo(Dictionary<Texture, TextureState> states)
    {
        if (!ReferenceEquals(_states, states))
        {
            foreach ((Texture texture, TextureState state) in _states)
                states[texture] = state;
        }
        if (_moved is null)
            return;

        foreach ((Texture texture, TextureState state) in _moved)
            states[texture] = state;
    }
}
