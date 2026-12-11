// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor.Inspector;

/// <summary>Draws in a slot of an asset editor. Goes on a static void method matching <see cref="AssetEditorExtensions.Drawer"/>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AssetEditorExtensionAttribute(Type editorType, string slot) : Attribute
{
    public Type EditorType { get; } = editorType;
    public string Slot { get; } = slot;

    internal static void Scan(MethodInfo method)
    {
        if (method.GetCustomAttribute<AssetEditorExtensionAttribute>() is { } attr)
            AssetEditorExtensions.Register(attr.EditorType, attr.Slot, method.CreateDelegate<AssetEditorExtensions.Drawer>());
    }
}

/// <summary>What packages draw inside asset editors, registered with <see cref="AssetEditorExtensionAttribute"/>.</summary>
public static class AssetEditorExtensions
{
    public delegate void Drawer(Paper paper, string id, Guid asset, EngineObject? target);

    private static readonly Dictionary<(Type Editor, string Slot), List<Drawer>> s_drawers = [];

    internal static void Clear() => s_drawers.Clear();

    internal static void Register(Type editorType, string slot, Drawer drawer)
    {
        if (!s_drawers.TryGetValue((editorType, slot), out List<Drawer>? drawers))
            s_drawers[(editorType, slot)] = drawers = [];
        drawers.Add(drawer);
    }

    /// <summary>Draws everything registered for a slot. An asset editor calls this where the slot goes.</summary>
    public static void Draw(Type editorType, string slot, Paper paper, string id, Guid asset, EngineObject? target)
    {
        if (!s_drawers.TryGetValue((editorType, slot), out List<Drawer>? drawers)) return;
        foreach (Drawer drawer in drawers) drawer(paper, id, asset, target);
    }
}
