// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor.GUI;

/// <summary>
/// Draws an <see cref="EditorSlot"/> in a named slot of a host, such as an asset editor. Hosts that show their slots
/// as tabs, such as the Environment panel, take the tab's title (a locale key) and icon from here.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EditorSlotAttribute(Type host, string slot) : Attribute
{
    public Type Host { get; } = host;
    public string Slot { get; } = slot;
    public int Order { get; init; }
    public string Title { get; init; } = "";
    public string Icon { get; init; } = "";
}

/// <summary>What draws in a slot. One instance is shared by every host, and replaced when scripts reload.</summary>
public abstract class EditorSlot
{
    /// <summary>Draws the slot. Asset editors pass an <see cref="AssetSlotContext"/>.</summary>
    public abstract void Draw(Paper paper, string id, object? context);
}

/// <summary>The context an asset editor passes to its slots: the asset, and the object it shows, if any.</summary>
public sealed record AssetSlotContext(Guid Asset, EngineObject? Target);

/// <summary>The slots registered with <see cref="EditorSlotAttribute"/>, by host.</summary>
internal static class EditorSlots
{
    internal sealed record Entry(EditorSlotAttribute Attribute, EditorSlot Slot);

    private static readonly Dictionary<Type, List<Entry>> s_slots = [];

    /// <summary>Every slot of a host, in order.</summary>
    public static IReadOnlyList<Entry> For(Type host) => s_slots.TryGetValue(host, out List<Entry>? entries) ? entries : [];

    /// <summary>Draws everything registered for one slot of a host.</summary>
    public static void Draw(Type host, string slot, Paper paper, string id, object? context)
    {
        foreach (Entry entry in For(host))
            if (entry.Attribute.Slot == slot) entry.Slot.Draw(paper, id, context);
    }

    public static void Clear() => s_slots.Clear();

    public static bool Scan(Type type)
    {
        if (type.IsAbstract || !typeof(EditorSlot).IsAssignableFrom(type)) return false;
        if (type.GetCustomAttribute<EditorSlotAttribute>() is not { } attr) return false;
        try
        {
            var entry = new Entry(attr, (EditorSlot)Activator.CreateInstance(type, nonPublic: true)!);
            if (!s_slots.TryGetValue(attr.Host, out List<Entry>? entries))
                s_slots[attr.Host] = entries = [];
            int index = entries.FindIndex(e => e.Attribute.Order > attr.Order);
            entries.Insert(index < 0 ? entries.Count : index, entry);
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Editor] Slot '{type.Name}' could not be created: {ex.Message}");
        }
        return true;
    }
}
