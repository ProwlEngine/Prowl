// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.OrigamiUI;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.SceneView;

/// <summary>A way of editing the scene that changes what core panels offer while active. Every subclass is found and registered.</summary>
public abstract class SceneEditingMode
{
    public abstract bool IsActive { get; }

    /// <summary>Whether components can be added to objects.</summary>
    public virtual bool AllowsComponents => true;

    /// <summary>Whether the scene view shows the 3D cursor even when it is not the pivot.</summary>
    public virtual bool ShowsCursor => false;

    /// <summary>Fills the create menu in place of the GameObject menu. False leaves that in place.</summary>
    public virtual bool BuildCreateMenu(ContextBuilder builder) => false;

    /// <summary>Whether instances of an asset open in this mode rather than as a prefab.</summary>
    public virtual bool CanOpen(Guid asset) => false;

    /// <summary>The menu label for <see cref="Open"/>.</summary>
    public virtual string OpenLabel => "";

    public virtual void Open(Guid asset) { }
}

/// <summary>The registered <see cref="SceneEditingMode"/>s.</summary>
public static class SceneEditingModes
{
    private static readonly List<SceneEditingMode> s_modes = [];

    /// <summary>The mode in use, or null.</summary>
    public static SceneEditingMode? Active => s_modes.Find(m => m.IsActive);

    /// <summary>The mode an asset opens in, or null.</summary>
    public static SceneEditingMode? For(Guid asset) => s_modes.Find(m => m.CanOpen(asset));

    internal static void Clear() => s_modes.Clear();

    internal static void Scan(Type type)
    {
        if (type.IsAbstract || !typeof(SceneEditingMode).IsAssignableFrom(type)) return;
        try { s_modes.Add((SceneEditingMode)Activator.CreateInstance(type)!); }
        catch (Exception ex) { Debug.LogError($"[Editor] Scene editing mode '{type.Name}' could not be created: {ex.Message}"); }
    }
}
