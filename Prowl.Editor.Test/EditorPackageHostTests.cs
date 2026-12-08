// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;
using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>How the editor follows the restore a project starts on opening.</summary>
public class EditorPackageHostTests : IDisposable
{
    public EditorPackageHostTests() => ScriptAssemblyManager.RecompilePending = false;

    public void Dispose() => ScriptAssemblyManager.RecompilePending = false;

    private static PackageOperation Finished(PackageOperationState state, bool refused = false)
    {
        var operation = new PackageOperation("Restore", null) { Refused = refused };
        operation.SetState(state);
        return operation;
    }

    [Theory]
    [InlineData(PackageOperationState.Failed, false)]
    [InlineData(PackageOperationState.Failed, true)]
    [InlineData(PackageOperationState.Cancelled, false)]
    public void ARestoreThatRestoredNothingCompilesNothing(PackageOperationState state, bool refused)
    {
        EditorPackageHost.OpenRestoreFinished(Finished(state, refused), startupPending: true);

        Assert.False(ScriptAssemblyManager.RecompilePending);
        Assert.False(ScriptAssemblyManager.AwaitingStartupCompile);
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
