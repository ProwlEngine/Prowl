// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Cli;
using Prowl.Editor.Core;
using Prowl.Editor.Core.Tasks;
using Prowl.Editor.GUI.SceneView;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;
using Prowl.Editor.Theming;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.Tasks;
using Prowl.Vector;

using Xunit;

// These tests treat the test thread as the engine's main thread, so they block on workers rather than await,
// which could resume on another thread.
#pragma warning disable xUnit1031

namespace Prowl.Editor.Test;

public class CliTests : EditorTestHarness
{
    public enum Speed { Fast, Slow }

    [CliCommand("test_add", "Adds two numbers")]
    public static int Add(int a, [CliArg("b", "Second number")] int bee = 10) => a + bee;

    [CliCommand("test_speed")]
    public static string SpeedOf(Speed speed, bool loud = false) => loud ? speed.ToString().ToUpperInvariant() : speed.ToString();

    [CliCommand("test_throw")]
    internal static void Throw() => throw new InvalidOperationException("boom");

    [CliCommand("test_echo")]
    public static string Echo(string text) => text;

    public CliTests()
    {
        EditorSettings.Instance = new EditorSettings();
        CliCommands.Clear();
        foreach (Type? type in new[] { typeof(CliCommands), typeof(CliEditorCommands), typeof(CliTests) })
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                CliCommands.Scan(method);
    }

    public override void Dispose()
    {
        CliServer.Stop();
        CliCommands.Clear();
        EditorSettings.Instance = null!;
        base.Dispose();
    }

    private static CliRunResponse Run(string command, Dictionary<string, string>? named = null, params string[] positional)
        => CliServer.Execute(new CliRunRequest { Command = command, Args = named ?? [], Positional = [.. positional] });

    private static CliRunResponse Eval(string code) => Run("eval", null, code);

    private static CliRunResponse Argv(string command, params string[] argv)
        => CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });

    [Fact]
    public void ArgvBindsUsingParameterTypes()
    {
        Assert.Equal("SLOW", Argv("test_speed", "--loud", "slow").Result!.GetValue<string>());
        Assert.Equal("Fast", Argv("test_speed", "fast", "--loud", "false").Result!.GetValue<string>());
        Assert.Equal(7, Argv("test_add", "--b=4", "3").Result!.GetValue<long>());
        Assert.Equal("--x", Argv("test_echo", "--", "--x").Result!.GetValue<string>());
        Assert.Contains("needs a value", Argv("test_add", "1", "--b").Error);
        Assert.Contains("more than once", Argv("test_add", "--a", "1", "--A", "2").Error);
        Assert.Contains("more than once", CliServer.Execute(new CliRunRequest { Command = "test_add", Args = new() { ["a"] = "1" }, Argv = ["--a", "2"] }).Error);
    }

    [Fact]
    public void UndefinedEnumValuesAreRejected()
    {
        Assert.Contains("expects Fast|Slow", Run("test_speed", null, "5").Error);
    }

    [Fact]
    public void EvalCanBeTurnedOffInPreferences()
    {
        EditorSettings.Instance.AllowCliEval = false;
        Assert.Contains("turned off", Eval("1").Error);
    }

    [Fact]
    public void ACommandMakesTheCliActive()
    {
        Eval("1");
        Assert.True(CliServer.IsActive);
    }

    [Fact]
    public void EvalTellsExpressionsFromStatementsBySyntax()
    {
        Assert.Equal(3, Eval("\"a;b\".Length").Result!.GetValue<long>());
        Assert.Equal(6, Eval("new[] { 1, 2, 3 }.Select(x => { return x; }).Sum()").Result!.GetValue<long>());
        Assert.Equal(3, Eval("1 + 2;").Result!.GetValue<long>());
        Assert.Equal("ab", Eval("new System.Text.StringBuilder(\"a\").Append('b')").Result!.GetValue<string>());
        Assert.Equal(4, Eval("await Task.FromResult(4)").Result!.GetValue<long>());
    }

    [Fact]
    public void LargeAndUnusualResultsSerialize()
    {
        Assert.Equal(ulong.MaxValue, Eval("ulong.MaxValue").Result!.GetValue<ulong>());

        JsonArray items = Eval("Enumerable.Range(0, 5000)").Result!.AsArray();
        Assert.Equal(CliCommands.MaxResultItems + 1, items.Count);
        Assert.Contains("truncated", items[^1]!.GetValue<string>());

        CliRunResponse lone = Eval("\"a\\uD800b\"");
        Assert.True(lone.Ok, lone.Error);
        Assert.Equal("a�b", lone.Result!.GetValue<string>());
    }

    [Fact]
    public void ConcurrentCommandsOnlyCaptureTheirOwnLogs()
    {
        static string Code(string tag) => $"for (int i = 0; i < 5; i++) {{ Debug.Log(\"{tag}\" + i); await Task.Delay(10); }} return 1;";
        Task<CliRunResponse> a = Task.Run(() => Eval(Code("A")));
        Task<CliRunResponse> b = Task.Run(() => Eval(Code("B")));

        foreach ((Task<CliRunResponse>? task, string? tag) in new[] { (a, "A"), (b, "B") })
        {
            CliRunResponse response = task.Result;
            Assert.True(response.Ok, response.Error);
            Assert.Equal(5, response.Logs.Count);
            Assert.All(response.Logs, l => Assert.StartsWith(tag, l.Message));
        }
    }

    [Fact]
    public void EvalAwaitingAcrossSessionRestartsStillFinishes()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        MainThreadContext.Install();
        try
        {
            Task<CliRunResponse> run = Task.Run(() => CliServer.Execute(new CliRunRequest { Command = "eval", Positional = ["await Task.Delay(50); await Task.Yield(); return 7;"], TimeoutSeconds = 30 }));

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!run.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(40))
            {
                MainThreadContext.Current!.Pump();
                CliServer.PumpContinuations();
                MainThreadContext.Restart();
                Thread.Sleep(5);
            }

            Assert.True(run.IsCompleted);
            Assert.True(run.Result.Ok, run.Result.Error);
            Assert.Equal(7, run.Result.Result!.GetValue<long>());
        }
        finally
        {
            MainThreadContext.Uninstall();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    // The accept loop runs until the server stops, so whatever it copied from the thread that started the server,
    // the active scene included, would stay alive that long.
    [Fact]
    public void TheAcceptLoopDoesNotKeepTheAsyncLocalsOfTheThreadThatStartedTheServer()
    {
        AsyncLocal<object?> local = new();
        WeakReference held = HoldInAsyncLocal(local);
        CliServer.Start(Project.RootPath, Project.LibraryPath);
        local.Value = null;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        while (held.IsAlive && clock.Elapsed < TimeSpan.FromSeconds(2));
        Assert.False(held.IsAlive, "the accept loop kept an object its starter held in an AsyncLocal");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference HoldInAsyncLocal(AsyncLocal<object?> local)
    {
        object value = new byte[1 << 20];
        local.Value = value;
        return new WeakReference(value);
    }

    [Fact]
    public async Task UnauthenticatedRequestsAreRefusedBeforeTheBodyIsRead()
    {
        CliServer.Start(Project.RootPath, Project.LibraryPath);

        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, CliServer.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = tcp.GetStream();
        byte[] head = System.Text.Encoding.ASCII.GetBytes($"POST /run HTTP/1.1\r\nHost: 127.0.0.1:{CliServer.Port}\r\nContent-Length: 10000000\r\n\r\n");
        await stream.WriteAsync(head, TestContext.Current.CancellationToken);

        using var reader = new StreamReader(stream);
        string? line = await reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.StartsWith("HTTP/1.1 401", line);
    }

    [Fact]
    public async Task RequestsForAnotherHostAreRefused()
    {
        CliServer.Start(Project.RootPath, Project.LibraryPath);
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{CliServer.Port}") };
        client.DefaultRequestHeaders.Add(CliProtocol.TokenHeader, CliServer.Token);
        client.DefaultRequestHeaders.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(CliProtocol.CommandsPath, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public void ArgumentsBindPositionallyByNameAndFromDefaults()
    {
        Assert.Equal(11, Run("test_add", null, "1").Result!.GetValue<long>());
        Assert.Equal(3, Run("test_add", null, "1", "2").Result!.GetValue<long>());
        Assert.Equal(7, Run("test_add", new() { ["b"] = "4", ["A"] = "3" }).Result!.GetValue<long>());
    }

    [Fact]
    public void EnumsIgnoreCaseAndAValuelessFlagIsTrue()
    {
        Assert.Equal("SLOW", Run("test_speed", new() { ["loud"] = "" }, "slow").Result!.GetValue<string>());
    }

    [Fact]
    public void BadArgumentsFailWithAPlainMessage()
    {
        Assert.Contains("needs argument 'a'", Run("test_add").Error);
        Assert.Contains("no argument 'c'", Run("test_add", new() { ["c"] = "1" }, "1").Error);
        Assert.Contains("expects int", Run("test_add", null, "one").Error);
        Assert.Contains("more argument", Run("test_add", null, "1", "2", "3").Error);
        Assert.Contains("Unknown command", Run("nope").Error);
    }

    [Fact]
    public void AThrowingCommandReportsTheException()
    {
        CliRunResponse response = Run("test_throw");
        Assert.False(response.Ok);
        Assert.Contains("boom", response.Error);
        Assert.Contains(nameof(Throw), response.Error);
    }

    [Fact]
    public void EvalRunsStatementsUsingsAndAwait()
    {
        Assert.Equal(6, Eval("var x = new List<int> { 1, 2, 3 }; return x.Sum();").Result!.GetValue<long>());
        Assert.Equal("ab", Eval("using System.Text;\nreturn new StringBuilder(\"a\").Append('b').ToString();").Result!.GetValue<string>());
        Assert.Equal(5, Eval("await Task.Yield(); return 5;").Result!.GetValue<long>());
    }

    [Fact]
    public void EvalOfAVoidCallReturnsNothingAndCapturesItsLog()
    {
        CliRunResponse response = Eval("Debug.Log(\"from eval\")");
        Assert.True(response.Ok, response.Error);
        Assert.Null(response.Result);
        Assert.Contains(response.Logs, l => l.Message == "from eval" && l.Severity == "Normal");
    }

    [Fact]
    public void EvalCompileErrorsPointAtTheSnippetLine()
    {
        CliRunResponse response = Eval("var a = 1;\nreturn missingThing;");
        Assert.False(response.Ok);
        Assert.Contains("(2,", response.Error);
        Assert.Contains("CS0103", response.Error);
    }

    [Fact]
    public void ResultsKeepTheShapeOfAnonymousObjectsAndCollections()
    {
        JsonNode result = Eval("new { name = \"a\", items = new[] { 1, 2 }, map = new Dictionary<string, float> { [\"k\"] = 0.5f } }").Result!;
        Assert.Equal("a", result["name"]!.GetValue<string>());
        Assert.Equal(2, result["items"]![1]!.GetValue<long>());
        Assert.Equal(0.5f, result["map"]!["k"]!.GetValue<float>());
    }

    [Fact]
    public async Task ServerNeedsTheLockFileTokenAndRunsCommands()
    {
        CliServer.Start(Project.RootPath, Project.LibraryPath);
        string lockPath = Path.Combine(Project.LibraryPath, CliProtocol.LockFileName);
        CliLockFile lockFile = JsonSerializer.Deserialize<CliLockFile>(File.ReadAllText(lockPath), CliProtocol.Json)!;
        Assert.Equal(CliServer.Port, lockFile.Port);
        Assert.Equal(Environment.ProcessId, lockFile.ProcessId);

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{lockFile.Port}") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(CliProtocol.CommandsPath, TestContext.Current.CancellationToken)).StatusCode);

        client.DefaultRequestHeaders.Add(CliProtocol.TokenHeader, lockFile.Token);
        List<CliCommandInfo>? commands = await client.GetFromJsonAsync<List<CliCommandInfo>>(CliProtocol.CommandsPath, CliProtocol.Json, cancellationToken: TestContext.Current.CancellationToken);
        CliCommandInfo add = commands!.Single(c => c.Name == "test_add");
        Assert.Equal(["a", "b"], add.Args.Select(a => a.Name));
        Assert.False(add.Args[1].Required);

        HttpResponseMessage chunked = await client.PostAsJsonAsync(CliProtocol.RunPath, new CliRunRequest { Command = "status" }, CliProtocol.Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.LengthRequired, chunked.StatusCode);

        string json = JsonSerializer.Serialize(new CliRunRequest { Command = "eval", Positional = ["40 + 2"] }, CliProtocol.Json);
        HttpResponseMessage post = await client.PostAsync(CliProtocol.RunPath, new StringContent(json, System.Text.Encoding.UTF8, "application/json"), TestContext.Current.CancellationToken);
        CliRunResponse? response = await post.Content.ReadFromJsonAsync<CliRunResponse>(CliProtocol.Json, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response!.Ok, response.Error);
        Assert.Equal(42, response.Result!.GetValue<long>());

        CliServer.Stop();
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public async Task ServerStartedOnTheMainThreadKeepsAnsweringAfterTheSessionRestarts()
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        MainThreadContext.Install();
        try
        {
            CliServer.Start(Project.RootPath, Project.LibraryPath);
            MainThreadContext.Restart();
            SynchronizationContext.SetSynchronizationContext(previous);

            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{CliServer.Port}"), Timeout = TimeSpan.FromSeconds(5) };
            for (int i = 0; i < 3; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(CliProtocol.CommandsPath, TestContext.Current.CancellationToken)).StatusCode);
        }
        finally
        {
            CliServer.Stop();
            MainThreadContext.Uninstall();
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public void FindEditorStopsAtGitBoundary()
    {
        // Parent checkout has a live lock file; a worktree inside it has a .git file and no lock file.
        string parent = Path.Combine(Project.RootPath, "ParentCheckout");
        string worktree = Path.Combine(parent, ".claude", "worktrees", "feature");
        string nested = Path.Combine(worktree, "Assets", "Scripts");
        Directory.CreateDirectory(Path.Combine(parent, "Library"));
        Directory.CreateDirectory(nested);

        CliLockFile parentLock = new() { Port = 12345, Token = "parent", ProcessId = Environment.ProcessId, ProjectPath = parent };
        File.WriteAllText(Path.Combine(parent, "Library", CliProtocol.LockFileName), JsonSerializer.Serialize(parentLock, CliProtocol.Json));
        File.WriteAllText(Path.Combine(worktree, ".git"), "gitdir: ../../.git/worktrees/feature\n");

        // Must not walk past the worktree's .git file into the parent checkout.
        CliUsageException ex = Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindEditor(null, nested));
        Assert.Contains("No running Prowl editor found", ex.Message);

        // Once the worktree has its own lock file, walking up from a subfolder finds it.
        Directory.CreateDirectory(Path.Combine(worktree, "Library"));
        CliLockFile worktreeLock = new() { Port = 23456, Token = "worktree", ProcessId = Environment.ProcessId, ProjectPath = worktree };
        File.WriteAllText(Path.Combine(worktree, "Library", CliProtocol.LockFileName), JsonSerializer.Serialize(worktreeLock, CliProtocol.Json));
        Assert.Equal("worktree", Prowl.Cli.Program.FindEditor(null, nested).Token);

        // A .git directory is also a boundary.
        string repo = Path.Combine(parent, "SubRepo");
        string repoChild = Path.Combine(repo, "Sub");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        Directory.CreateDirectory(repoChild);
        Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindEditor(null, repoChild));
    }

    [Theory]
    [InlineData("command tree", new string[0])]
    [InlineData("--migrate command tree", new[] { "--migrate" })]
    [InlineData("command tree --migrate --no-backup", new[] { "--migrate", "--no-backup" })]
    public void TheEditorIsOnlyToldToMigrateWhenAsked(string commandLine, string[] expected)
    {
        Prowl.Cli.Program.CliOptions options = Prowl.Cli.Program.ParseOptions(commandLine.Split(' '));
        Assert.Equal(["command", "tree"], options.Rest);
        Assert.Equal(["--project", "root", "--started-from-cli", "--startup-error-file", "error.txt", .. expected],
            Prowl.Cli.Program.EditorArguments("root", "error.txt", options));
    }

    [Fact]
    public void NoBackupNeedsMigrate()
        => Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.ParseOptions(["--no-backup", "command", "tree"]));

    [Theory]
    [InlineData("--migrate=false")]
    [InlineData("--no-launch=true")]
    public void SwitchesRefuseValues(string option)
        => Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.ParseOptions([option, "command", "tree"]));

    [Fact]
    public void AnEditorThatExitsIsOnlySaidToNeedMigratingWhenItSaysSo()
    {
        string errorFile = Path.Combine(Project.RootPath, "startup-error.txt");
        Assert.DoesNotContain("--migrate", Prowl.Cli.Program.ExplainExit(CliProtocol.NeedsMigrationExitCode, "root", errorFile));

        File.WriteAllText(errorFile, "needs migrating");
        Assert.Contains("--migrate", Prowl.Cli.Program.ExplainExit(CliProtocol.NeedsMigrationExitCode, "root", errorFile));
        Assert.False(File.Exists(errorFile));

        File.WriteAllText(errorFile, "a broken scene");
        Assert.Equal("a broken scene", Prowl.Cli.Program.ExplainExit(1, "root", errorFile));
    }

    [Fact]
    public void FindProjectRootNeedsProwlFileWhenSearching()
    {
        string root = Path.Combine(Project.RootPath, "LaunchSearch");
        string nested = Path.Combine(root, "Assets", "Scripts");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(root, ".git"), "gitdir: elsewhere\n");

        // An Assets folder alone (as in a Unity project) is not enough when searching.
        Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindProjectRoot(null, nested));

        File.WriteAllText(Path.Combine(root, "LaunchSearch.prowl"), "");
        Assert.Equal(Path.GetFullPath(root), Prowl.Cli.Program.FindProjectRoot(null, nested));
    }

    [Fact]
    public void FindProjectRootAcceptsNamedFolderWithAssets()
    {
        string root = Path.Combine(Project.RootPath, "LaunchNamed");
        Directory.CreateDirectory(root);
        Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindProjectRoot(root, null));

        // A named folder needs only an Assets folder; the editor writes the .prowl file when it opens it.
        Directory.CreateDirectory(Path.Combine(root, "Assets"));
        Assert.Equal(Path.GetFullPath(root), Prowl.Cli.Program.FindProjectRoot(root, null));

        // --project takes a folder, not the .prowl file inside it.
        string prowlFile = Path.Combine(root, "LaunchNamed.prowl");
        File.WriteAllText(prowlFile, "");
        Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindProjectRoot(prowlFile, null));
    }

    [Fact]
    public void FindEditorExecutablePrefersOverrideThenCliFolder()
    {
        string cliDir = Path.Combine(Project.RootPath, "LaunchCli");
        Directory.CreateDirectory(cliDir);
        string editorName = OperatingSystem.IsWindows() ? "Prowl.Editor.exe" : "Prowl.Editor";

        CliUsageException missing = Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindEditorExecutable(null, cliDir));
        Assert.Contains(Prowl.Cli.Program.EditorPathVariable, missing.Message);

        string beside = Path.Combine(cliDir, editorName);
        File.WriteAllText(beside, "");
        Assert.Equal(Path.GetFullPath(beside), Prowl.Cli.Program.FindEditorExecutable(null, cliDir));
        Assert.Equal(Path.GetFullPath(beside), Prowl.Cli.Program.FindEditorExecutable("  ", cliDir));

        string custom = Path.Combine(Project.RootPath, "LaunchCustom", "MyEditor.exe");
        Assert.Throws<CliUsageException>(() => Prowl.Cli.Program.FindEditorExecutable(custom, cliDir));
        Directory.CreateDirectory(Path.GetDirectoryName(custom)!);
        File.WriteAllText(custom, "");
        Assert.Equal(Path.GetFullPath(custom), Prowl.Cli.Program.FindEditorExecutable(custom, cliDir));
    }
}

public sealed class CliProbe : Component
{
    public int Count;
    public float Speed = 1;
    public string Label = "";
    public Float3 Offset;
    public List<int> Numbers = [1, 2, 3];
    public GameObject? Target;
    public CliProbeSettings Settings = new();
    public List<GameObject?> Targets = [];
    public CliProbeMode Mode;
    public List<CliProbeSettings> Shapes = [];

    [System.NonSerialized] public int Validated;
    public override void OnValidate() => Validated++;
}

public sealed class CliProbeExtra : Component
{
    public int Level;
}

public class CliProbeSettings
{
    public float Radius = 0.5f;
}

public sealed class CliProbeBox : CliProbeSettings
{
    public float Depth;
}

public enum CliProbeMode { Slow, Fast }

/// <summary> The built in editor commands, run through the same path the CLI uses, against a live scene. </summary>
public class CliEditorCommandTests : EditorTestHarness
{
    private readonly Scene _scene;

    public CliEditorCommandTests()
    {
        EditorSettings.Instance = new EditorSettings();
        CliCommands.Clear();
        foreach (Type? type in new[] { typeof(CliCommands), typeof(CliEditorCommands) })
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                CliCommands.Scan(method);

        Undo.Clear();
        _scene = new Scene(SceneMode.Edit);
        BindEditWorld(_scene);
    }

    public override void Dispose()
    {
        Application.IsPlaying = false;
        CliCommands.Clear();
        EditorSettings.Instance = null!;
        base.Dispose();
    }

    private static JsonNode? Ok(string command, params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });
        Assert.True(response.Ok, $"{command} failed: {response.Error}");
        return response.Result == null ? null : JsonNode.Parse(response.Result.ToJsonString());
    }

    private static string Fails(string command, params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });
        Assert.False(response.Ok, $"{command} should have failed");
        return response.Error!;
    }

    [Fact]
    public void GoCreatesUnderAParentAtALocalPositionAndUndoRemovesIt()
    {
        Ok("go", "create", "--name", "Root");
        JsonNode child = Ok("go", "create", "--name", "Gun", "--parent", "/Root", "--position", "[1, 2, 3]", "--components", "CliProbe")!;

        Assert.Equal("/Root/Gun", child["path"]!.GetValue<string>());
        GameObject gun = _scene.Objects.Single(g => g.Name == "Gun");
        Assert.Equal(new Float3(1, 2, 3), gun.Transform.LocalPosition);
        Assert.NotNull(gun.GetComponent<CliProbe>());

        Ok("undo");
        Assert.DoesNotContain(_scene.Objects, g => g.Name == "Gun");
        Ok("undo", "--redo");
        Assert.NotNull(_scene.Objects.Single(g => g.Name == "Gun").GetComponent<CliProbe>());
    }

    [Fact]
    public void RefsResolvePathsIndexedSiblingsComponentsAndIds()
    {
        Ok("go", "create", "--name", "A");
        Ok("go", "create", "--name", "A");
        JsonNode probe = Ok("go", "create", "--name", "P", "--parent", "/A[1]", "--components", "CliProbe")!;

        Assert.Contains("A[0] to A[1]", Fails("get", "/A"));
        Assert.Equal("/A[1]/P", Ok("get", "/A[1]/P")!["path"]!.GetValue<string>());
        Assert.Equal("CliProbe", Ok("get", "/A[1]/P:CliProbe")!["type"]!.GetValue<string>());
        Assert.Equal("/A[1]/P", Ok("get", probe["id"]!.GetValue<string>())!["path"]!.GetValue<string>());
        Assert.Contains("There is: A", Fails("get", "/Nope"));
        Assert.Contains("has no Camera", Fails("get", "/A[1]/P:Camera"));
    }

    [Fact]
    public void SetWritesFieldsLikeTheInspectorAndUndoRestoresThem()
    {
        Ok("go", "create", "--name", "Other");
        Ok("go", "create", "--name", "P", "--components", "CliProbe");
        CliProbe probe = _scene.Objects.Single(g => g.Name == "P").GetComponent<CliProbe>()!;
        int validatedBefore = probe.Validated;

        Ok("set", "/P:CliProbe", "--values", """{"Count": 5, "Speed": 2, "Label": "hello", "Offset": [1, 2, 3], "Numbers[1]": 9, "Settings.Radius": 2.5, "Target": "/Other"}""");

        Assert.Equal(5, probe.Count);
        Assert.Equal(2f, probe.Speed);
        Assert.Equal("hello", probe.Label);
        Assert.Equal(new Float3(1, 2, 3), probe.Offset);
        Assert.Equal([1, 9, 3], probe.Numbers);
        Assert.Equal(2.5f, probe.Settings.Radius);
        Assert.Equal("Other", probe.Target!.Name);
        Assert.True(probe.Validated > validatedBefore);

        Assert.Equal("/Other", Ok("get", "/P:CliProbe", "Target")!["ref"]!.GetValue<string>());
        Assert.Equal(9, Ok("get", "/P:CliProbe", "Numbers[1]")!.GetValue<long>());

        Ok("undo");
        Assert.Equal(0, probe.Count);
        Assert.Null(probe.Target);
    }

    [Fact]
    public void SetConvertsListsOfRefsEnumNamesAndFieldsOfSubtypes()
    {
        Ok("go", "create", "--name", "Other");
        Ok("go", "create", "--name", "P", "--components", "CliProbe");
        CliProbe probe = _scene.Objects.Single(g => g.Name == "P").GetComponent<CliProbe>()!;
        probe.Shapes.Add(new CliProbeBox());

        Ok("set", "/P:CliProbe", "--values", """{"Targets": ["/Other", "/P"], "Mode": "Fast", "Shapes[0].Depth": 4}""");

        Assert.Equal(["Other", "P"], probe.Targets.Select(t => t!.Name));
        Assert.Equal(CliProbeMode.Fast, probe.Mode);
        Assert.Equal(4f, Assert.IsType<CliProbeBox>(probe.Shapes[0]).Depth);
        Assert.Contains("Slow, Fast", Fails("set", "/P:CliProbe", "Mode", "Medium"));
    }

    [Fact]
    public void SetRejectsUnknownFieldsBeforeWritingAnything()
    {
        Ok("go", "create", "--name", "P", "--components", "CliProbe");
        CliProbe probe = _scene.Objects.Single(g => g.Name == "P").GetComponent<CliProbe>()!;

        Assert.Contains("no field 'Nope'", Fails("set", "/P:CliProbe", "--values", """{"Count": 5, "Nope": 1}"""));
        Assert.Equal(0, probe.Count);
    }

    [Fact]
    public void ComponentAddSetsValuesInOneUndoStepAndRemoveIsUndoable()
    {
        Ok("go", "create", "--name", "P");
        JsonNode added = Ok("component", "add", "/P", "--type", "CliProbe", "--values", """{"Count": 7}""")!;
        Assert.Equal(7, added["fields"]!["Count"]!.GetValue<long>());

        GameObject go = _scene.Objects.Single(g => g.Name == "P");
        Ok("component", "remove", "/P:CliProbe");
        Assert.Null(go.GetComponent<CliProbe>());

        Ok("undo");
        Assert.Equal(7, go.GetComponent<CliProbe>()!.Count);
        Ok("undo");
        Assert.Null(go.GetComponent<CliProbe>());
        Ok("undo", "--redo");
        Assert.Equal(7, go.GetComponent<CliProbe>()!.Count);
    }

    [Fact]
    public void GoRenamesReparentsDeactivatesDuplicatesAndDeletes()
    {
        Ok("go", "create", "--name", "A");
        Ok("go", "create", "--name", "B");
        Ok("go", "rename", "--target", "/B", "--name", "C");
        Ok("go", "parent", "--target", "/C", "--parent", "/A");
        Assert.Equal("/A/C", Ok("get", "/A/C")!["path"]!.GetValue<string>());

        Ok("go", "active", "--target", "/A/C", "--active", "false");
        Assert.False(_scene.Objects.Single(g => g.Name == "C").Enabled);

        Ok("go", "duplicate", "--target", "/A");
        Assert.Equal(2, _scene.Roots.Count(g => g.Name.StartsWith('A')));

        Ok("go", "parent", "--target", "/A[0]/C", "--parent", "/");
        Assert.Contains("is A or inside it", Fails("go", "parent", "--target", "/A[0]", "--parent", "/A[0]"));

        Ok("go", "delete", "--target", "/C");
        Assert.DoesNotContain(_scene.Roots, g => g.Name == "C");
        Ok("undo");
        Assert.Contains(_scene.Roots, g => g.Name == "C");
    }

    [Fact]
    public void TreeNestsAndFilters()
    {
        Ok("go", "create", "--name", "Root");
        Ok("go", "create", "--name", "Gun", "--parent", "/Root", "--components", "CliProbe");

        JsonArray tree = Ok("tree")!.AsArray().Single()!["roots"]!.AsArray();
        Assert.True(tree.Count == 1, tree.ToJsonString());
        Assert.Equal("Gun", tree.Single()!["children"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(1, Ok("tree", "--depth", "0")!.AsArray().Single()!["roots"]!.AsArray().Single()!["childCount"]!.GetValue<long>());
        Assert.Equal("/Root/Gun", Ok("tree", "--filter", "CliProbe")!["matches"]![0]!["path"]!.GetValue<string>());
    }

    [Fact]
    public void StatusSaysTheEditorWasNotStartedFromTheCli()
    {
        // The test host never passes --started-from-cli, which only the CLI does when it launches the editor.
        Assert.False(Ok("status")!["startedFromCli"]!.GetValue<bool>());
    }

    /// <summary>Checks that status lists notices by key, and tasks with their progress only when it is known.</summary>
    [Fact]
    public void StatusListsNoticesAndTasks()
    {
        var known = new StatusTask("cli known", 0.5f);
        var unknown = new StatusTask("cli unknown", -1f);
        try
        {
            EditorNotices.Set("cli.test", new EditorNotice(NoticeSeverity.Error, "Broken", "Why", () => { }));
            BackgroundTasks.Add(known);
            BackgroundTasks.Add(unknown);

            JsonNode status = Ok("status")!;
            JsonNode notice = status["notices"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "cli.test")!;
            Assert.Equal("Error", notice["severity"]!.GetValue<string>());
            Assert.Equal("Broken", notice["text"]!.GetValue<string>());
            Assert.Equal("Why", notice["detail"]!.GetValue<string>());

            JsonNode Listed(string title) => status["tasks"]!.AsArray().Single(t => t!["title"]!.GetValue<string>() == title)!;
            Assert.True(Listed("cli known")["running"]!.GetValue<bool>());
            Assert.Equal("0.5", Listed("cli known")["progress"]!.ToJsonString());
            Assert.True(Listed("cli known")["elapsedSeconds"]!.GetValue<int>() >= 0);
            Assert.Null(Listed("cli unknown")["progress"]);
        }
        finally
        {
            EditorNotices.Clear("cli.test");
            known.IsDone = unknown.IsDone = true;
        }
    }

    private sealed class StatusTask(string title, float progress) : IBackgroundTask
    {
        public string Title => title;
        public string Status => "";
        public float Progress => progress;
        public string Icon => "";
        public bool IsRunning => !IsDone;
        public bool IsDone { get; set; }
    }

    [Fact]
    public void LogsReturnOnlyWhatIsNewSinceTheLastCall()
    {
        long seq = Ok("status")!["logSeq"]!.GetValue<long>();
        Debug.Log("cli first");
        Debug.LogError("cli second");

        JsonNode result = Ok("logs", "--since", seq.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal(["cli first", "cli second"], result["logs"]!.AsArray().Select(l => l!["message"]!.GetValue<string>()));
        Assert.Single(Ok("logs", "--since", seq.ToString(CultureInfo.InvariantCulture), "--level", "error")!["logs"]!.AsArray());
        Assert.Empty(Ok("logs", "--since", result["nextSeq"]!.ToJsonString())!["logs"]!.AsArray());
    }

    [Fact]
    public void PlayModeEditsWarnOncePerPlaySession()
    {
        Ok("go", "create", "--name", "P", "--components", "CliProbe");
        Application.IsPlaying = true;

        CliRunResponse first = CliServer.Execute(new CliRunRequest { Command = "set", Argv = ["/P:CliProbe", "Count", "1"] });
        CliRunResponse second = CliServer.Execute(new CliRunRequest { Command = "set", Argv = ["/P:CliProbe", "Count", "2"] });
        Assert.Contains(first.Logs, l => l.Message.Contains("lost when play stops"));
        Assert.DoesNotContain(second.Logs, l => l.Message.Contains("lost when play stops"));
        Assert.Equal(2, _scene.Objects.Single(g => g.Name == "P").GetComponent<CliProbe>()!.Count);

        Application.IsPlaying = false;
        CliServer.Execute(new CliRunRequest { Command = "set", Argv = ["/P:CliProbe", "Count", "3"] });
        Application.IsPlaying = true;
        CliRunResponse nextSession = CliServer.Execute(new CliRunRequest { Command = "set", Argv = ["/P:CliProbe", "Count", "4"] });
        Assert.Contains(nextSession.Logs, l => l.Message.Contains("lost when play stops"));
    }

    [Fact]
    public void SceneOpenRefusesToDropUnsavedChanges()
    {
        EditorSceneManager.MarkDirty(EditorSceneManager.ActiveScene);
        Assert.Contains("unsaved changes", Fails("scene", "--action", "new"));
        Assert.True(Ok("scene")!["scenes"]![0]!["dirty"]!.GetValue<bool>());
    }

    [Fact]
    public void SceneNewReportsTheNewScene()
    {
        Ok("go", "create", "--name", "OnlyInTheOldScene");
        EditorSceneManager.ActiveScene._dirty = false;

        JsonNode created = Ok("scene", "--action", "new")!;

        Assert.Equal("Untitled", created["scenes"]!.AsArray().Single()!["name"]!.GetValue<string>());
        Assert.DoesNotContain(Scene.Main.Objects, g => g.Name == "OnlyInTheOldScene");
    }

    [Fact]
    public void SceneNewAdditive_AddsAnEmptyScene_AndKeepsTheOpenOne()
    {
        Ok("go", "create", "--name", "KeptInTheFirstScene");

        JsonArray scenes = Ok("scene", "--action", "newadditive")!["scenes"]!.AsArray();

        Assert.Equal(2, scenes.Count);
        Assert.StartsWith("Untitled", scenes[1]!["name"]!.GetValue<string>());
        Assert.Contains(Scene.Main.Objects, g => g.Name == "KeptInTheFirstScene");
    }

    [Fact]
    public void ScenesOpenAdditively_GroupTheTree_AndUnloadByName()
    {
        CreateSceneAsset(new Scene(SceneMode.Edit), "First.scene");
        CreateSceneAsset(new Scene(SceneMode.Edit), "Second.scene");
        Ok("scene", "--action", "open", "--path", "First.scene");
        Ok("scene", "--action", "openadditive", "--path", "Second.scene");
        Ok("go", "create", "--name", "InSecond", "--scene", "Second");

        JsonArray groups = Ok("tree")!.AsArray();
        Assert.Equal(["First", "Second"], groups.Select(g => g!["scene"]!.GetValue<string>()));
        Assert.Equal("InSecond", groups[1]!["roots"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("InSecond", Ok("get", "scene:Second:/InSecond")!["name"]!.GetValue<string>());

        Assert.Contains("unsaved changes", Fails("scene", "--action", "unload", "--scene", "Second"));
        JsonNode result = Ok("scene", "--action", "unload", "--scene", "Second", "--force")!;
        Assert.False(result["loaded"]!.GetValue<bool>());
    }

    [Fact]
    public void SceneRefs_NameDuplicatesByPath_AndIdsCarryTheirScene()
    {
        CreateSceneAsset(new Scene(SceneMode.Edit), "Level.scene");
        CreateSceneAsset(new Scene(SceneMode.Edit), "Sub/Level.scene");
        Ok("scene", "--action", "open", "--path", "Level.scene");
        Ok("scene", "--action", "openadditive", "--path", "Sub/Level.scene");
        Ok("go", "create", "--name", "Thing", "--scene", "Sub/Level.scene");

        Assert.Contains("Several open scenes", Fails("get", "scene:Level:/Thing"));
        JsonNode thing = Ok("get", "scene:Sub/Level.scene:/Thing")!;
        Assert.StartsWith("scene:Sub/Level.scene:#", thing["id"]!.GetValue<string>());
        Assert.Equal("Thing", Ok("get", thing["id"]!.GetValue<string>())!["name"]!.GetValue<string>());
    }

    [Fact]
    public void Set_RefusesAReferenceIntoAnotherScene()
    {
        CreateSceneAsset(new Scene(SceneMode.Edit), "First.scene");
        CreateSceneAsset(new Scene(SceneMode.Edit), "Second.scene");
        Ok("scene", "--action", "open", "--path", "First.scene");
        Ok("scene", "--action", "openadditive", "--path", "Second.scene");
        Ok("go", "create", "--name", "P", "--components", "CliProbe", "--scene", "First");
        Ok("go", "create", "--name", "InSecond", "--scene", "Second");

        Assert.Contains("'Second'", Fails("set", "scene:First:/P:CliProbe", "Target", "scene:Second:/InSecond"));
        Assert.Contains("'Second'", Fails("set", "scene:First:/P:CliProbe", "--values", """{"Targets": ["scene:Second:/InSecond"]}"""));
    }

    [Fact]
    public void NewScenesAndTheCameraMenu_GiveCamerasTonemapping()
    {
        static void AssertTonemaps(Camera camera)
        {
            var tonemapping = camera.Profile!.Get<Prowl.Runtime.Rendering.Tonemapping>()!;
            Assert.Equal(Prowl.Runtime.Rendering.TonemappingMode.ACES, tonemapping.Mode.Value);
            Assert.True(tonemapping.Mode.Override);
        }

        AssertTonemaps(Assert.Single(EditorSceneManager.CreateDefaultScene().GetAll<Camera>(includeDisabled: true))!);

        typeof(GUI.DefaultGameObjectCreators).GetMethod("CreateCamera", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.Invoke(null, null);
        AssertTonemaps(Scene.Main.Objects.Single(g => g.Name == "Camera").GetComponent<Camera>()!);
    }
    // Runs a command the way the editor does, with this thread as the main thread pumping frames, while a drag is held
    // for the first frames and released after.
    private static CliRunResponse RunDuringADrag(GameObject dragged, string command, string[] argv, Action<Task<CliRunResponse>> whileHeld)
    {
        SynchronizationContext? previous = SynchronizationContext.Current;
        MainThreadContext.Install();
        try
        {
            Undo.BeginFrameInput(mouseDown: true, mouseHeld: true, shortcut: false);
            Undo.RecordObject(dragged, "Move");
            dragged.Transform.LocalPosition = new Float3(1, 0, 0);
            Assert.True(Undo.InteractionActive);

            Task<CliRunResponse> run = Task.Run(() => CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv], TimeoutSeconds = 30 }));
            for (int i = 0; i < 20; i++) PumpFrame();
            whileHeld(run);

            Undo.FlushFrame();
            Undo.BeginFrameInput(mouseDown: false, mouseHeld: false, shortcut: false);
            Undo.EndFrame(textFocused: false);

            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!run.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(30)) PumpFrame();
            Assert.True(run.IsCompleted);
            return run.Result;
        }
        finally
        {
            MainThreadContext.Uninstall();
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        static void PumpFrame()
        {
            MainThreadContext.Current!.Pump();
            CliServer.PumpContinuations();
            Thread.Sleep(2);
        }
    }

    [Fact]
    public void AnEditDuringADrag_RunsAfterItAsItsOwnStep()
    {
        Ok("go", "create", "--name", "A");
        GameObject a = _scene.Objects.Single(g => g.Name == "A");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();

        CliRunResponse response = RunDuringADrag(a, "go", ["rename", "--target", "/A", "--name", "B"], run =>
        {
            Assert.False(run.IsCompleted);
            Assert.Equal("A", a.Name);
        });

        Assert.True(response.Ok, response.Error);
        Assert.Equal("B", a.Name);
        Undo.PerformUndo();
        Assert.Equal("A", a.Name);
        Assert.Equal(new Float3(1, 0, 0), a.Transform.LocalPosition);
    }

    [Fact]
    public void UndoDuringADrag_WaitsForItToEnd()
    {
        Ok("go", "create", "--name", "A");
        GameObject a = _scene.Objects.Single(g => g.Name == "A");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();

        CliRunResponse response = RunDuringADrag(a, "undo", [], run => Assert.False(run.IsCompleted));

        Assert.True(response.Ok, response.Error);
        Assert.Equal(Float3.Zero, a.Transform.LocalPosition);
        Assert.Contains(_scene.Objects, g => g.Name == "A");
    }

    [Fact]
    public void UndoWorksInPlayMode()
    {
        Ok("go", "create", "--name", "A");
        GameObject a = _scene.Objects.Single(g => g.Name == "A");
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Application.IsPlaying = true;

        Undo.RecordObject(a, "Rename");
        a.Name = "Renamed";
        Undo.FlushUndoRecordObjects(); Undo.IncrementCurrentGroup();
        Ok("undo");

        Assert.Equal("A", a.Name);
    }

    [Fact]
    public void EvalMarksModifiedScenesDirtyAndSavePersistsThem()
    {
        CreateSceneAsset(new Scene(SceneMode.Edit), "Main.scene");
        CreateSceneAsset(new Scene(SceneMode.Edit), "Other.scene");
        Ok("scene", "--action", "open", "--path", "Main.scene");
        Ok("scene", "--action", "openadditive", "--path", "Other.scene");

        // A read only eval leaves both clean.
        Assert.Equal(2, Ok("eval", "1 + 1")!.GetValue<long>());
        Assert.False(Ok("status")!["dirty"]!.GetValue<bool>());

        // Mutating the active scene via eval marks only that scene dirty so scene save writes it.
        Ok("eval", "new GameObject(\"MadeInEval\").MoveTo(Scene.Main);");
        JsonArray scenes = Ok("scene")!["scenes"]!.AsArray();
        Assert.True(scenes[0]!["dirty"]!.GetValue<bool>());
        Assert.False(scenes[1]!["dirty"]!.GetValue<bool>());

        Ok("scene", "--action", "save");
        Assert.False(Ok("status")!["dirty"]!.GetValue<bool>());

        // Reopening from disk confirms the eval change was actually written.
        Ok("scene", "--action", "open", "--path", "Main.scene");
        Assert.Contains(Scene.Main.Objects, g => g.Name == "MadeInEval");

        // An existing undo step stays valid and undoable around eval edits.
        Ok("go", "create", "--name", "UndoTarget");
        Ok("scene", "--action", "save");
        Ok("eval", "Scene.Main.FindObject(\"MadeInEval\")!.Transform.LocalPosition = new Float3(1, 2, 3);");
        Assert.True(Ok("status")!["dirty"]!.GetValue<bool>());
        Ok("undo");
        Assert.DoesNotContain(Scene.Main.Objects, g => g.Name == "UndoTarget");
    }

    [Fact]
    public void EvalInIsolatedPrefabModeTracksDirtyAndInEvalSave()
    {
        Ok("go", "create", "--name", "PrefTarget");
        Ok("prefab", "create", "/PrefTarget", "--path", "Prefabs/PrefTarget");
        Guid prefabGuid = CliRefs.ResolveAssetGuid("Prefabs/PrefTarget.prefab");

        PrefabEditingMode.Enter(prefabGuid);
        try
        {
            Assert.False(IsolatedWorld.IsDirty);

            // Read-only eval leaves the prefab session clean.
            Assert.Equal(2, Ok("eval", "1 + 1")!.GetValue<long>());
            Assert.False(IsolatedWorld.IsDirty);

            // Mutating without saving marks the session dirty.
            Ok("eval", """
                using Prowl.Editor.GUI.SceneView;
                PrefabEditingMode.World!.Roots.First(r => (r.HideFlags & HideFlags.HideAndDontSave) == 0).Name = "DirtyName";
                """);
            Assert.True(IsolatedWorld.IsDirty);
            Assert.True(PrefabEditingMode.Save());
            Assert.False(IsolatedWorld.IsDirty);

            // Mutating and saving inside eval keeps the session clean.
            Ok("eval", """
                using Prowl.Editor.GUI.SceneView;
                var root = PrefabEditingMode.World!.Roots.First(r => (r.HideFlags & HideFlags.HideAndDontSave) == 0);
                root.Name = "SavedInEval";
                PrefabEditingMode.Save();
                """);
            Assert.False(IsolatedWorld.IsDirty);

            // Mutating after saving inside eval marks the session dirty again.
            Ok("eval", """
                using Prowl.Editor.GUI.SceneView;
                var root = PrefabEditingMode.World!.Roots.First(r => (r.HideFlags & HideFlags.HideAndDontSave) == 0);
                root.Name = "SavedThenEdited";
                PrefabEditingMode.Save();
                root.Name = "EditedAfterSave";
                """);
            Assert.True(IsolatedWorld.IsDirty);
        }
        finally
        {
            if (PrefabEditingMode.IsEditing) PrefabEditingMode.Exit();
        }
    }

    [Fact]
    public void QuitClosesAfterReplyWhenNothingIsUnsaved()
    {
        CliServer.TakeCloseRequest();
        JsonNode result = Ok("quit")!;

        Assert.Equal(Environment.ProcessId, result["processId"]!.GetValue<int>());
        Assert.Empty(result["discarded"]!.AsArray());
        Assert.True(CliServer.TakeCloseRequest());
        Assert.False(CliServer.TakeCloseRequest());
    }

    [Fact]
    public void QuitRefusesUnsavedChangesUnlessDiscarded()
    {
        // The editor's own unsaved-change sources are not wired up in tests, so stand in for one.
        Action<List<string>> collect = unsaved => unsaved.Add("Scene: Pending");
        SaveManager.CollectUnsaved += collect;
        try
        {
            CliServer.TakeCloseRequest();
            Assert.Contains("Unsaved changes: Scene: Pending", Fails("quit"));
            Assert.Contains("not both", Fails("quit", "--save", "--discard"));
            Assert.False(CliServer.TakeCloseRequest());

            JsonNode result = Ok("quit", "--discard")!;
            Assert.Equal(["Scene: Pending"], result["discarded"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.True(CliServer.TakeCloseRequest());
        }
        finally
        {
            SaveManager.CollectUnsaved -= collect;
            CliServer.TakeCloseRequest();
        }
    }

    [Fact]
    public void QuitSaveWritesDirtyScenesAndRefusesUntitledOnes()
    {
        try
        {
            EditorSceneManager.MarkDirty(EditorSceneManager.ActiveScene);
            Assert.Null(EditorSceneManager.ActiveScene.Path);
            Assert.Contains("never been saved", Fails("quit", "--save"));
            Assert.False(CliServer.TakeCloseRequest());

            EditorSceneManager.ActiveScene._dirty = false;
            CreateSceneAsset(new Scene(SceneMode.Edit), "QuitSave.scene");
            Ok("scene", "--action", "open", "--path", "QuitSave.scene");
            Ok("go", "create", "--name", "MadeBeforeQuit");
            Assert.True(EditorSceneManager.ActiveScene.IsDirty);

            Ok("quit", "--save");
            Assert.False(EditorSceneManager.ActiveScene.IsDirty);
            Assert.True(CliServer.TakeCloseRequest());
        }
        finally
        {
            CliServer.TakeCloseRequest();
        }
    }
}


/// <summary> Asset, prefab, script and import settings commands against a throwaway project. </summary>
public class CliAssetCommandTests : EditorTestHarness
{
    private readonly Scene _scene;

    public CliAssetCommandTests()
    {
        EditorSettings.Instance = new EditorSettings();
        EditorRegistries.Initialize();
        CliCommands.Clear();
        foreach (Type? type in new[] { typeof(CliCommands), typeof(CliEditorCommands) })
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                CliCommands.Scan(method);

        Undo.Clear();
        _scene = new Scene();
        BindEditWorld(_scene);
    }

    public override void Dispose()
    {
        CliCommands.Clear();
        EditorSettings.Instance = null!;
        base.Dispose();
    }

    private static JsonNode? Ok(string command, params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });
        Assert.True(response.Ok, $"{command} failed: {response.Error}");
        return response.Result == null ? null : JsonNode.Parse(response.Result.ToJsonString());
    }

    private static string Fails(string command, params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });
        Assert.False(response.Ok, $"{command} should have failed");
        return response.Error!;
    }

    [Fact]
    public void AssetsAreCreatedFoundEditedMovedAndDeleted()
    {
        Assert.Contains(Ok("asset", "types")!.AsArray(), t => t!["type"]!.GetValue<string>() == "AvatarMask");

        JsonNode created = Ok("asset", "create", "--path", "Masks/Upper", "--type", "AvatarMask")!;
        Assert.Equal("Masks/Upper.mask", created["path"]!.GetValue<string>());
        Assert.Contains("already exists", Fails("asset", "create", "--path", "Masks/Upper.mask", "--type", "AvatarMask"));

        Assert.Equal("Masks/Upper.mask", Ok("asset", "find", "--type", "AvatarMask")!["results"]![0]!["path"]!.GetValue<string>());

        Ok("set", "Masks/Upper.mask", "--values", """{"DefaultWeight": 0.5, "Bones": [{"Bone": "Spine", "Weight": 1, "IncludeChildren": true}]}""");
        AvatarMask mask = AssetDatabase.Load<AvatarMask>(Assets.PathToGuid("Masks/Upper.mask"))!;
        Assert.Equal(0.5f, mask.DefaultWeight);
        Assert.Equal("Spine", mask.Bones.Single().Bone);
        Assert.Contains("Spine", File.ReadAllText(AssetAbsolutePath("Masks/Upper.mask")));

        Ok("asset", "move", "--path", "Masks/Upper.mask", "--to", "Masks/Top.mask");
        Assert.True(File.Exists(AssetAbsolutePath("Masks/Top.mask")));

        Assert.Contains("--confirm", Fails("asset", "delete", "--path", "Masks/Top.mask"));
        Ok("asset", "delete", "--path", "Masks/Top.mask", "--confirm");
        Assert.False(File.Exists(AssetAbsolutePath("Masks/Top.mask")));
    }

    [Fact]
    public void ASceneCreatedFromTheMenu_OpensWithTheDefaultContent()
    {
        JsonNode created = Ok("asset", "create", "--path", "Levels/First", "--type", "Scene")!;
        Assert.Equal("Levels/First.scene", created["path"]!.GetValue<string>());
        Assert.IsType<SceneAsset>(AssetDatabase.Get(Assets.PathToGuid("Levels/First.scene")));

        Ok("scene", "--action", "open", "--path", "Levels/First.scene");
        Assert.Contains(EditorSceneManager.EditWorld.ActiveSection.Roots, go => go.GetComponent<Camera>() is not null);
    }

    [Fact]
    public void AssetsAreCopiedUnderFreshGuids()
    {
        Ok("asset", "create", "--path", "Masks/Upper", "--type", "AvatarMask");
        Guid original = Assets.PathToGuid("Masks/Upper.mask");

        JsonNode copied = Ok("asset", "copy", "--path", "Masks/Upper.mask", "--to", "Copies/Lower")!;
        Assert.Equal("Copies/Lower.mask", copied["path"]!.GetValue<string>());
        Assert.NotEqual(original, Assets.PathToGuid("Copies/Lower.mask"));
        Assert.Equal(original, Assets.PathToGuid("Masks/Upper.mask"));
        Assert.Contains("already exists", Fails("asset", "copy", "--path", "Masks/Upper.mask", "--to", "Copies/Lower.mask"));
        Assert.Contains("already exists", Fails("asset", "copy", "--path", "Masks/Upper.mask", "--to", "Copies"));
        Assert.Contains("needs the .mask extension", Fails("asset", "copy", "--path", "Masks/Upper.mask", "--to", "Copies/Lower.mat"));

        Ok("asset", "copy", "--path", "Masks", "--to", "MoreMasks");
        Assert.True(File.Exists(AssetAbsolutePath("MoreMasks/Upper.mask")));
        Assert.NotEqual(original, Assets.PathToGuid("MoreMasks/Upper.mask"));
    }

    [Fact]
    public void ScriptsAreWrittenFromATemplate()
    {
        JsonNode result = Ok("script", "Scripts/Gun")!;
        Assert.Equal("Scripts/Gun.cs", result["path"]!.GetValue<string>());
        Assert.Contains("class Gun", File.ReadAllText(AssetAbsolutePath("Scripts/Gun.cs")));
        Assert.Contains("already exists", Fails("script", "Scripts/Gun.cs"));
        Assert.Contains("not a valid class name", Fails("script", "Scripts/1Bad.cs"));
        Assert.Contains(Ok("script", "--list")!.AsArray(), t => t!["name"]!.GetValue<string>() == "Component");
    }

    [Fact]
    public void PrefabsAreCreatedAndTheirOverridesListedAndReverted()
    {
        Ok("go", "create", "--name", "Probe", "--components", "CliProbe");
        JsonNode made = Ok("prefab", "create", "/Probe", "--path", "Prefabs/Probe")!;
        Assert.Equal("Prefabs/Probe.prefab", made["prefab"]!["path"]!.GetValue<string>());

        GameObject instance = _scene.Objects.Single(g => g.Name == "Probe");
        Assert.True(instance.IsPrefabInstance);

        Ok("set", "/Probe:CliProbe", "Count", "4");
        Assert.Contains(Ok("prefab", "overrides", "/Probe")!["overrides"]!.AsArray(), o => o!["MemberName"]!.GetValue<string>() == "Count");

        Ok("prefab", "revert", "/Probe");
        Assert.Equal(0, _scene.Objects.Single(g => g.Name == "Probe").GetComponent<CliProbe>()!.Count);
    }

    [Fact]
    public void ApplyingAPrefabWritesAddedComponentsIntoIt()
    {
        Ok("go", "create", "--name", "Probe", "--components", "CliProbe");
        Ok("prefab", "create", "/Probe", "--path", "Prefabs/Probe");
        Ok("component", "add", "/Probe", "--type", "CliProbeExtra", "--values", """{"Level": 3}""");

        JsonNode listed = Ok("prefab", "overrides", "/Probe")!;
        Assert.Contains(listed["additions"]!.AsArray(), a => a!["component"]!.GetValue<string>() == "CliProbeExtra");

        JsonNode applied = Ok("prefab", "apply", "/Probe")!;
        Assert.Single(applied["appliedAdditions"]!.AsArray());
        Assert.Contains("CliProbeExtra", File.ReadAllText(AssetAbsolutePath("Prefabs/Probe.prefab")));
        Assert.Empty(Ok("prefab", "overrides", "/Probe")!["additions"]!.AsArray());
    }

    [Fact]
    public void ImportSettingsMergeNestedKeysIntoTheMetaFile()
    {
        Ok("asset", "create", "--path", "Masks/M", "--type", "AvatarMask");
        JsonNode result = Ok("importer", "Masks/M.mask", "--values", """{"clips.Fire.loop": true, "scale": 2}""")!;

        Assert.True(result["settings"]!["clips"]!["Fire"]!["loop"]!.GetValue<bool>());
        string meta = File.ReadAllText(AssetAbsolutePath("Masks/M.mask") + ".meta");
        Assert.Contains("Fire", meta);

        // Nested JSON objects merge into existing compounds without wiping sibling keys.
        JsonNode merged = Ok("importer", "Masks/M.mask", "--values", """{"clips": {"Idle": {"loop": false}, "Fire": {"name": "Shoot"}}}""")!;
        Assert.True(merged["settings"]!["clips"]!["Fire"]!["loop"]!.GetValue<bool>());
        Assert.Equal("Shoot", merged["settings"]!["clips"]!["Fire"]!["name"]!.GetValue<string>());
        Assert.False(merged["settings"]!["clips"]!["Idle"]!["loop"]!.GetValue<bool>());
        Assert.Equal(2, merged["settings"]!["scale"]!.GetValue<long>());

        Assert.Contains("not an object", Fails("importer", "Masks/M.mask", "--values", """{"scale.nested": 1}"""));
    }

    [Fact]
    public void ImportSettingsValidateTypesAndNestedDefaults()
    {
        string pngPath = AssetAbsolutePath("Textures/Icon.png");
        Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
        TestImages.WriteSolidPng(pngPath, 4, 255, 255, 255, 255);
        Assets.ImportFile("Textures/Icon.png");

        JsonNode updated = Ok("importer", "Textures/Icon.png", "--values", """{"sprite": {"Mode": 1}, "textureType": 3}""")!;
        Assert.Equal(1, updated["settings"]!["sprite"]!["Mode"]!.GetValue<long>());
        Assert.Equal(100f, updated["settings"]!["sprite"]!["PixelsPerUnit"]!.GetValue<float>());
        Assert.Equal(3, updated["settings"]!["textureType"]!.GetValue<long>());

        Assert.Contains("expects an integer", Fails("importer", "Textures/Icon.png", "--values", """{"sprite.Mode": "Multiple"}"""));
        Assert.Contains("Unknown setting", Fails("importer", "Textures/Icon.png", "--values", """{"sprite.NoSuchField": 1}"""));
        Assert.Contains("Unknown setting", Fails("importer", "Textures/Icon.png", "--values", """{"sprite": {"NoSuchField": 1}}"""));
        Assert.Equal(1, Ok("importer", "Textures/Icon.png")!["settings"]!["sprite"]!["Mode"]!.GetValue<long>());

        string dllPath = AssetAbsolutePath("Plugins/Test.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dllPath)!);
        File.WriteAllBytes(dllPath, [0x4D, 0x5A]);
        Assets.ImportFile("Plugins/Test.dll");

        Assert.Contains("expects a boolean", Fails("importer", "Plugins/Test.dll", "--values", """{"editorOnly": "yes"}"""));
        Assert.Contains("expects a string", Fails("importer", "Plugins/Test.dll", "--values", """{"cpu": 42}"""));

        JsonNode plugin = Ok("importer", "Plugins/Test.dll", "--values", """{"editorOnly": true, "cpu": "arm64"}""")!;
        Assert.True(plugin["settings"]!["editorOnly"]!.GetValue<bool>());
        Assert.True(plugin["settings"]!["autoReferenced"]!.GetValue<bool>());
        Assert.Equal("arm64", plugin["settings"]!["cpu"]!.GetValue<string>());
    }

    [Fact]
    public void ImportSettingsFromTheCliUndoAndRedoOnDisk()
    {
        Ok("asset", "create", "--path", "Masks/U", "--type", "AvatarMask");
        string meta = AssetAbsolutePath("Masks/U.mask") + ".meta";
        Ok("importer", "Masks/U.mask", "--values", """{"clips.Fire.loop": true}""");
        Assert.Contains("Fire", File.ReadAllText(meta));

        Ok("undo");
        Assert.DoesNotContain("Fire", File.ReadAllText(meta));
        Assert.False(Editor.Inspector.ImportSettingsEditor.Pending(CliRefs.ResolveAssetGuid("Masks/U.mask"))!.TryGet("clips", out _));

        Ok("undo", "--redo");
        Assert.Contains("Fire", File.ReadAllText(meta));
    }
}

/// <summary> The graph command building a small state machine, the way an agent would. </summary>
public class CliGraphCommandTests : EditorTestHarness
{
    public CliGraphCommandTests()
    {
        EditorSettings.Instance = new EditorSettings();
        EditorRegistries.Initialize();
        CliCommands.Clear();
        foreach (Type? type in new[] { typeof(CliCommands), typeof(CliEditorCommands), typeof(CliAnimationCommands) })
            foreach (MethodInfo method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                CliCommands.Scan(method);
        Undo.Clear();
        var scene = new Scene(SceneMode.Edit);
        BindEditWorld(scene);
    }

    public override void Dispose()
    {
        CliCommands.Clear();
        EditorSettings.Instance = null!;
        base.Dispose();
    }

    private static CliRunResponse Run(string command, params string[] argv) => CliServer.Execute(new CliRunRequest { Command = command, Argv = [.. argv] });

    private static JsonNode Ok(string command, params string[] argv)
    {
        CliRunResponse response = Run(command, argv);
        Assert.True(response.Ok, $"{command} failed: {response.Error}");
        return JsonNode.Parse(response.Result!.ToJsonString())!;
    }

    private const string Machine = """
        [
          {"op": "param", "name": "Speed", "kind": "Number", "value": 0},
          {"op": "add", "type": "motion.stateMachine", "as": "sm"},
          {"op": "state", "machine": "$sm", "name": "Idle", "as": "idle"},
          {"op": "state", "machine": "$sm", "name": "Run", "as": "run"},
          {"op": "add", "type": "motion.clip", "owner": "$idle", "as": "idleClip"},
          {"op": "connect", "from": "$idleClip", "to": "$idle.output", "pin": "Pose"},
          {"op": "add", "type": "motion.constBool", "owner": "$run", "as": "go"},
          {"op": "connect", "from": "$go", "to": "$run.output", "pin": "Enter"},
          {"op": "transition", "machine": "$sm", "from": "Idle", "to": "Run", "duration": 0.3},
          {"op": "gate", "state": "$idle", "exit": true}
        ]
        """;

    [Fact]
    public void AStateMachineIsBuiltFromOpsAndSaved()
    {
        Assert.Contains(Ok("graph", "--action", "types", "--filter", "stateMachine").AsArray(), t => t!["id"]!.GetValue<string>() == "motion.stateMachine");
        Ok("asset", "create", "--path", "Anim/Player", "--type", "AnimationGraph");

        JsonNode described = Ok("graph", "Anim/Player.animgraph", "--action", "edit", "--ops", Machine)["graph"]!;
        JsonNode machine = described["nodes"]!.AsArray().Single(n => n!["type"]!.GetValue<string>() == "motion.stateMachine")!;
        Assert.Equal(machine["id"]!.GetValue<string>(), described["root"]!.GetValue<string>());

        JsonArray states = machine["states"]!.AsArray();
        Assert.Equal(["Idle", "Run"], states.Select(s => s!["name"]!.GetValue<string>()));
        Assert.True(states[0]!["default"]!.GetValue<bool>());
        Assert.Equal(0.3f, states[0]!["transitions"]![0]!["duration"]!.GetValue<float>());

        string runOutput = states[1]!["output"]!.GetValue<string>();
        JsonNode output = described["nodes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == runOutput)!;
        Assert.Contains(output["inputs"]!.AsArray(), i => i!["name"]!.GetValue<string>() == "Enter" && i["from"] != null);

        Assert.Contains("Speed", File.ReadAllText(AssetAbsolutePath("Anim/Player.animgraph")));
    }

    [Fact]
    public void EveryGraphExampleInTheSkillsApplies()
    {
        var examples = AgentSkillExampleTests.SkillBlocks("json").Where(j => j.TrimStart().StartsWith('[') && j.Contains("\"op\"")).ToList();
        Assert.NotEmpty(examples);
        for (int i = 0; i < examples.Count; i++)
        {
            Ok("asset", "create", "--path", $"Anim/Example{i}", "--type", "AnimationGraph");
            JsonNode described = Ok("graph", $"Anim/Example{i}.animgraph", "--action", "edit", "--ops", examples[i])["graph"]!;
            Assert.False(string.IsNullOrEmpty(described["root"]?.GetValue<string>()), $"Example {i} has no root.");
        }
    }

    [Fact]
    public void ABadOpChangesNothing()
    {
        Ok("asset", "create", "--path", "Anim/G", "--type", "AnimationGraph");
        CliRunResponse response = Run("graph", "Anim/G.animgraph", "--action", "edit", "--ops", """[{"op": "add", "type": "motion.clip"}, {"op": "connect", "from": "nope", "to": "x"}]""");
        Assert.False(response.Ok);
        Assert.Contains("no node 'x'", response.Error);
        Assert.Empty(Ok("graph", "Anim/G.animgraph")["nodes"]!.AsArray());
    }

    [Fact]
    public void GraphEditsUndoBackOnDisk()
    {
        Ok("asset", "create", "--path", "Anim/U", "--type", "AnimationGraph");
        Ok("graph", "Anim/U.animgraph", "--action", "edit", "--ops", """[{"op": "param", "name": "Jump", "kind": "Flag", "trigger": true}]""");
        Assert.Contains("Jump", File.ReadAllText(AssetAbsolutePath("Anim/U.animgraph")));

        Ok("undo");
        Assert.DoesNotContain("Jump", File.ReadAllText(AssetAbsolutePath("Anim/U.animgraph")));
        Assert.Empty(Ok("graph", "Anim/U.animgraph")["parameters"]!.AsArray());
    }

    [Fact]
    public void AGraphEditWithoutSaveStaysInMemoryDirtyAndUndoable()
    {
        Ok("asset", "create", "--path", "Anim/N", "--type", "AnimationGraph");
        Ok("graph", "Anim/N.animgraph", "--action", "edit", "--save", "false", "--ops", """[{"op": "param", "name": "Jump", "kind": "Flag", "trigger": true}]""");

        Assert.DoesNotContain("Jump", File.ReadAllText(AssetAbsolutePath("Anim/N.animgraph")));
        Assert.Single(Ok("graph", "Anim/N.animgraph")["parameters"]!.AsArray());
        Assert.True(EditorUtility.IsDirty((Asset)CliRefs.Resolve("Anim/N.animgraph")!));

        Ok("undo");
        Assert.Empty(Ok("graph", "Anim/N.animgraph")["parameters"]!.AsArray());
    }
}

/// <summary> The api command, finding real signatures and their docs. </summary>
public class CliApiCommandTests : EditorTestHarness
{
    public CliApiCommandTests()
    {
        EditorSettings.Instance = new EditorSettings();
        CliCommands.Clear();
        foreach (MethodInfo method in typeof(CliEditorCommands).GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            CliCommands.Scan(method);
    }

    public override void Dispose()
    {
        CliCommands.Clear();
        EditorSettings.Instance = null!;
        base.Dispose();
    }

    private static JsonNode Ok(params string[] argv)
    {
        CliRunResponse response = CliServer.Execute(new CliRunRequest { Command = "api", Argv = [.. argv] });
        Assert.True(response.Ok, response.Error);
        return JsonNode.Parse(response.Result!.ToJsonString())!;
    }

    [Fact]
    public void SearchFindsMembersWithTheirSignatureAndSummary()
    {
        JsonNode hit = Ok("--search", "LogOnce")["members"]!.AsArray().First(m => m!["member"]!.GetValue<string>().Contains("LogOnce("))!;
        Assert.Equal("public static void LogOnce(string id, string message)", hit["member"]!.GetValue<string>());
        Assert.Contains("first time", hit["summary"]!.GetValue<string>());
    }

    [Fact]
    public void ATypeListsItsMembersAndAMemberItsParameterDocs()
    {
        JsonNode type = Ok("--type", "AssetRef");
        Assert.Equal("Prowl.Runtime.AssetRef<T>", type["name"]!.GetValue<string>());
        Assert.Contains("asset", type["summary"]!.GetValue<string>());
        Assert.Contains(type["members"]!.AsArray(), m => m!["signature"]!.GetValue<string>() == "public T LoadImmediate()");

        JsonNode member = Ok("--type", "Prowl.Runtime.Debug", "--member", "EnsureMainThread")["members"]![0]!;
        Assert.Contains(member["parameters"]!.AsArray(), p => p!.GetValue<string>().StartsWith("member: Defaults to the calling member", StringComparison.Ordinal));
        Assert.Contains("main thread", member["returns"]!.GetValue<string>());
    }

    [Fact]
    public void AShortNameSharedWithALibraryPrefersTheEngineType()
    {
        JsonNode camera = Ok("--type", "Camera");
        Assert.Equal("Prowl.Runtime.Camera", camera["name"]!.GetValue<string>());
        Assert.NotEmpty(camera["alsoNamed"]!.AsArray());
    }

    [Fact]
    public void UserScriptsAndInheritedMembersAreIncluded()
    {
        JsonNode probe = Ok("--type", "CliProbe");
        Assert.Contains(probe["members"]!.AsArray(), m => m!["signature"]!.GetValue<string>() == "public float Speed");
        Assert.Contains(probe["members"]!.AsArray(), m => m!["signature"]!.GetValue<string>() == "public override void OnValidate()");

        JsonNode inherited = Ok("--type", "CliProbe", "--member", "GetComponent", "--inherited");
        Assert.Equal("Component", inherited["members"]![0]!["declaredOn"]!.GetValue<string>());
    }
}

/// <summary> The files an agent reads, written into a project. </summary>
public class AgentFilesTests : EditorTestHarness
{
    private string ClaudeMd => Path.Combine(Project.RootPath, "CLAUDE.md");
    private string AgentsMd => Path.Combine(Project.RootPath, "AGENTS.md");
    private string Skill => Path.Combine(Project.RootPath, ".claude", "skills", "prowl-cli", "SKILL.md");

    // A file as an older editor version would have left it: different content, with a marker that matches it.
    private static string OldVersion(string content) => content + "\n" + AgentFiles.Marker(content) + "\n";

    [Fact]
    public void FilesAreWrittenIntoTheProjectWithTheLauncher()
    {
        AgentFiles.Write(Project.RootPath, Project.LibraryPath);

        Assert.True(File.Exists(ClaudeMd));
        Assert.StartsWith("@AGENTS.md\n", File.ReadAllText(ClaudeMd));

        Assert.True(File.Exists(AgentsMd));
        string agents = File.ReadAllText(AgentsMd);
        Assert.DoesNotContain("<!-- prowl:skills -->", agents);
        Assert.Contains("`.claude/skills/prowl-cli/SKILL.md`:", agents);
        Assert.Contains("`.claude/skills/prowl-rendering/SKILL.md`:", agents);
        Assert.True(File.Exists(Path.Combine(Project.RootPath, ".claude", "skills", "prowl-paper", "examples.md")));
        Assert.DoesNotContain("examples.md", agents);

        // Every embedded SKILL.md frontmatter appears in the generated AGENTS.md index.
        Assembly assembly = typeof(AgentFiles).Assembly;
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.StartsWith("Agent/Skills/", StringComparison.Ordinal) && n.EndsWith("/SKILL.md", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            string text = reader.ReadToEnd().ReplaceLineEndings("\n");
            Assert.True(AgentFiles.TryParseFrontmatter(text, out string? skillName, out string? description));
            Assert.Contains($"- `.claude/skills/{skillName}/SKILL.md`: {description}", agents);
        }

        Assert.True(AgentFiles.TryParseFrontmatter("---\r\nname: test\r\ndescription: crlf line\r\n---\r\nbody\r\n", out string? crlfName, out string? crlfDesc));
        Assert.Equal("test", crlfName);
        Assert.Equal("crlf line", crlfDesc);

        Assert.StartsWith("---\nname: prowl-cli", File.ReadAllText(Skill));
        Assert.Contains("prowl:generated", File.ReadAllText(Skill));

        string launcher = Path.Combine(Project.LibraryPath, "prowl.cmd");
        File.WriteAllText(launcher, "stale");
        AgentFiles.Write(Project.RootPath, Project.LibraryPath);
        Assert.Contains("Prowl.Cli", File.ReadAllText(launcher));

        // Git Bash would otherwise turn a ref like /Player into C:/Program Files/Git/Player.
        Assert.Contains("MSYS_NO_PATHCONV=1", File.ReadAllText(Path.Combine(Project.LibraryPath, "prowl")));
    }

    [Fact]
    public void UntouchedFilesFromAnOlderVersionAreUpdated()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Skill)!);
        File.WriteAllText(Skill, OldVersion("---\nname: prowl-cli\n---\nold advice\n"));
        File.WriteAllText(AgentsMd, OldVersion("# Old agents index\n"));

        AgentFiles.Write(Project.RootPath, Project.LibraryPath);
        Assert.DoesNotContain("old advice", File.ReadAllText(Skill));
        Assert.Contains("# Driving the Prowl editor", File.ReadAllText(Skill));
        Assert.Contains("`.claude/skills/prowl-cli/SKILL.md`:", File.ReadAllText(AgentsMd));
    }

    [Fact]
    public void EditedOrOptedOutFilesAreLeftAlone()
    {
        AgentFiles.Write(Project.RootPath, Project.LibraryPath);

        string editedAgents = File.ReadAllText(AgentsMd).Replace("This is a game", "This is MY game");
        File.WriteAllText(AgentsMd, editedAgents);
        string editedClaude = File.ReadAllText(ClaudeMd).Replace("@AGENTS.md", "@MY_AGENTS.md");
        File.WriteAllText(ClaudeMd, editedClaude);
        string optedOut = OldVersion("old skill text\n").Split("<!--")[0];
        File.WriteAllText(Skill, optedOut);

        AgentFiles.Write(Project.RootPath, Project.LibraryPath);
        Assert.Equal(editedAgents, File.ReadAllText(AgentsMd));
        Assert.Equal(editedClaude, File.ReadAllText(ClaudeMd));
        Assert.Equal(optedOut, File.ReadAllText(Skill));
    }

    [Fact]
    public void ACurrentFileIsNotRewritten()
    {
        AgentFiles.Write(Project.RootPath, Project.LibraryPath);
        DateTime written = File.GetLastWriteTimeUtc(ClaudeMd);
        File.SetLastWriteTimeUtc(ClaudeMd, written.AddDays(-1));

        AgentFiles.Write(Project.RootPath, Project.LibraryPath);
        Assert.Equal(written.AddDays(-1), File.GetLastWriteTimeUtc(ClaudeMd));
    }
}

/// <summary> Every complete script example in the agent skills compiles against the engine, so the docs can not drift from the code. </summary>
public class AgentSkillExampleTests : EditorTestHarness
{
    /// <summary>The body of every fenced block of this language in the embedded agent guides.</summary>
    public static IEnumerable<string> SkillBlocks(string language)
    {
        Assembly assembly = typeof(AgentFiles).Assembly;
        foreach (string name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".md", StringComparison.Ordinal)))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            string text = reader.ReadToEnd().ReplaceLineEndings("\n");
            foreach (System.Text.RegularExpressions.Match block in System.Text.RegularExpressions.Regex.Matches(text, $"```{language}\n(.*?)```", System.Text.RegularExpressions.RegexOptions.Singleline))
                yield return block.Groups[1].Value;
        }
    }

    [Fact]
    public void EveryScriptExampleInTheSkillsCompiles()
    {
        int examples = 0;
        foreach (string code in SkillBlocks("csharp").Where(c => c.Contains("class ")))
            WriteScript($"SkillExample{examples++}.cs", code);

        Assert.True(examples >= 4, $"Expected the skill examples, found {examples}.");
        ScriptCompiler.CompileResult result = Prowl.Editor.Projects.Scripting.ScriptCompiler.CompileAll(Project);
        Assert.True(result.Success, result.Errors);
        Assert.DoesNotContain(result.Diagnostics, d => d.Severity == "Warning");
    }

    [Fact]
    public void EveryEvalRecipeInTheSkillsCompiles()
    {
        var assemblies = Prowl.Editor.Projects.Scripting.ScriptAssemblyManager.LiveAssemblies().Where(a => !a.IsDynamic).ToList();
        var recipes = SkillBlocks("csharp").Where(c => c.StartsWith("// prowl eval", StringComparison.Ordinal)).ToList();

        Assert.True(recipes.Count >= 3, $"Expected the eval recipes, found {recipes.Count}.");
        foreach (string recipe in recipes)
        {
            Exception? error = Record.Exception(() => CliEval.Compile(recipe, assemblies));
            Assert.True(error == null, $"{recipe}\n{error?.Message}");
        }
    }
}
