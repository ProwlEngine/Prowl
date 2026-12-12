// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Projects.Settings;
using Prowl.Editor.Theming;
using Prowl.Editor.Utils;

namespace Prowl.Editor.GUI.ScriptEditor;

/// <summary>Hooks the script editor into opening, saving, renames, compiles and settings.</summary>
internal static class ScriptEditorHooks
{
    // Detached first: [InitializeOnLoad] runs on every reload, and hot reload carries old subscriptions over.
    [InitializeOnLoad]
    private static void Register()
    {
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
        ProjectSettingsBase.Applied -= OnSettingsApplied;
        ProjectSettingsBase.Applied += OnSettingsApplied;
        ScriptWorkspaces.SetStyle(EditorRegistries.GetSettings<CodeStyleSettings>().ApplyTo);
        CarryOverOpenScriptsIn();
    }

    // Kept in memory only: it is saved with the next change to External Tools.
    internal static void CarryOverOpenScriptsIn()
    {
        var tools = Preferences.Get<ExternalToolsPreferences>();
        if (tools.OpenScriptsIn.Length > 0) return;
        if (Preferences.Get<ScriptEditorPreferences>().OpenScriptsIn == ScriptEditorMode.BuiltIn)
            tools.OpenScriptsIn = ScriptEditors.BuiltIn;
    }

    [ScriptEditor(ScriptEditors.BuiltIn, Order = 0)]
    private static void Open(string path, int line, int column) => ScriptEditorWindow.OpenFor(path, line, column);

    private static void OnCompiled(ScriptAssemblyManager.CompileReport report) => ScriptWorkspaces.Refresh();

    private static void OnSettingsApplied(ProjectSettingsBase settings)
    {
        if (settings is CodeStyleSettings style) ScriptWorkspaces.SetStyle(style.ApplyTo);
    }
}
