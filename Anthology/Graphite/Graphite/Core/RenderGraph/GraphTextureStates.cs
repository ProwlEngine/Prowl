using System.Collections.Generic;

namespace Prowl.Graphite;

internal sealed class GraphTextureStates
{
    private static readonly Dictionary<Texture, TextureState> s_none = [];

    private readonly Dictionary<Texture, TextureState> _states;
    private readonly Dictionary<Texture, TextureState> _allowed;
    private readonly Dictionary<Texture, TextureState>? _moved;

    internal GraphTextureStates(Dictionary<Texture, TextureState> states, Dictionary<Texture, TextureState>? allowed = null)
    {
        _states = [with(states)];
        _allowed = allowed ?? s_none;
    }

    private GraphTextureStates(GraphTextureStates from, Texture texture, TextureState state)
    {
        _states = from._states;
        _allowed = from._allowed;
        _moved = from._moved is null ? [] : [with(from._moved)];
        _moved[texture] = state;
    }

    internal TextureState? StateOf(Texture texture)
    {
        if (_moved is not null && _moved.TryGetValue(texture, out TextureState moved))
            return moved;
        return _states.TryGetValue(texture, out TextureState state) ? state : null;
    }

    internal bool Allows(Texture texture, TextureState state)
        => _allowed.TryGetValue(texture, out TextureState allowed) && (allowed & state) != 0;

    /// <summary>Returns a copy with one texture moved; the unchanged states are shared, not copied.</summary>
    internal GraphTextureStates With(Texture texture, TextureState state) => new(this, texture, state);

    internal void CopyTo(Dictionary<Texture, TextureState> states)
    {
        foreach ((Texture texture, TextureState state) in _states)
            states[texture] = state;
        if (_moved is null)
            return;

        foreach ((Texture texture, TextureState state) in _moved)
            states[texture] = state;
    }
}
