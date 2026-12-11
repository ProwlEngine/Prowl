// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.PaperUI;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.Panels;

/// <summary>Adds a <see cref="PanelSection"/> to a panel that shows registered sections after its own, such as <see cref="EnvironmentPanel"/>.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PanelSectionAttribute(Type panelType, string id) : Attribute
{
    public Type PanelType { get; } = panelType;
    public string Id { get; } = id;
    public int Order { get; init; }
}

/// <summary>A section of a panel. One instance is shared by every open copy of the panel, and replaced when scripts reload.</summary>
public abstract class PanelSection
{
    public abstract string Title { get; }
    public virtual string Icon => "";

    /// <summary>Runs whenever the panel draws, even while another section is showing.</summary>
    public virtual void Update() { }

    public abstract void Draw(Paper paper, string id);
}

/// <summary>The sections registered with <see cref="PanelSectionAttribute"/>.</summary>
public static class PanelSections
{
    private static readonly Dictionary<Type, List<(string Id, int Order, PanelSection Section)>> s_sections = [];

    /// <summary>A panel's registered sections, in order.</summary>
    public static IReadOnlyList<(string Id, int Order, PanelSection Section)> For(Type panelType)
        => s_sections.TryGetValue(panelType, out List<(string, int, PanelSection)>? sections) ? sections : [];

    internal static void Clear() => s_sections.Clear();

    internal static void Scan(Type type)
    {
        if (type.IsAbstract || !typeof(PanelSection).IsAssignableFrom(type)) return;
        if (type.GetCustomAttribute<PanelSectionAttribute>() is not { } attr) return;
        try
        {
            var section = (PanelSection)Activator.CreateInstance(type)!;
            if (!s_sections.TryGetValue(attr.PanelType, out List<(string Id, int Order, PanelSection Section)>? sections))
                s_sections[attr.PanelType] = sections = [];
            int index = sections.FindIndex(s => s.Order > attr.Order);
            sections.Insert(index < 0 ? sections.Count : index, (attr.Id, attr.Order, section));
        }
        catch (Exception ex)
        {
            Debug.LogError($"[Editor] Panel section '{type.Name}' could not be created: {ex.Message}");
        }
    }
}
