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
        var prefs = Preferences.Get<ScriptEditorPreferences>();
        string previous = prefs.Editor;
        try
        {
            Assert.Contains(ScriptEditors.All, e => e.Name == "Test Editor");
            prefs.Editor = "Test Editor";
            ScriptEditors.Open("Foo.cs", 12, 3);
            Assert.Equal("Foo.cs:12:3", s_opened);
        }
        finally { prefs.Editor = previous; }
    }

    [Fact]
    public void SettingsSavedBeforeTheRegistryCarryOver()
    {
        var prefs = Preferences.Get<ScriptEditorPreferences>();
        var tools = Preferences.Get<ExternalToolsPreferences>();
        (string editor, ScriptEditorMode mode, ExternalScriptEditor external) = (prefs.Editor, prefs.OpenScriptsIn, tools.ScriptEditor);
        try
        {
            prefs.Editor = "";
            prefs.OpenScriptsIn = ScriptEditorMode.External;
            tools.ScriptEditor = ExternalScriptEditor.Rider;
            Assert.Equal("Rider", prefs.ResolvedEditor);

            prefs.OpenScriptsIn = ScriptEditorMode.BuiltIn;
            Assert.Equal(ScriptEditors.BuiltIn, prefs.ResolvedEditor);
        }
        finally { (prefs.Editor, prefs.OpenScriptsIn, tools.ScriptEditor) = (editor, mode, external); }
    }
}
