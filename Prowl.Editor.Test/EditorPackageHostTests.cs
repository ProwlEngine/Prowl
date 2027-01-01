// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;

using Prowl.Editor.Core;
using Prowl.Editor.Packages;
using Prowl.OrigamiUI;
using Prowl.Runtime.Tasks;

using Xunit;

// These tests treat the test thread as the engine's main thread, so they block on workers rather than await,
// which could resume on another thread.
#pragma warning disable xUnit1031

namespace Prowl.Editor.Test;

/// <summary>How package operations reach the editor, and how it tells what they did.</summary>
public class EditorPackageHostTests : EditorTestHarness
{
    private const string Package = "com.acme.reload";
    private const string PackageFile = $"Packages:/{Package}/notes.txt";

    private readonly SynchronizationContext? _previous = SynchronizationContext.Current;

    public EditorPackageHostTests()
    {
        EditorRegistries.Initialize();
        EditorRegistries.OnProjectOpened();
        SetEditor(new EditorApplication());
        MainThreadContext.Install();
    }

    public override void Dispose()
    {
        PackageManager.Detach();
        MainThreadContext.Uninstall();
        SynchronizationContext.SetSynchronizationContext(_previous);
        SetEditor(null);
        base.Dispose();
    }

    private static void SetEditor(EditorApplication? editor)
        => typeof(EditorApplication).GetProperty(nameof(EditorApplication.Instance))!.SetValue(null, editor);

    private static bool WaitFor(Func<bool> condition, bool pump)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < 5000)
        {
            if (pump) MainThreadContext.Current!.Pump();
            Thread.Sleep(1);
        }
        return condition();
    }

    private static void WaitUntilTheMainThreadIsAskedFor()
        => Assert.True(WaitFor(() => MainThreadContext.Current!.PendingCount > 0, pump: false), "Nothing asked for the main thread.");

    // Starts installing a package, returning once it waits for the main thread to import the files.
    private PackageOperation InstallUntilImport()
    {
        var source = new FakePackageSource();
        PackageSources.Register(source);
        source.Publish(Package, "1.0.0", new() { ["package.json"] = $$"""{ "name": "{{Package}}", "version": "1.0.0" }""", ["notes.txt"] = "hello" });
        PackageOperation install = PackageManager.Attach(Project, EditorPackageHost.Instance, Path.Combine(Project.TempPath, "cache")).Add("fake:" + Package, "1.0.0");
        WaitUntilTheMainThreadIsAskedFor();
        Assert.Null(Assets.GetEntry(PackageFile));
        return install;
    }

    /// <summary>A script reload ends the session, which drops whatever was posted to the main thread.</summary>
    [Fact]
    public void AnInstallFinishesWhenScriptsReloadWhileItWaitsToImport()
    {
        PackageOperation install = InstallUntilImport();

        MainThreadContext.Restart();

        Assert.True(WaitFor(() => install.IsDone, pump: true), $"The install was still {install.State}.");
        Assert.Equal(PackageOperationState.Succeeded, install.State);
        Assert.NotNull(Assets.GetEntry(PackageFile));
    }

    /// <summary>Closing the editor or switching project blocks the main thread on the install, so the install can't wait for it.</summary>
    [Fact]
    public void DetachingDoesNotDeadlockWithAnInstallWaitingToImport()
    {
        PackageOperation install = InstallUntilImport();

        PackageManager.Detach();

        Assert.True(install.IsDone);
        MainThreadContext.Current!.Pump();
        Assert.Null(Assets.GetEntry(PackageFile));
    }

    [Fact]
    public void TheChangedFilesQuestionIsStillAskedWhenScriptsReloadFirst()
    {
        using var cancel = new CancellationTokenSource();
        Task<ChangedFilesChoice> answer = EditorPackageHost.Instance.AskAboutChangedFilesAsync(Package, ["notes.txt"], cancel.Token);
        WaitUntilTheMainThreadIsAskedFor();

        MainThreadContext.Restart();

        Assert.True(WaitFor(() => Modal.Count > 0, pump: true), "The question was never shown.");
        cancel.Cancel();
        Assert.True(WaitFor(() => answer.IsCanceled && Modal.Count == 0, pump: true), "Cancelling left the question open.");
    }

    [Fact]
    public void AResultIsStillShownWhenScriptsReloadFirst()
    {
        var operation = new PackageOperation("Add com.a.b", "com.a.b");
        operation.SetState(PackageOperationState.Succeeded);
        EditorPackageHost.Instance.OperationFinished(operation);
        WaitUntilTheMainThreadIsAskedFor();

        MainThreadContext.Restart();

        Assert.NotEqual(0, MainThreadContext.Current!.PendingCount);
    }

    [Fact]
    public void AFailureNotYetReportedKeepsItsPackagesOutOfTheGenericToast()
    {
        var operation = new PackageOperation("Restore com.a.b", "com.a.b");
        operation.SetState(PackageOperationState.Failed, "broken");

        Assert.True(EditorPackageHost.AwaitingReport([operation], "com.a.b"));
        Assert.False(EditorPackageHost.AwaitingReport([operation], "com.c.d"));

        EditorPackageHost.Instance.OperationFinished(operation);

        Assert.False(EditorPackageHost.AwaitingReport([operation], "com.a.b"));
    }
}
