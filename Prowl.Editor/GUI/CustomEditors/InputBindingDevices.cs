// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.PaperUI;
using Prowl.Runtime;

using Color = System.Drawing.Color;

namespace Prowl.Editor.Inspector;

/// <summary>A control a binding can point at, as listed in the binding picker.</summary>
public sealed record InputControlOption(string Label, bool GivesVector, Action<InputBinding> Apply, Func<InputBinding, bool> Matches);

/// <summary>
/// A device the input action editor can bind, for bindings an <see cref="InputBindingSource"/> reads. Classes that
/// implement it are found on their own, and need a constructor without parameters.
/// </summary>
public abstract class InputBindingDevice
{
    private static readonly List<InputBindingDevice> s_all = [];

    public static IReadOnlyList<InputBindingDevice> All => s_all;

    public abstract string Name { get; }
    public abstract string Icon { get; }
    public abstract Color Color { get; }

    /// <summary>Whether a binding reads this device.</summary>
    public abstract bool Owns(InputBinding binding);

    public abstract string ControlName(InputBinding binding);

    /// <summary>Whether a binding gives a Float2 rather than a float.</summary>
    public virtual bool GivesVector(InputBinding binding) => false;

    public virtual bool IsAnalog(InputBinding binding) => false;

    public abstract InputBinding CreateDefault(bool wantsVector);

    public abstract IEnumerable<InputControlOption> Options();

    /// <summary>Draws beside the options, for a binding being edited, or null when one is being added.</summary>
    public virtual void OnGUI(Paper paper, string id, InputBinding? binding) { }

    internal static void Clear() => s_all.Clear();

    internal static void Scan(Type type)
    {
        if (!type.IsAbstract && typeof(InputBindingDevice).IsAssignableFrom(type))
            s_all.Add((InputBindingDevice)Activator.CreateInstance(type)!);
    }
}
