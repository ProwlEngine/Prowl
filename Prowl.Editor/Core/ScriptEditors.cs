// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.Editor.GUI.ScriptEditor;
using Prowl.Editor.Projects;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;
using Prowl.OrigamiUI;
using Prowl.Runtime;

namespace Prowl.Editor.Core;

/// <summary>Opens a script at a 1 based line and column, or just opens it for line 0.</summary>
public delegate void ScriptOpener(string path, int line, int column);

/// <summary>
/// Registers a <see cref="ScriptOpener"/> method as a script editor, listed in Preferences > Script Editor under
/// <paramref name="name"/>. Every way of opening a script goes to the one picked there.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class ScriptEditorAttribute(string name) : Attribute
{
    public string Name { get; } = name;

    public int Order { get; init; } = 50;
}

/// <summary>One registered script editor.</summary>
public sealed record ScriptEditorEntry(string Name, int Order, ScriptOpener Open);

/// <summary>The registered script editors, and opening scripts in the one picked in the preferences.</summary>
public static class ScriptEditors
{
    public const string BuiltIn = "Built-in";
    public const string SystemDefault = "System Default";

    private static readonly List<ScriptEditorEntry> s_editors = [];

    /// <summary>Every script editor, in display order.</summary>
    public static IReadOnlyList<ScriptEditorEntry> All => s_editors;

    /// <summary>The name of the editor scripts open in.</summary>
    public static string Selected => Preferences.Get<ScriptEditorPreferences>().ResolvedEditor;

    public static void Register(string name, ScriptOpener open, int order = 50)
    {
        s_editors.RemoveAll(e => e.Name == name);
        s_editors.Add(new ScriptEditorEntry(name, order, open));
        s_editors.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : string.CompareOrdinal(a.Name, b.Name));
    }

    public static ScriptEditorEntry? Find(string name) => s_editors.Find(e => e.Name == name);

    internal static void Clear() => s_editors.Clear();

    internal static void Scan(MethodInfo method)
    {
        if (method.GetCustomAttribute<ScriptEditorAttribute>() is not { } attr) return;
        try { Register(attr.Name, method.CreateDelegate<ScriptOpener>(), attr.Order); }
        catch (Exception ex)
        {
            Debug.LogWarning($"ScriptEditors: {method.DeclaringType?.Name}.{method.Name} must be 'void Open(string path, int line, int column)': {ex.Message}");
        }
    }

    /// <summary>Opens a script in the picked editor at a 1 based line and column, or just opens it for line 0.</summary>
    public static void Open(string path, int line = 0, int column = 1) => OpenWith(Selected, path, line, column);

    /// <summary>Opens a script in a named editor. One that is not registered falls back to the built in editor.</summary>
    public static void OpenWith(string name, string path, int line = 0, int column = 1)
    {
        ScriptEditorEntry? editor = Find(name) ?? Find(BuiltIn);
        if (editor == null)
        {
            ExternalTools.OpenWithSystem(path);
            return;
        }

        try { editor.Open(path, line, column); }
        catch (Exception ex) { Toasts.Error($"{editor.Name} could not open the script", ex.Message); }
    }

    [AssetDoubleClickHandler(".cs", ".shader", ".glsl", ".compute")]
    private static bool OnDoubleClick(string relativePath, Guid guid)
    {
        if (Project.Current is not { } project) return false;
        Open(project.GetAbsolutePath(relativePath));
        return true;
    }

    [ScriptEditor(SystemDefault, Order = 1000)]
    private static void OpenWithSystem(string path, int line, int column) => ExternalTools.OpenWithSystem(path);
}
