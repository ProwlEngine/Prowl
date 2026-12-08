// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Prowl.Editor.Projects;
using Prowl.Ember.Weavers;
using Prowl.Ember.Weavers.Fody;
using Prowl.Ember.Weavers.MSBuild;

namespace Prowl.Editor.Packages;

/// <summary>What rewrites one compiled assembly: the weavers to run, what they see, and the files that change their result.</summary>
public sealed record WeaveSetup(WeaveTarget Target, IReadOnlyList<IWeaver> Weavers, IReadOnlyList<string> Inputs);

public static class PackageWeavers
{
    /// <summary>Where a package keeps its own weaver assemblies, as the weavers/ folder of a nupkg.</summary>
    public const string Folder = "Weavers";

    /// <summary>
    /// The weave setup of an assembly: the weavers in its packages' Weavers folders, then Fody's and MSBuild's, which act only
    /// on packages laid out for them. Editor-only packages count only for an editor assembly. A manifest that can't be read or
    /// a weaver assembly that can't be loaded goes in <paramref name="errors"/>.
    /// </summary>
    public static WeaveSetup For(Project project, string assemblyName, bool editorUnit, List<string> errors,
        string? unitFolder = null, IEnumerable<string>? defines = null, bool player = false)
    {
        HashSet<string> editorOnly = [];
        try { editorOnly = ProjectManifest.LoadEditorOnly(Path.Combine(project.PackagesPath, "manifest.json")); }
        catch (InvalidOperationException ex) { errors.Add(ex.Message); }

        List<string> folders = Directory.Exists(project.PackagesPath)
            ? [.. project.PackageFolders().Where(f => editorUnit || !editorOnly.Contains(Path.GetFileName(f)))]
            : [];

        var seed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProjectDir"] = Path.TrimEndingDirectorySeparator(project.RootPath) + Path.DirectorySeparatorChar,
            ["TargetFramework"] = NuGetFrameworks.ScriptFramework,
            ["RootNamespace"] = assemblyName,
        };
        var target = new WeaveTarget
        {
            AssemblyName = assemblyName,
            ProjectRoot = project.RootPath,
            UnitFolder = unitFolder ?? project.RootPath,
            PackageFolders = folders,
            Defines = [.. defines ?? []],
            Properties = PackageBuildFiles.CompilerVisibleProperties(PackageBuildFiles.All(folders, NuGetFrameworks.ScriptFramework), seed),
            IsEditor = !player,
        };

        var weavers = new List<IWeaver>();
        var files = new List<string>();
        var diagnostics = new List<WeaveDiagnostic>();
        // The same weaver shipped by two packages runs once, the first package's, as analyzers do: the same assembly name,
        // not the same file name, which two different weavers can share. Every file counts as an input all the same.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in folders)
        {
            string dir = Path.Combine(folder, Folder);
            if (!Directory.Exists(dir)) continue;
            foreach (string dll in Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
            {
                files.Add(dll);
                if (!names.Add(PackageAnalyzers.AssemblyNameOf(dll))) continue;
                weavers.AddRange(WeaverLoader.Load(dll, diagnostics));
            }
        }
        errors.AddRange(diagnostics.Where(d => d.IsError).Select(d => d.ToString()));
        weavers.Add(new FodyWeaver());
        weavers.Add(new MSBuildWeaver());

        return new WeaveSetup(target, weavers, [.. files, .. WeavePipeline.Inputs(target, weavers), string.Join(';', target.Defines)]);
    }
}
