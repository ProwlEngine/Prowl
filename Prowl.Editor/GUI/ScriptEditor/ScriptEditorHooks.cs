// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.PaperUI;
using Prowl.Rosetta;

namespace Prowl.Editor.GUI.ScriptEditor;

/// <summary>Hooks the script editor into opening, saving, renames, compiles and settings.</summary>
internal static class ScriptEditorHooks
{
    // Detached first: [InitializeOnLoad] runs on every reload, and hot reload carries old subscriptions over.
    [InitializeOnLoad]
    private static void Register()
    {
        ScriptEditors.Opener = Open;

        SaveManager.OnSave -= ScriptEditorWindow.SaveAll;
        SaveManager.OnSave += ScriptEditorWindow.SaveAll;
        SaveManager.CollectUnsaved -= ScriptEditorWindow.CollectUnsaved;
        SaveManager.CollectUnsaved += ScriptEditorWindow.CollectUnsaved;
        SaveManager.CollectUnsavedIn -= ScriptEditorWindow.CollectUnsavedIn;
        SaveManager.CollectUnsavedIn += ScriptEditorWindow.CollectUnsavedIn;
        SaveManager.OnSaveIn -= ScriptEditorWindow.SaveIn;
        SaveManager.OnSaveIn += ScriptEditorWindow.SaveIn;

        EditorAssetBackend.OnAssetMoved -= ScriptRenames.OnAssetMoved;
        EditorAssetBackend.OnAssetMoved += ScriptRenames.OnAssetMoved;
        ScriptAssemblyManager.CompileFinished -= OnCompiled;
        ScriptAssemblyManager.CompileFinished += OnCompiled;
        CodeStyleSettings.Applied -= OnCodeStyle;
        CodeStyleSettings.Applied += OnCodeStyle;
        EditorSetup.ExtraRows -= DrawSetup;
        EditorSetup.ExtraRows += DrawSetup;
    }

    private static bool Open(string path, int line, int column)
    {
        if (Preferences.Get<ScriptEditorPreferences>().OpenScriptsIn != ScriptEditorMode.BuiltIn) return false;
        ScriptEditorWindow.OpenFor(path, line, column);
        return true;
    }

    private static void OnCompiled(ScriptAssemblyManager.CompileReport report) => ScriptWorkspaces.Refresh();

    private static void OnCodeStyle(CodeStyleSettings style) => ScriptWorkspaces.SetStyle(style.ApplyTo);

    private static void DrawSetup(Paper paper)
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
