// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>How the editor follows the restore a project starts on opening.</summary>
public class EditorPackageHostTests : IDisposable
{
    public EditorPackageHostTests() => Reset();

    public void Dispose() => Reset();

    private static void Reset()
    {
        ScriptAssemblyManager.RecompilePending = false;
        typeof(ScriptAssemblyManager).GetField("s_startupCompilePending", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.SetValue(null, false);
    }

    private static PackageOperation Finished(PackageOperationState state, bool refused = false)
    {
        var operation = new PackageOperation("Restore", null) { Refused = refused };
        operation.SetState(state);
        return operation;
    }

    [Fact]
    public void ARefusedRestoreCompilesNothing()
    {
        EditorPackageHost.OpenRestoreFinished(Finished(PackageOperationState.Failed, refused: true), startupPending: true);

        Assert.False(ScriptAssemblyManager.RecompilePending);
        Assert.False(ScriptAssemblyManager.AwaitingStartupCompile);
    }

    // A restore commits package by package, so one that failed or was cancelled partway may still have brought some back.
    [Theory]
    [InlineData(PackageOperationState.Failed)]
    [InlineData(PackageOperationState.Cancelled)]
    public void ARestoreThatStoppedPartwayStillCompiles(PackageOperationState state)
    {
        EditorPackageHost.OpenRestoreFinished(Finished(state), startupPending: true);

        Assert.True(ScriptAssemblyManager.RecompilePending);
        Assert.True(ScriptAssemblyManager.AwaitingStartupCompile);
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

    [Fact]
    public void ARestoreFinishingAfterTheProjectOpenedIsAnOrdinaryCompile()
    {
        Assert.False(ScriptAssemblyManager.AwaitingStartupCompile);

        EditorPackageHost.OpenRestoreFinished(Finished(PackageOperationState.Succeeded), startupPending: false);

        Assert.True(ScriptAssemblyManager.RecompilePending);
        Assert.False(ScriptAssemblyManager.AwaitingStartupCompile);
    }
}
