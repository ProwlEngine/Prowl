// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

namespace Prowl.Editor.Test;

/// <summary>Finds the repository the tests were built from.</summary>
internal static class RepoPaths
{
    /// <summary>
    /// The repository's root folder: the first folder above this source file that holds Prowl.slnx. Found from the
    /// source file rather than the test assembly, since the build output may be anywhere, outside the repository too.
    /// </summary>
    public static string Root { get; } = FindRoot();

    private static string FindRoot([CallerFilePath] string sourceFile = "")
    {
        DirectoryInfo? folder = new FileInfo(sourceFile).Directory;
        while (folder != null && !File.Exists(Path.Combine(folder.FullName, "Prowl.slnx"))) folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException($"No Prowl.slnx above '{sourceFile}'.");
    }
}
