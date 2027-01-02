// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;
using System.Reflection.Emit;

using Prowl.Editor.Core;
using Prowl.Editor.Projects.Scripting;
using Prowl.Rosetta;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Checks which notices <see cref="EditorNotices"/> gives the status bar, and in what order.</summary>
public sealed class EditorNoticesTests : IDisposable
{
    /// <summary>Clears the notices, so that no other test sees them.</summary>
    public void Dispose()
    {
        foreach (string key in new[] { "a", "b", "c", "scripts.errors" }) EditorNotices.Clear(key);
    }

    /// <summary>Checks that errors come before warnings, and that setting a notice again replaces it where it is.</summary>
    [Fact]
    public void ErrorsComeFirst_AndAKeyHasOneNotice()
    {
        Set("a", NoticeSeverity.Warning);
        Set("b", NoticeSeverity.Warning);
        Set("c", NoticeSeverity.Error);
        Set("a", NoticeSeverity.Warning, "a2");
        Assert.Equal(["c", "a2", "b"], Shown());

        EditorNotices.Clear("a");
        Assert.Equal(["c", "b"], Shown());
    }

    /// <summary>Checks that script errors are a notice, without counting warnings, until scripts compile again.</summary>
    [Fact]
    public void ScriptErrorsAreANoticeUntilScriptsCompile()
    {
        static ScriptCompiler.CompileDiagnostic Diagnostic(string severity) => new(severity, "", "", 1, 1, "", "");

        ScriptAssemblyManager.UpdateErrorNotice(false, [Diagnostic("Error"), Diagnostic("Warning")]);
        Assert.Equal([Loc.GetPlural("editor.script_errors", 1)], Shown());

        // A compile that broke before it could report anything is still a failure.
        ScriptAssemblyManager.UpdateErrorNotice(false, []);
        Assert.Single(Shown());

        ScriptAssemblyManager.UpdateErrorNotice(true, [Diagnostic("Warning")]);
        Assert.Empty(Shown());
    }

    /// <summary>Checks that a script reload removes notices that belong to scripts, and no others.</summary>
    [Fact]
    public void AScriptReload_RemovesNoticesFromScripts()
    {
        // Built into an assembly that can be unloaded, as scripts are.
        Type script = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Scripts"), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("Scripts").DefineType("Script").CreateType();
        var open = (Action)typeof(EditorNoticesTests).GetMethod(nameof(Open), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(script).CreateDelegate(typeof(Action));
        EditorNotices.Set("a", new EditorNotice(NoticeSeverity.Error, "a", "", open));
        Set("b", NoticeSeverity.Warning);

        EditorNotices.RemoveFromScripts();

        Assert.Equal(["b"], Shown());
    }

    /// <summary>Stands in for a script's click action when <typeparamref name="T"/> is a script type.</summary>
    private static void Open<T>() { }

    /// <summary>Sets a notice, with its key as the text unless another is given.</summary>
    private static void Set(string key, NoticeSeverity severity, string? text = null)
        => EditorNotices.Set(key, new EditorNotice(severity, text ?? key, "", () => { }));

    /// <summary>The text of the current notices, in order.</summary>
    private static string[] Shown()
    {
        var notices = new List<(string Key, EditorNotice Notice)>();
        EditorNotices.CopyTo(notices);
        return [.. notices.Select(n => n.Notice.Text)];
    }
}
