// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Prowl.Cli;

public static class Program
{
    private const int ExitOk = 0;
    private const int ExitError = 1;
    private const int ExitCancelled = 130;

    private static readonly string[] s_verbs = ["status", "quit", "command", "eval", "eval_file"];

    /// <summary>The environment variable that overrides where the editor executable is.</summary>
    internal const string EditorPathVariable = "PROWL_EDITOR";

    // Opening a project compiles its scripts and imports its assets before the editor answers, so allow plenty of time.
    private static readonly TimeSpan s_launchTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan s_launchPollInterval = TimeSpan.FromMilliseconds(250);

    // How long quit waits for the editor process to end once it has agreed to close.
    private static readonly TimeSpan s_quitTimeout = TimeSpan.FromSeconds(30);

    // Command line help text, printed by the CLI when no verb is given or when help is requested.
    private const string Help = """
        prowl: drive a running Prowl editor from the terminal.

        Usage:
          prowl status                     Open project, scene and play state
          prowl command                    List the commands the editor exposes
          prowl command <name> [args]      Run a command
          prowl eval <code>                Run C# in the editor and print the result (use - to read stdin)
          prowl eval_file <path>           Run the C# in a file
          prowl quit [--save | --discard]  Close the editor, saving or discarding unsaved changes

        Command arguments are positional, --name value or --name=value. A bool flag needs no value.
        Everything after -- is positional. An argument that is just - is read from stdin.

        If no editor has the project open, every verb except status and quit starts the editor and waits for
        it to open. The editor executable is assumed to be in the same directory as the CLI; you can override
        this by setting the PROWL_EDITOR environment variable.

        If no project path is specified, the CLI searches upwards from the current directory until it finds a
        valid Prowl project directory.

        Options (anywhere before --):
          --project <path>   Project folder path
          --json             Print the raw JSON response
          --timeout <secs>   How long a command may run (default 120)
          --no-launch        Fail instead of starting the editor when it is not running
          --migrate          Migrate the project if it was saved with an older version of Prowl, which can't
                             open it afterwards. Without this, starting the editor on such a project fails.
                             The originals of the files that change are kept in the project's Backups folder
          --no-backup        Don't keep a backup when migrating. Needs --migrate

        Exit codes: 0 success, 1 error, 130 cancelled.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8;
        Console.OutputEncoding = Encoding.UTF8;
        Console.CancelKeyPress += (_, _) => Environment.Exit(ExitCancelled);

        try
        {
            return await RunAsync(args);
        }
        catch (CliUsageException ex)
        {
            Console.Error.WriteLine($"error: {ex.Message}");
            return ExitError;
        }
    }

    private static async Task<int> RunAsync(string[] args)
    {
        CliOptions options = ParseOptions(args);
        (string? projectPath, bool json, _, _, _, int timeout, List<string> rest) = options;

        if (rest.Count == 0 || rest[0] is "help" or "--help" or "-h")
        {
            Console.WriteLine(Help);
            return ExitOk;
        }

        string verb = rest[0];
        var verbArgs = rest.Skip(1).ToList();
        if (!s_verbs.Contains(verb))
            throw new CliUsageException($"Unknown verb '{verb}'. Run 'prowl help'.");

        CliRunRequest? request = null;
        switch (verb)
        {
            case "status":
            case "quit":
                request = new CliRunRequest { Command = verb, Argv = verbArgs };
                break;

            case "command" when verbArgs.Count > 0:
            {
                // A lone - stands for stdin, so long code or JSON can be piped in.
                var argv = verbArgs.Skip(1).ToList();
                int stdin = argv.IndexOf("-");
                if (stdin >= 0) argv[stdin] = await Console.In.ReadToEndAsync();
                request = new CliRunRequest { Command = verbArgs[0], Argv = argv };
                break;
            }

            case "eval":
                if (verbArgs.Count != 1) throw new CliUsageException("eval takes one argument, the code. Quote it, or pass - to read it from stdin.");
                string code = verbArgs[0] == "-" ? await Console.In.ReadToEndAsync() : verbArgs[0];
                request = new CliRunRequest { Command = "eval", Positional = [code] };
                break;

            case "eval_file":
                if (verbArgs.Count != 1) throw new CliUsageException("eval_file takes one argument, the file path.");
                if (!File.Exists(verbArgs[0])) throw new CliUsageException($"File not found: {verbArgs[0]}");
                request = new CliRunRequest { Command = "eval", Positional = [await File.ReadAllTextAsync(verbArgs[0])] };
                break;
        }

        // Starting a whole editor just to report its status, or to close it, would be odd, so those never launch one.
        bool quit = request?.Command.Equals("quit", StringComparison.OrdinalIgnoreCase) == true;
        bool launch = !options.NoLaunch && !quit && request?.Command.Equals("status", StringComparison.OrdinalIgnoreCase) != true;

        CliLockFile lockFile;
        if (quit)
        {
            // Quitting an editor that is not running has nothing to do, which scripts can rely on.
            CliLockFile? running = TryFindEditor(projectPath, null, out _);
            if (running == null)
            {
                Console.Error.WriteLine("No running Prowl editor to close.");
                return ExitOk;
            }
            lockFile = running;
        }
        else
        {
            lockFile = launch
                ? TryFindEditor(projectPath, null, out _) ?? await LaunchEditorAsync(options)
                : FindEditor(projectPath, null);
        }

        using HttpClient client = CreateClient(lockFile, timeout);
        if (request == null) return await ListAsync(client, json);

        request.TimeoutSeconds = timeout;
        int exit = await RunCommandAsync(client, request, json);
        return exit == ExitOk && quit ? await WaitForExitAsync(lockFile.ProcessId) : exit;
    }

    /// <summary>Waits for the editor process to end after it agreed to close, so the caller can rely on it being gone.</summary>
    private static async Task<int> WaitForExitAsync(int processId)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return ExitOk; }

        using (process)
        {
            using var timeout = new System.Threading.CancellationTokenSource(s_quitTimeout);
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine($"error: The editor agreed to close but was still running after {s_quitTimeout.TotalSeconds:0} seconds.");
                return ExitError;
            }
        }
        return ExitOk;
    }

    /// <summary>What the options before and after the verb ask for, with the verb and its own arguments in Rest.</summary>
    internal sealed record CliOptions(string? ProjectPath, bool Json, bool NoLaunch, bool Migrate, bool NoBackup, int Timeout, List<string> Rest);

    internal static CliOptions ParseOptions(string[] args)
    {
        string? projectPath = null;
        bool json = false;
        bool noLaunch = false;
        bool migrate = false;
        bool noBackup = false;
        int timeout = 120;
        var rest = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                rest.AddRange(args[i..]);
                break;
            }

            string name = arg, value = "";
            int equals = arg.IndexOf('=');
            bool inline = arg.StartsWith("--", StringComparison.Ordinal) && equals > 0;
            if (inline) (name, value) = (arg[..equals], arg[(equals + 1)..]);

            switch (name)
            {
                case "--project": projectPath = inline ? value : Next(args, ref i, name); break;
                case "--json": json = Switch(name, inline); break;
                case "--no-launch": noLaunch = Switch(name, inline); break;
                case "--migrate": migrate = Switch(name, inline); break;
                case "--no-backup": noBackup = Switch(name, inline); break;
                case "--timeout":
                    if (!int.TryParse(inline ? value : Next(args, ref i, name), out timeout) || timeout < 1 || timeout > CliRunRequest.MaxTimeoutSeconds)
                        throw new CliUsageException($"--timeout expects a whole number of seconds from 1 to {CliRunRequest.MaxTimeoutSeconds}.");
                    break;
                default: rest.Add(arg); break;
            }
        }

        if (noBackup && !migrate) throw new CliUsageException("--no-backup needs --migrate.");
        return new CliOptions(projectPath, json, noLaunch, migrate, noBackup, timeout, rest);
    }

    /// <summary>The arguments that start the editor on a project.</summary>
    internal static List<string> EditorArguments(string root, string errorFile, CliOptions options)
    {
        // --started-from-cli is so agents know to close the editor when done
        List<string> arguments = ["--project", root, "--started-from-cli", "--startup-error-file", errorFile];
        if (options.Migrate) arguments.Add("--migrate");
        if (options.NoBackup) arguments.Add("--no-backup");
        return arguments;
    }

    // Refuses values, so that --migrate=false doesn't migrate.
    private static bool Switch(string option, bool hasValue)
        => hasValue ? throw new CliUsageException($"{option} doesn't take a value.") : true;

    private static string Next(string[] args, ref int i, string option)
    {
        if (i + 1 >= args.Length) throw new CliUsageException($"{option} needs a value.");
        return args[++i];
    }

    /// <summary>Makes an HTTP client that talks to the editor the lock file describes.</summary>
    private static HttpClient CreateClient(CliLockFile lockFile, int timeout)
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{lockFile.Port}"),
            Timeout = TimeSpan.FromSeconds(timeout + 30),
        };
        client.DefaultRequestHeaders.Add(CliProtocol.TokenHeader, lockFile.Token);
        return client;
    }

    /// <summary>Finds the running editor for the project, or throws a <see cref="CliUsageException"/> saying why there is none.</summary>
    internal static CliLockFile FindEditor(string? projectPath, string? startDirectory)
    {
        CliLockFile? lockFile = TryFindEditor(projectPath, startDirectory, out string? stale);
        if (lockFile != null) return lockFile;

        if (stale != null)
            throw new CliUsageException($"The editor that wrote {stale} is no longer running. Open the project in the Prowl editor.");
        if (projectPath != null)
            throw new CliUsageException($"No running Prowl editor for {Path.GetFullPath(projectPath)}. Open the project in the Prowl editor.");
        throw new CliUsageException("No running Prowl editor found from this folder or its parents. Open the project in the Prowl editor, or pass --project <path>.");
    }

    /// <summary>Finds the lock file of a live editor in the project folder, or the nearest parent with one; null if there is none.</summary>
    private static CliLockFile? TryFindEditor(string? projectPath, string? startDirectory, out string? stale)
    {
        stale = null;
        IEnumerable<DirectoryInfo> candidates = projectPath != null
            ? [new DirectoryInfo(Path.GetFullPath(projectPath))]
            : Ancestors(new DirectoryInfo(Path.GetFullPath(startDirectory ?? Directory.GetCurrentDirectory())));

        foreach (DirectoryInfo dir in candidates)
        {
            string path = Path.Combine(dir.FullName, "Library", CliProtocol.LockFileName);
            if (!File.Exists(path)) continue;

            CliLockFile? lockFile;
            try { lockFile = JsonSerializer.Deserialize<CliLockFile>(File.ReadAllText(path), CliProtocol.Json); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { lockFile = null; }

            if (lockFile != null && IsLockWriterAlive(lockFile.ProcessId, File.GetLastWriteTimeUtc(path)))
                return lockFile;
            stale ??= path;
        }
        return null;
    }

    /// <summary>Starts the editor on the project and waits until it is ready to take commands.</summary>
    private static async Task<CliLockFile> LaunchEditorAsync(CliOptions options)
    {
        string root = FindProjectRoot(options.ProjectPath, null);
        string editor = FindEditorExecutable(Environment.GetEnvironmentVariable(EditorPathVariable), AppContext.BaseDirectory);

        Console.Error.WriteLine($"Starting the Prowl editor for {root}...");
        var startInfo = new ProcessStartInfo(editor)
        {
            // Shell execute detaches the editor from this console, so it outlives the CLI and ignores its Ctrl+C.
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(editor)!,
        };
        // The editor is detached, so its output can't be read. Each launch has its own file, as several may run at once.
        string errorFile = Path.Combine(Path.GetTempPath(), $"prowl-startup-error-{Guid.NewGuid():N}.txt");
        foreach (string argument in EditorArguments(root, errorFile, options)) startInfo.ArgumentList.Add(argument);

        Process? process;
        try { process = Process.Start(startInfo); }
        catch (Win32Exception ex) { throw new CliUsageException($"Could not start the editor at {editor}: {ex.Message}"); }

        using (process)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < s_launchTimeout)
            {
                CliLockFile? lockFile = TryFindEditor(root, null, out _);
                if (lockFile != null) return lockFile;

                if (process is { HasExited: true })
                    throw new CliUsageException(ExplainExit(process.ExitCode, root, errorFile));
                await Task.Delay(s_launchPollInterval);
            }
        }
        throw new CliUsageException($"The editor did not open {root} within {s_launchTimeout.TotalMinutes:0} minutes. It may still be loading; try again shortly.");
    }

    /// <summary>Says why an editor closed before it opened its project.</summary>
    internal static string ExplainExit(int exitCode, string root, string errorFile)
    {
        string? reason = TakeStartupError(errorFile);
        if (reason == null) return $"The editor exited with code {exitCode} before it opened {root}."; // Such as a crash, whatever the code

        // The editor's own reason says to open the project in the editor, which is no help here
        return exitCode == CliProtocol.NeedsMigrationExitCode
            ? $"{root} was saved with an older version of Prowl and needs migrating. Older versions can't open it afterwards. Pass --migrate to migrate and open it, keeping the originals of the files that change in its Backups folder, or --migrate --no-backup to keep no backup."
            : reason;
    }

    /// <summary>Reads and deletes the file an editor wrote the reason to when it couldn't open its project, or returns <c>null</c> if it wrote none.</summary>
    private static string? TakeStartupError(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string reason = File.ReadAllText(path).Trim();
            File.Delete(path);
            return reason.Length > 0 ? reason : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Finds the root folder of the project to open: the given path, or else the nearest folder at or above the start
    /// directory that holds a .prowl file.
    /// </summary>
    /// <param name="projectPath">The project folder the user named, or <c>null</c> to search.</param>
    /// <param name="startDirectory">Where to start searching, or <c>null</c> for the current directory.</param>
    /// <returns>The full path of the project's root folder.</returns>
    /// <exception cref="CliUsageException">No project was found.</exception>
    internal static string FindProjectRoot(string? projectPath, string? startDirectory)
    {
        if (projectPath != null)
        {
            string full = Path.GetFullPath(projectPath);
            if (!Directory.Exists(Path.Combine(full, "Assets")))
                throw new CliUsageException($"{full} is not a Prowl project: it has no Assets folder.");
            return full;
        }

        // A .prowl file is required here, not just an Assets folder, so a Unity project is never mistaken for one.
        foreach (DirectoryInfo dir in Ancestors(new DirectoryInfo(Path.GetFullPath(startDirectory ?? Directory.GetCurrentDirectory()))))
        {
            if (dir.EnumerateFiles("*.prowl").Any())
                return dir.FullName;
        }
        throw new CliUsageException("No Prowl project found in this folder or its parents. Pass --project <path>.");
    }

    /// <summary>
    /// Finds the editor executable: the path in <see cref="EditorPathVariable"/> if set, else the one in the CLI's own folder,
    /// where editor builds put it.
    /// </summary>
    /// <param name="overridePath">The value of <see cref="EditorPathVariable"/>, or <c>null</c> if it is not set.</param>
    /// <param name="cliDirectory">The folder the CLI runs from.</param>
    /// <returns>The full path of the editor executable.</returns>
    /// <exception cref="CliUsageException">The editor executable could not be found.</exception>
    internal static string FindEditorExecutable(string? overridePath, string cliDirectory)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            string full = Path.GetFullPath(overridePath);
            if (!File.Exists(full))
                throw new CliUsageException($"{EditorPathVariable} is set to {full}, which does not exist.");
            return full;
        }

        string beside = Path.Combine(cliDirectory, OperatingSystem.IsWindows() ? "Prowl.Editor.exe" : "Prowl.Editor");
        if (File.Exists(beside)) return Path.GetFullPath(beside);

        throw new CliUsageException(
            $"No running Prowl editor, and no Prowl.Editor next to this CLI in {cliDirectory} to start one. " +
            $"Open the project in the Prowl editor, or set {EditorPathVariable} to the editor's path.");
    }

    private static IEnumerable<DirectoryInfo> Ancestors(DirectoryInfo? dir)
    {
        for (; dir != null; dir = dir.Parent)
        {
            yield return dir;
            if (Path.Exists(Path.Combine(dir.FullName, ".git"))) yield break;
        }
    }

    // A process started after the lock file was written cannot have written it, which catches a reused process id.
    private static bool IsLockWriterAlive(int pid, DateTime writtenUtc)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited) return false;
            try { return process.StartTime.ToUniversalTime() <= writtenUtc.AddSeconds(5); }
            catch (Win32Exception) { return true; }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    private static async Task<int> ListAsync(HttpClient client, bool json)
    {
        HttpResponseMessage response = await SendAsync(() => client.GetAsync(CliProtocol.CommandsPath));
        string body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return PrintFailure(body, json);

        if (json)
        {
            Console.WriteLine(body);
            return ExitOk;
        }

        List<CliCommandInfo>? commands = TryDeserialize<List<CliCommandInfo>>(body);
        if (commands == null) return PrintFailure(body, json);

        int width = commands.Count == 0 ? 0 : commands.Max(c => c.Name.Length);
        foreach (CliCommandInfo command in commands)
        {
            Console.WriteLine($"{command.Name.PadRight(width)}  {command.Description}");
            foreach (CliArgInfo arg in command.Args)
            {
                string label = arg.Required ? $"<{arg.Name}>" : $"[--{arg.Name}]";
                string extra = arg.Required ? arg.Type : $"{arg.Type}, default {arg.Default ?? "null"}";
                string description = arg.Description.Length > 0 ? $"{arg.Description} " : "";
                Console.WriteLine($"{"".PadRight(width)}    {label}  {description}({extra})");
            }
        }
        return ExitOk;
    }

    private static async Task<int> RunCommandAsync(HttpClient client, CliRunRequest request, bool json)
    {
        var content = new StringContent(JsonSerializer.Serialize(request, CliProtocol.Json), Encoding.UTF8, "application/json");
        HttpResponseMessage response = await SendAsync(() => client.PostAsync(CliProtocol.RunPath, content));
        string body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) return PrintFailure(body, json);

        CliRunResponse? result = TryDeserialize<CliRunResponse>(body);
        if (result == null) return PrintFailure(body, json);

        if (json)
        {
            Console.WriteLine(body);
            return result.Ok ? ExitOk : ExitError;
        }

        foreach (CliLogLine log in result.Logs)
            Console.Error.WriteLine($"[{log.Severity}] {log.Message}");

        if (!result.Ok)
        {
            Console.Error.WriteLine($"error: {result.Error}");
            return ExitError;
        }

        if (result.Result != null)
        {
            bool isString = result.Result.GetValueKind() == JsonValueKind.String;
            Console.WriteLine(isString ? result.Result.GetValue<string>() : result.Result.ToJsonString(CliProtocol.Indented));
        }
        return ExitOk;
    }

    private static async Task<HttpResponseMessage> SendAsync(Func<Task<HttpResponseMessage>> send)
    {
        try { return await send(); }
        catch (HttpRequestException ex) { throw new CliUsageException($"Could not reach the editor: {ex.Message}"); }
        catch (TaskCanceledException) { throw new CliUsageException("The editor did not answer in time."); }
    }

    private static T? TryDeserialize<T>(string body) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(body, CliProtocol.Json); }
        catch (JsonException) { return null; }
    }

    private static int PrintFailure(string body, bool json)
    {
        if (json)
        {
            Console.WriteLine(body);
            return ExitError;
        }

        string? message = TryDeserialize<CliRunResponse>(body)?.Error;
        Console.Error.WriteLine($"error: {message ?? body}");
        return ExitError;
    }
}

internal sealed class CliUsageException(string message) : Exception(message);
