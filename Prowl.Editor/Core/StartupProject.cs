// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;

using Prowl.Cli;
using Prowl.Editor.GUI;
using Prowl.Editor.GUI.Panels;
using Prowl.Editor.Migration;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Core;

internal enum StartupProjectState
{
    Ready,
    NeedsMigration,
    FromNewerVersion,
    MigrationFailed,
    CannotOpen,
}

/// <summary> The project named on the command line, or the reason it can't be used. </summary>
internal sealed class StartupProject
{
    private readonly string _path;

    public StartupProjectState State { get; private set; }

    /// <summary> The project, or null unless it is <see cref="StartupProjectState.Ready"/>. </summary>
    public Project? Project { get; private set; }

    /// <summary> Why the project can't be used, or empty if it can. </summary>
    public string Error { get; private set; } = "";

    /// <summary> What the editor exits with when it was started only to use this project. </summary>
    public int ExitCode => State switch
    {
        StartupProjectState.Ready => 0,
        StartupProjectState.NeedsMigration => CliProtocol.NeedsMigrationExitCode,
        _ => 1,
    };

    private StartupProject(string path) => _path = path;

    /// <summary> Opens the project without making it the active one. An old project is migrated only if migrate says how to back it up. </summary>
    public static StartupProject Open(string path, MigrationBackupMethod? migrate)
    {
        var startup = new StartupProject(path);
        Project project;
        try
        {
            project = Project.Open(path);
        }
        catch (Exception ex)
        {
            startup.Fail(StartupProjectState.CannotOpen, $"Could not open '{path}': {ex.Message}");
            return startup;
        }

        if (project.IsFromNewerEngine)
        {
            startup.Fail(StartupProjectState.FromNewerVersion, $"'{project.Name}' was saved with a newer version of Prowl ({project.Version}) than this editor ({Project.CurrentVersion}). Update the editor to open it.");
            return startup;
        }

        if (project.NeedsMigration)
        {
            if (migrate is not { } backup)
            {
                startup.Fail(StartupProjectState.NeedsMigration, $"'{project.Name}' needs migrating. Open it in the editor first, or pass --migrate (with --no-backup to keep no backup).");
                return startup;
            }

            try
            {
                ProjectMigration.Migrate(project, backup);
            }
            catch (Exception ex)
            {
                startup.Fail(StartupProjectState.MigrationFailed, ex.Message);
                return startup;
            }
        }

        startup.Project = project;
        return startup;
    }

    private void Fail(StartupProjectState state, string error)
    {
        State = state;
        Error = error;
        Project = null;
    }

    /// <summary> Makes a ready project the active one and starts compiling its scripts. Returns whether that worked. </summary>
    public bool TryActivate()
    {
        if (Project is not { } project) return false;
        try
        {
            project.SetActive();

            // Load user script assemblies before registry scanning, unless the startup compile will replace them
            if (!Program.LoadedEarly) ScriptAssemblyManager.LoadAssembliesOrDefer(project);

            // RequestStartupCompile skips the debounce time entirely and starts the compile process right away.
            // This is crucial since without assemblies correctly compiled the scene would load in with broken
            // references, which require correct script data to be in
            ScriptAssemblyManager.RequestRecompile(true);
            return true;
        }
        catch (Exception ex)
        {
            Fail(StartupProjectState.CannotOpen, $"Could not open '{_path}': {ex.Message}");
            return false;
        }
    }

    /// <summary> Explains on the project launcher why the project didn't open, or offers to migrate it. </summary>
    public void ShowInLauncher()
    {
        if (State is StartupProjectState.NeedsMigration or StartupProjectState.FromNewerVersion)
        {
            ProjectLauncher.TryOpenProject(_path);
            return;
        }

        Debug.LogError(Error);
        Toasts.Warning(Loc.Get(State == StartupProjectState.MigrationFailed ? "launcher.migrate_failed_title" : "launcher.open_failed_title"), Error);
    }

    /// <summary> Closes the editor, reporting the error to the terminal and to the Prowl CLI if it started the editor. </summary>
    public void ExitWithError()
    {
        ConsolePanel.RestoreConsole();
        Debug.LogError(Error);
        if (Program.StartupErrorFile != null)
        {
            try { File.WriteAllText(Program.StartupErrorFile, Error); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.LogError($"Could not write {Program.StartupErrorFile}: {ex.Message}"); }
        }
        Environment.Exit(ExitCode);
    }
}
