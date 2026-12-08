// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Prowl.Editor.Projects;
using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

/// <summary>The analyzer and source generator assemblies that installed packages bring to a compile.</summary>
public static class PackageAnalyzers
{
    /// <summary>
    /// Every analyzer file in the project's packages, one per assembly name. Editor-only packages count only for an editor
    /// assembly.
    /// </summary>
    public static IReadOnlyList<string> For(Project project, EditorOnlyPackages editorOnly, bool editorUnit, Action<string>? warn = null)
    {
        IEnumerable<string> files = project.PackageFolders()
            .Where(f => editorUnit || !editorOnly.Contains(Path.GetFileName(f)))
            .Select(f => Path.Combine(f, "Analyzers"))
            .Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal));
        return SameAssembly.FirstOfEach(files, SameAssembly.NameOf, f => f, (kept, dropped) => warn?.Invoke(SameAssembly.Warning(kept, dropped)));
    }
}
