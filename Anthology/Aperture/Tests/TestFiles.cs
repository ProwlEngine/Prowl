// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.CompilerServices;

namespace Prowl.Aperture.Tests;

/// <summary>
/// Centralized accessor for the test-specific files.
/// </summary>
internal static class TestFiles
{
    /// <summary>
    /// The full path of the 'TestFiles' directory, found next to this source file so it does not
    /// matter where the tests were built to.
    /// </summary>
    public static string TestFilesRoot { get; } = Path.Combine(SourceDirectory(), "TestFiles");

    /// <summary>Gets the full path of a file from Microsoft's DirectXTex test suite.</summary>
    public static string DirectXTex(string fileName) => Path.Combine(TestFilesRoot, "DirectXTex", fileName);

    /// <summary>Gets the full path of a file from the IJG's libjpeg test images.</summary>
    public static string Ijg(string fileName) => Path.Combine(TestFilesRoot, "IJG", fileName);

    /// <summary>Gets the full path of a file made from Poly Haven images with DirectXTex.</summary>
    public static string PolyHaven(string fileName) => Path.Combine(TestFilesRoot, "PolyHaven", fileName);

    /// <summary>Gets the full path of a file from PngSuite.</summary>
    public static string PngSuite(string fileName) => Path.Combine(TestFilesRoot, "PngSuite", fileName);

    /// <summary>Gets the names of every image in PngSuite.</summary>
    public static IEnumerable<string> PngSuiteNames() =>
        Directory.EnumerateFiles(Path.Combine(TestFilesRoot, "PngSuite"), "*.png").Select(f => Path.GetFileName(f));

    /// <summary>Returns the directory holding this source file, as the compiler recorded it.</summary>
    private static string SourceDirectory([CallerFilePath] string thisFile = "") => Path.GetDirectoryName(thisFile)!;
}
