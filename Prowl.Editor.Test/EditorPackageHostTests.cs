// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>How the editor tells what package operations did.</summary>
public class EditorPackageHostTests
{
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
