// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Editor.Core;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.Rosetta;

namespace Prowl.Editor.GUI.ScriptEditor;

internal sealed class ScriptEditorService : IScriptEditorService
{
    [InitializeOnLoad]
    private static void Register() => ScriptEditors.Register(new ScriptEditorService());

    public bool Open(string path, int line, int column)
    {
        if (Preferences.Get<ScriptEditorPreferences>().OpenScriptsIn != ScriptEditorMode.BuiltIn) return false;
        ScriptEditorWindow.OpenFor(path, line, column);
        return true;
    }

    public IReadOnlyList<string> UnsavedFilesIn(string folder) => ScriptEditorWindow.UnsavedFilesIn(folder);

    public IReadOnlyList<string> SaveFilesIn(string folder) => ScriptEditorWindow.SaveFilesIn(folder);

    public void OnAssetMoved(string oldPath, string newPath) => ScriptRenames.OnAssetMoved(oldPath, newPath);

    public void OnCodeStyleChanged(CodeStyleSettings style) => ScriptWorkspaces.SetStyle(style.ApplyTo);

    public void DrawSetup(Paper paper)
    {
        ScriptEditorPreferences script = Preferences.Get<ScriptEditorPreferences>();
        EditorGUI.SettingsRow(paper, "setup_script", Loc.Get("setup.script_editor"), () =>
            EditorGUI.EnumDropdown(paper, "setup_script_v", script.OpenScriptsIn, v =>
            {
                script.OpenScriptsIn = v;
                Preferences.Changed(Preferences.SectionOf(script));
            }).Show());
    }
}
