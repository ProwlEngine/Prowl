// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Immutable;

using Microsoft.CodeAnalysis.Diagnostics;

using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Utils;

namespace Prowl.Editor.Core;

/// <summary>Opens scripts in the <see cref="Opener"/>, then the external script editor, then the system's app for the file.</summary>
public static class ScriptEditors
{
    /// <summary>
    /// Opens a script inside Prowl at a 1 based line and column, or just opens it for line 0. False leaves it to the
    /// external editor. Set from [InitializeOnLoad], since a script reload clears it.
    /// </summary>
    public static Func<string, int, int, bool>? Opener { get; set; }

    internal static void Clear() => Opener = null;

    /// <summary>Opens a script at a 1 based line and column, or just opens it for line 0.</summary>
    public static void Open(string path, int line = 0, int column = 1)
    {
        if (!TryOpen(path, line, column)) ExternalTools.OpenWithSystem(path);
    }

    [AssetDoubleClickHandler(".cs", ".shader", ".glsl", ".compute")]
    private static bool OnDoubleClick(string relativePath, Guid guid)
        => Project.Current is { } project && TryOpen(project.GetAbsolutePath(relativePath));

    private static bool TryOpen(string path, int line = 0, int column = 1)
        => Opener?.Invoke(path, line, column) == true || ExternalTools.OpenScript(path, Math.Max(line, 1), column);

    /// <summary>Prowl's script safety analyzers.</summary>
    public static ImmutableArray<DiagnosticAnalyzer> Analyzers => RoslynScriptBackend.s_scriptAnalyzers;

    /// <summary>What the open project's last compile used for the assembly that owns a script, or null before it has compiled.</summary>
    public static ScriptContext? ContextOf(string scriptPath)
        => Project.Current is { } project && RoslynScriptBackend.TryGetScriptContext(project.RootPath, scriptPath, out ScriptContext? context) ? context : null;
}
