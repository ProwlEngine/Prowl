using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Editor.Build;
using Prowl.Editor.Core;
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

    private static bool s_xr;

    /// <summary>Whether --xr loaded the project's assemblies before the graphics device opened.</summary>
    internal static bool LoadedEarly { get; private set; }

    private static void LogCommands(List<string> args)
    {
        foreach ((string[] aliases, Action<List<string>> a, int m, string desc) in s_commands)
        {
            if (args.Count == 0 || Array.Exists(aliases, (x) => x.Equals(args[0])))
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

        (["--buildmode", "-build", "-b"], (args) => { BuildMode = true; StartupProjectPath = args[0]; }, 1,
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

        (["--started-from-cli"], (args) => StartedFromCli = true, 0,
            "Indicates the editor was started by the Prowl CLI tool, which the CLI's status reports back"),

        (["--xr", "-xr"], (args) => s_xr = true, 0,
            "Makes the graphics device for a connected headset, so XR can start in play mode. Needs --project or --play"),
    ];


    private static void ReadArguments(string[] args)
    {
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
    }


    /// <summary> Application entry point. Installs a crash reporter, parses arguments, then either starts a headless build (if --buildmode was passed) or launches the editor window. </summary>
    public static void Main(string[] args)
    {
        // First, so that anything failing after this point is written down rather than closing the
        // window with nothing to show for it.
        CrashReporter.Install();

        RegisterMiniAudioExResolver();

        ReadArguments(args);

        Runtime.EngineModules.Register(typeof(Program).Assembly);

        if (BuildMode)
        {
            EditorRegistries.Initialize();

            var project = Project.Open(StartupProjectPath);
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
        editor.Run("Prowl Editor", 1920, 1080);
    }

    // Packages configure the graphics device only if they load before it opens.
    private static void LoadEarly()
    {
        if (StartupProjectPath == null)
        {
            Runtime.Debug.LogWarning("--xr needs the project's path too: --xr --project <path>.");
            return;
        }

        try
        {
            var project = Project.Open(StartupProjectPath);
            if (project.NeedsMigration || project.IsFromNewerEngine) return;
            Runtime.Application.IsEditor = true;
            ScriptAssemblyManager.LoadAssemblies(project);
            LoadedEarly = true;
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"[Editor] Could not load the project for --xr: {ex.Message}");
        }
    }

    /// <summary>
    /// "miniaudioex" is manually vendored (not a real NuGet native-asset package), so a self-contained
    /// Editor publish never flattens it to the app root and needs explicit resolving. Registered here
    /// (Editor-only), not in Prowl.Runtime.dll: exported Player builds already register their own
    /// resolver for that assembly, and only one resolver per assembly is allowed.
    /// </summary>
    private static void RegisterMiniAudioExResolver()
    {
        NativeLibrary.SetDllImportResolver(typeof(Prowl.Runtime.Game).Assembly, (libraryName, _, _) =>
        {
            if (libraryName != "miniaudioex")
                return IntPtr.Zero;

            string? os = OperatingSystem.IsWindows() ? "win"
                       : OperatingSystem.IsMacOS() ? "osx"
                       : OperatingSystem.IsLinux() ? "linux"
                       : null;

            // ProcessArchitecture (not OSArchitecture): a 32-bit process on a 64-bit Windows OS must
            // load the x86 native lib, not x64 - Libraries/win-x86 exists precisely for that case.
            string? arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.X86 => "x86",
                Architecture.Arm64 => "arm64",
                Architecture.Arm => "arm",
                _ => null,
            };

            if (os == null || arch == null)
                return IntPtr.Zero;

            string fileName = OperatingSystem.IsWindows() ? "miniaudioex.dll"
                             : OperatingSystem.IsMacOS() ? "libminiaudioex.dylib"
                             : "libminiaudioex.so";

            string path = Path.Combine(AppContext.BaseDirectory, "runtimes", $"{os}-{arch}", "native", fileName);
            return File.Exists(path) ? NativeLibrary.Load(path) : IntPtr.Zero;
        });
    }
}
