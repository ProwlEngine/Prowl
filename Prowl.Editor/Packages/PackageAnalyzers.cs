// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

public static class PackageAnalyzers
{
    public static IReadOnlyList<string> For(Project project, EditorOnlyPackages editorOnly, bool editorUnit, Action<string>? warn = null)
    {
        HashSet<string> libraries = BroughtIn(project);
        IEnumerable<string> files = Folders(project, editorOnly, editorUnit)
            .Where(f => !libraries.Contains(Path.GetFileName(f)))
            .Select(f => Path.Combine(f, "Analyzers"))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal));
        return SameAssembly.FirstOfEach(files, SameAssembly.NameOf, f => f, (kept, dropped) => warn?.Invoke(SameAssembly.Warning(kept, dropped)));
    }

    // NuGet libraries only another package asked for. Their analyzers are for building those libraries, not for scripts,
    // as with Roslyn's own, so only what the project itself depends on is applied.
    private static HashSet<string> BroughtIn(Project project)
    {
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            ProjectManifest manifest = ProjectManifest.Load(Path.Combine(project.PackagesPath, "manifest.json"));
            foreach (string folder in project.PackageFolders())
                if (PackageDescriptor.TryRead(folder, out _) is { } descriptor)
                    foreach ((string name, PackageDependency dependency) in descriptor.Dependencies)
                        if (dependency.Source.StartsWith("nuget:", StringComparison.Ordinal) && !manifest.Dependencies.ContainsKey(name)) libraries.Add(name);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        return libraries;
    }

    public static Dictionary<string, string> BuildProperties(Project project, EditorOnlyPackages editorOnly, string assemblyName, bool editorUnit)
    {
        var seed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProjectDir"] = Path.TrimEndingDirectorySeparator(project.RootPath) + Path.DirectorySeparatorChar,
            ["TargetFramework"] = NuGetFrameworks.ScriptFramework,
            ["RootNamespace"] = assemblyName,
        };
        return PackageBuildFiles.CompilerVisibleProperties(PackageBuildFiles.All(Folders(project, editorOnly, editorUnit), NuGetFrameworks.ScriptFramework), seed);
    }

    internal static List<string> Folders(Project project, EditorOnlyPackages editorOnly, bool editorUnit)
        => [.. project.PackageFolders().Where(f => editorUnit || !editorOnly.Contains(Path.GetFileName(f)))];
}
