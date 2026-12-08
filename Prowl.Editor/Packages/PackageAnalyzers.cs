// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>The analyzer and source generator assemblies that installed packages bring to a compile.</summary>
public static class PackageAnalyzers
{
    /// <summary>
    /// Every analyzer file in the project's packages, one per assembly name. Editor-only packages count only for an editor
    /// assembly. Throws InvalidOperationException when the manifest can't be read.
    /// </summary>
    public static IReadOnlyList<string> For(Project project, bool editorUnit)
    {
        if (!Directory.Exists(project.PackagesPath)) return [];

        HashSet<string> editorOnly = ProjectManifest.LoadEditorOnly(Path.Combine(project.PackagesPath, "manifest.json"));

        var result = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in project.PackageFolders())
        {
            if (!editorUnit && editorOnly.Contains(Path.GetFileName(folder))) continue;
            string analyzers = Path.Combine(folder, "Analyzers");
            if (!Directory.Exists(analyzers)) continue;
            foreach (string file in Directory.EnumerateFiles(analyzers, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
                if (names.Add(AssemblyNameOf(file))) result.Add(file);
        }
        return result;
    }

    internal static string AssemblyNameOf(string file)
    {
        try { return AssemblyName.GetAssemblyName(file).Name ?? Path.GetFileNameWithoutExtension(file); }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            return Path.GetFileNameWithoutExtension(file);
        }
    }
}
