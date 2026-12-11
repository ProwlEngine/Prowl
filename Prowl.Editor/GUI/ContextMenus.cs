// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

using Prowl.OrigamiUI;
using Prowl.Runtime;

namespace Prowl.Editor.GUI;

/// <summary>Adds items to a panel's context menu. Goes on a static void method taking a <see cref="ContextBuilder"/> and the menu's target.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class ContextMenuItemsAttribute : Attribute
{
    public int Order { get; init; }
}

/// <summary>The target of the hierarchy's menu: everything selected, and the object it was opened on.</summary>
public sealed record HierarchyMenuTarget(IReadOnlyList<GameObject> Selected, GameObject Clicked);

/// <summary>The target of the project panel's menu: the asset it was opened on.</summary>
public sealed record ProjectMenuTarget(Guid Asset);

/// <summary>The target of the scene view's settings menu.</summary>
public sealed record SceneViewSettingsTarget;

/// <summary>Lets a scene view setting persist in the panel's layout state. Subscribe from [InitializeOnLoad].</summary>
public static class SceneViewState
{
    public static event Action<System.Text.Json.Nodes.JsonObject>? Saving;
    public static event Action<System.Text.Json.Nodes.JsonObject>? Restoring;

    internal static void Save(System.Text.Json.Nodes.JsonObject state) => Saving?.Invoke(state);
    internal static void Restore(System.Text.Json.Nodes.JsonObject state) => Restoring?.Invoke(state);
    internal static void Clear() { Saving = null; Restoring = null; }
}

/// <summary>The items registered with <see cref="ContextMenuItemsAttribute"/>, by the type of target they take.</summary>
public static class ContextMenus
{
    private static readonly List<(int Order, MethodInfo Method)> s_methods = [];

    internal static void Clear() => s_methods.Clear();

    internal static void Scan(MethodInfo method)
    {
        if (method.GetCustomAttribute<ContextMenuItemsAttribute>() is not { } attr) return;
        if (method.GetParameters() is not [{ } builder, _] || builder.ParameterType != typeof(ContextBuilder)) return;
        int index = s_methods.FindIndex(m => m.Order > attr.Order);
        s_methods.Insert(index < 0 ? s_methods.Count : index, (attr.Order, method));
    }

    internal static void AddItems<T>(ContextBuilder builder, T target)
    {
        foreach ((_, MethodInfo method) in s_methods.ToArray())
        {
            if (method.GetParameters()[1].ParameterType != typeof(T)) continue;
            try { method.CreateDelegate<Action<ContextBuilder, T>>()(builder, target); }
            catch (Exception ex) { Debug.LogException($"[Editor] {method.DeclaringType?.Name}.{method.Name} threw", ex); }
        }
    }
}
