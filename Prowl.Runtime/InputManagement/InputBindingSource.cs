// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

namespace Prowl.Runtime;

/// <summary>Reads kinds of <see cref="InputBinding"/> the engine doesn't have, such as a headset's controllers.</summary>
public abstract class InputBindingSource
{
    private static readonly Dictionary<InputBindingType, InputBindingSource> s_sources = [];

    public static void Register(InputBindingType type, InputBindingSource source) => s_sources[type] = source;

    public static void Unregister(InputBindingType type) => s_sources.Remove(type);

    internal static InputBindingSource? For(InputBindingType type) => s_sources.GetValueOrDefault(type);

    /// <summary>Whether a button style binding is held.</summary>
    public abstract bool IsPressed(InputBinding binding);

    /// <summary>The binding's value, a float or a Float2.</summary>
    public abstract object ReadValue(InputBinding binding);
}
