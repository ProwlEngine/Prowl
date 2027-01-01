// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.GUI.ScriptEditor;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;

using Xunit;

namespace Prowl.Editor.Test;

public class ScriptEditorsTests
{
    private static string? s_opened;

    [ScriptEditor("Test Editor")]
    private static void OpenInTestEditor(string path, int line, int column) => s_opened = $"{path}:{line}:{column}";

    [Fact]
    public void ScannedEditorIsListedAndOpensThePickedScript()
    {
        var tools = Preferences.Get<ExternalToolsPreferences>();
        string previous = tools.OpenScriptsIn;
        try
        {
            Assert.Contains(ScriptEditors.All, e => e.Name == "Test Editor");
            tools.OpenScriptsIn = "Test Editor";
            ScriptEditors.Open("Foo.cs", 12, 3);
            Assert.Equal("Foo.cs:12:3", s_opened);
        }
        finally { tools.OpenScriptsIn = previous; }
    }

    [Fact]
    public void SettingsSavedBeforeTheRegistryCarryOver()
    {
        var prefs = Preferences.Get<ScriptEditorPreferences>();
        var tools = Preferences.Get<ExternalToolsPreferences>();
        (string editor, ScriptEditorMode mode, ExternalScriptEditor external) = (tools.OpenScriptsIn, prefs.OpenScriptsIn, tools.ScriptEditor);
        try
        {
            tools.OpenScriptsIn = "";
            prefs.OpenScriptsIn = ScriptEditorMode.External;
            tools.ScriptEditor = ExternalScriptEditor.Rider;
            ScriptEditorHooks.CarryOverOpenScriptsIn();
            Assert.Equal("Rider", tools.ResolvedScriptEditor);

            prefs.OpenScriptsIn = ScriptEditorMode.BuiltIn;
            ScriptEditorHooks.CarryOverOpenScriptsIn();
            Assert.Equal(ScriptEditors.BuiltIn, tools.ResolvedScriptEditor);
        }
        finally { (tools.OpenScriptsIn, prefs.OpenScriptsIn, tools.ScriptEditor) = (editor, mode, external); }
    }
}
