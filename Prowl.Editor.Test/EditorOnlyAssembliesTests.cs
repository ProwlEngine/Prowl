// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary> Which of the assemblies beside the editor game scripts may compile against. </summary>
public class EditorOnlyAssembliesTests
{
    // Some of these bring a library that Prowl.Runtime itself doesn't use.
    [Theory]
    [InlineData("Prowl.Runtime")]
    [InlineData("Prowl.Animation")]
    [InlineData("Motion")]
    [InlineData("Prowl.Navigation")]
    [InlineData("Prowl.Recast")]
    [InlineData("Prowl.XR")]
    [InlineData("Silk.NET.OpenXR")]
    [InlineData("Prowl.UI")]
    public void RuntimePackagesAndTheirLibraries_AreForGameScripts(string assembly)
    {
        AssertPresent(assembly);
        Assert.False(EditorOnlyAssemblies.Contains(assembly));
    }

    [Theory]
    [InlineData("Prowl.Editor")]
    [InlineData("Origami")]
    [InlineData("Microsoft.CodeAnalysis")]
    [InlineData("Prowl.Animation.Editor")]
    [InlineData("Prowl.Lightmapper")]
    [InlineData("Photonic")]
    public void TheEditorItsPackagesAndTheirLibraries_AreEditorOnly(string assembly)
    {
        AssertPresent(assembly);
        Assert.True(EditorOnlyAssemblies.Contains(assembly));
    }

    // An assembly that isn't there is never editor-only, which would hide a mistake in the lists above.
    private static void AssertPresent(string assembly)
        => Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, assembly + ".dll")), $"{assembly} is not beside the tests.");
}
