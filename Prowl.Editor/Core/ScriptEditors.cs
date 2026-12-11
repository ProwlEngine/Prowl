// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis.Diagnostics;

using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Utils;
using Prowl.PaperUI;

namespace Prowl.Editor.Core;

/// <summary>A script editor inside Prowl. Register one with <see cref="ScriptEditors.Register"/>.</summary>
public interface IScriptEditorService
{
    /// <summary>Opens a script at a 1 based line and column, or just opens it for line 0. False leaves it to the external editor.</summary>
    bool Open(string path, int line, int column);

    /// <summary>The names of the open scripts in a folder that have unsaved changes.</summary>
    IReadOnlyList<string> UnsavedFilesIn(string folder);

    /// <summary>Saves the open scripts in a folder. Returns the names of any that could not be saved.</summary>
    IReadOnlyList<string> SaveFilesIn(string folder);

    /// <summary>An asset was moved or renamed, between paths relative to the project's assets.</summary>
    void OnAssetMoved(string oldPath, string newPath) { }

    void OnCodeStyleChanged(CodeStyleSettings style) { }

    /// <summary>Scripts compiled, so what was built from them can be refreshed.</summary>
    void OnScriptsCompiled() { }

    /// <summary>A save was requested. Saves the open scripts with changes, and returns a label for the toast, or null if none were.</summary>
    string? Save(bool isAutoSave) => null;

    /// <summary>Adds a label for each open script with unsaved changes.</summary>
    void CollectUnsaved(List<string> unsaved) { }

    /// <summary>Draws this editor's rows in the first run setup.</summary>
    void DrawSetup(Paper paper) { }
}

/// <summary>Opens scripts in the registered <see cref="IScriptEditorService"/>, or the external editor without one.</summary>
public static class ScriptEditors
{
    internal static IScriptEditorService? Current { get; private set; }

    // Hooked here, in the engine, as a package's own subscription would outlive its assembly on a reload.
    static ScriptEditors()
    {
        SaveManager.OnSave += () => Current?.Save(SaveManager.IsAutoSave);
        SaveManager.CollectUnsaved += unsaved => Current?.CollectUnsaved(unsaved);
        ScriptAssemblyManager.CompileFinished += _ => Current?.OnScriptsCompiled();
    }

    /// <summary>Sets the script editor. Call from [InitializeOnLoad], since a script reload clears it.</summary>
    public static void Register(IScriptEditorService service) => Current = service;

    internal static void Clear() => Current = null;

    /// <summary>Opens a script at a 1 based line and column, or just opens it for line 0, with the system's app for the file when no editor takes it.</summary>
    public static void Open(string path, int line = 0, int column = 1)
    {
        if (!TryOpen(path, line, column)) ExternalTools.OpenWithSystem(path);
    }

    [AssetDoubleClickHandler(".cs", ".shader", ".glsl", ".compute")]
    private static bool OnDoubleClick(string relativePath, Guid guid)
        => Project.Current is { } project && TryOpen(project.GetAbsolutePath(relativePath));

    private static bool TryOpen(string path, int line = 0, int column = 1)
        => Current?.Open(path, line, column) == true || ExternalTools.OpenScript(path, Math.Max(line, 1), column);

    internal static void OnAssetMoved(string oldPath, string newPath) => Current?.OnAssetMoved(oldPath, newPath);

    /// <summary>Prowl's script safety analyzers.</summary>
    public static ImmutableArray<DiagnosticAnalyzer> Analyzers => RoslynScriptBackend.s_scriptAnalyzers;

    /// <summary>What the open project's last compile used for the assembly that owns a script, or null before it has compiled.</summary>
    public static ScriptContext? ContextOf(string scriptPath)
        => Project.Current is { } project && RoslynScriptBackend.TryGetScriptContext(project.RootPath, scriptPath, out ScriptContext? context) ? context : null;
}
