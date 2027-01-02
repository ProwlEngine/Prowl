using System;
using System.Collections.Generic;
using System.IO;

using Prowl.Editor.Build;
using Prowl.Editor.Core;
using Prowl.Editor.Migration;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;


namespace Prowl.Editor;


/// <summary> Entry point for the Prowl Editor application. Parses command-line arguments and either runs a headless build or launches the editor UI. </summary>
public static class Program
{
    /// <summary>If set via --project arg, the editor opens this project directly (skips launcher).</summary>
    public static string? StartupProjectPath { get; private set; }

    /// <summary>If set via --buildmode arg, the editor runs a build directly and doesn't start any UI.</summary>
    public static bool BuildMode { get; private set; } = false;

    /// <summary>If set via --play arg, the editor runs the project's first build scene in play mode with no editor UI, and quits when play stops.</summary>
    public static bool PlayMode { get; private set; } = false;

    /// <summary>If set via --output arg, it builds the game into this path when built through the --build arg.</summary>
    public static string? BuildOutputPath { get; private set; } = null;

    public static string? Platform { get; private set; } = null;

    /// <summary>If set via --platform arg, it selects a predefined build profile to use when built through the --build arg.</summary>
    public static PlatformOverrides? Overrides { get; private set; } = null;

    /// <summary>Set by the --started-from-cli arg, which the prowl CLI passes when it starts the editor itself.</summary>
    public static bool StartedFromCli { get; private set; }

    /// <summary>How to back up the startup project when migrating it, set by the --migrate and --no-backup args. Null if it may not be migrated without asking.</summary>
    public static MigrationBackupMethod? Migrate => !s_migrate ? null : s_noBackup ? MigrationBackupMethod.None : MigrationBackupMethod.Minimal;

    /// <summary>Where to write the reason if the startup project can't be opened, set by the --startup-error-file arg, which the prowl CLI passes.</summary>
    public static string? StartupErrorFile { get; private set; }

    /// <summary>The project at <see cref="StartupProjectPath"/>, which may have failed to open. Null if no path was given.</summary>
    internal static StartupProject? StartupProject { get; private set; }

    /// <summary>Whether the editor closes if the startup project can't be used, as nobody may be there to use the launcher.</summary>
    internal static bool ExitsOnStartupError => BuildMode || PlayMode || StartedFromCli;

    private static bool s_xr;
    private static bool s_migrate;
    private static bool s_noBackup;

    /// <summary>Whether --xr loaded the project's assemblies before the graphics device opened.</summary>
    internal static bool LoadedEarly { get; private set; }

    private static void LogCommands(List<string> args)
    {
        foreach ((string[] aliases, Action<List<string>> a, int m, string desc) in s_commands)
        {
            if (desc.Length > 0 && (args.Count == 0 || Array.Exists(aliases, (x) => x.Equals(args[0]))))
                Console.WriteLine($"[{string.Join(", ", aliases)}]: {desc}");
        }

        Environment.Exit(0);
    }


    private static (string[] commandAliases, Action<List<string>> commandAction, int mandatoryArgs, string description)[] s_commands =
    [
        (["--help", "-help", "-h"], LogCommands, -1,
            "Displays help information for a specific command, or all commands if no command is specified"),

        (["--project", "-project", "-p"], (args) => StartupProjectPath = args[0], 1,
            "Opens the provided source project path directly (skips launcher)"),

        (["--create", "-create"], (args) => StartupProjectPath = CreateProject(args[0]), 1,
            "Creates a new project at the provided path if there is none there yet, then opens it"),

        (["--buildmode", "-build", "-b"],(args) => { BuildMode = true; StartupProjectPath = args[0]; }, 1,
            "Builds a project directly without opening the editor UI"),

        (["--play", "-play"], (args) => { PlayMode = true; StartupProjectPath = args[0]; }, 1,
            "Runs a project's first build scene in play mode without the editor UI, and quits when play stops"),

        (["--platform", "-platform", "-pL"], (args) =>
            {
                Platform = args[0];
                Overrides = new(args[1..]);
            }, -2,
            "Specifies a target platform to publish for with a default configuration"),

        (["--output", "-output", "-o"], (args) => BuildOutputPath = args[0], 1,
            "Specifies the build output path when the editor builds a project"),

        // Only intended for the Prowl CLI tool to use, so they have no description and --help leaves them out
        (["--started-from-cli"], (args) => StartedFromCli = true, 0, ""),
        (["--startup-error-file"], (args) => StartupErrorFile = args[0], 1, ""),

        (["--migrate"], (args) => s_migrate = true, 0,
            "Migrates the project passed to --project, --play or --buildmode without asking, if it was saved with an older version of Prowl. " +
            "Keeps the originals of the files that change in the Backups folder"),

        (["--no-backup"], (args) => s_noBackup = true, 0,
            "Keeps no backup when migrating the project. Needs --migrate"),

        (["--xr", "-xr"], (args) => s_xr = true, 0,
            "Makes the graphics device for a connected headset, so XR can start in play mode. Needs --project or --play"),
    ];


    private static string CreateProject(string path)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(Path.Combine(root, "Assets")))
            Project.Create(Path.GetDirectoryName(root)!, Path.GetFileName(root));
        return root;
    }

    internal static void ReadArguments(string[] args)
    {
        s_migrate = s_noBackup = false;
        Queue<string> argQueue = new(args);

        while (argQueue.TryDequeue(out string result))
        {
            (string[]? a, Action<List<string>>? action, int argsCount, string? d) =
                Array.Find(s_commands, (x) => Array.Exists(x.commandAliases, (x) => x.Equals(result)));

            if (action == null)
                throw new Exception($"Unknown argument '{result}'");

            List<string> cmdArgs = [];

            while (argQueue.TryPeek(out string next))
            {
                // Next argument is a command
                if (next.StartsWith('-'))
                    break;

                if (argsCount > -1 && cmdArgs.Count + 1 > argsCount)
                    throw new Exception($"Too many arguments specified for '{result}'");

                cmdArgs.Add(argQueue.Dequeue());
            }

            if (cmdArgs.Count < (argsCount < -1 ? 1 : argsCount))
                throw new Exception($"Not enough arguments specified for '{result}'");

            action.Invoke(cmdArgs);
        }

        if (s_noBackup && !s_migrate)
            throw new Exception("--no-backup needs --migrate");
    }


    /// <summary> Application entry point. Installs a crash reporter, parses arguments, then either starts a headless build (if --buildmode was passed) or launches the editor window. </summary>
    public static void Main(string[] args)
    {
        // First, so that anything failing after this point is written down rather than closing the
        // window with nothing to show for it.
        CrashReporter.Install();

        ReadArguments(args);

        Runtime.EngineModules.Register(typeof(Program).Assembly);

        // Before anything uses the project, and before the graphics device opens, which --xr needs the project for
        LogHistory.EnsureSubscribed();
        if (StartupProjectPath != null) StartupProject = StartupProject.Open(StartupProjectPath, Migrate);
        if (StartupProject is { Project: null } && ExitsOnStartupError)
        {
            StartupProject.ExitWithError();
            return;
        }

        if (BuildMode)
        {
            EditorRegistries.Initialize();

            Project project = StartupProject!.Project!;
            project.SetActive();

            // A fresh clone may have only the package manifest: fetch the packages before anything compiles.
            if (!Packages.EditorPackageHost.RestoreForBuild(project))
            {
                Runtime.Debug.LogError("[Packages] Some packages could not be restored, so the build was not started.");
                Environment.ExitCode = 1;
                return;
            }
            IDisposable hold;
            try { hold = Packages.PackageManager.Hold(project); }
            catch (Packages.PackageException ex)
            {
                Runtime.Debug.LogError($"[Packages] {ex.Message} The build was not started.");
                Environment.ExitCode = 1;
                return;
            }
            using IDisposable packageHold = hold;

            // Load user script assemblies before registry scanning. Their modules start too, as imports use their defaults.
            Runtime.EngineModules.Initialize();
            ScriptAssemblyManager.LoadAssemblies(project);

            // Request a full recompile of scripts so that any missing API or compiler error can be caught right away
            ScriptAssemblyManager.RequestRecompile();

            // Rescan so user editor types register, then load project settings, since some decide how assets import
            EditorRegistries.Reinitialize();

            // Initialize asset database for the already-opened project
            var db = new EditorAssetBackend(Project.Current!);
            db.Initialize();

            Build.ProjectBuilder.StartBuildAsync(false, BuildOutputPath ?? StartupProjectPath + "/../Builds", Platform, Overrides);
            return;
        }

        Runtime.Window.AppId = DesktopEntry.AppId;
        DesktopEntry.Install();

        if (s_xr) LoadEarly();

        var editor = new EditorApplication();
        editor.Run(EditorApplication.WindowTitle(), 1920, 1080);
    }

    // Packages configure the graphics device only if they load before it opens.
    private static void LoadEarly()
    {
        if (StartupProject == null)
        {
            Runtime.Debug.LogWarning("--xr needs the project's path too: --xr --project <path>.");
            return;
        }

        if (StartupProject.Project is not { } project) return;

        try
        {
            Runtime.Application.IsEditor = true;
            ScriptAssemblyManager.LoadAssemblies(project);
            LoadedEarly = true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Editor] Could not load the project for --xr: {ex.Message}");
        }
    }
}
