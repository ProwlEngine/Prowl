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
    /// on packages laid out for them. Editor-only packages count only for an editor assembly. A weaver assembly that can't be
    /// loaded goes in <paramref name="errors"/>. The same weaver type in two packages runs once, the first package's.
    /// </summary>
    public static WeaveSetup For(Project project, EditorOnlyPackages editorOnly, string assemblyName, bool editorUnit, List<string> errors,
        string? unitFolder = null, IEnumerable<string>? defines = null, bool player = false, Action<string>? warn = null)
    {
        List<string> folders = [.. project.PackageFolders().Where(f => editorUnit || !editorOnly.Contains(Path.GetFileName(f)))];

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

        var diagnostics = new List<WeaveDiagnostic>();
        List<string> files = [.. folders.Select(f => Path.Combine(f, Folder)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))];
        // A type name alone (Fody's ModuleWeaver) or an assembly name alone is shared by different weavers.
        List<IWeaver> weavers = [.. SameAssembly.FirstOfEach(files.SelectMany(dll => WeaverLoader.Load(dll, diagnostics).Select(w => (Dll: dll, Weaver: w))),
            l => $"{l.Weaver.GetType().Assembly.GetName().Name}|{l.Weaver.GetType().FullName}", l => l.Dll,
            (kept, dropped) => warn?.Invoke(SameAssembly.Warning(kept.Dll, dropped.Dll))).Select(l => l.Weaver)];
        errors.AddRange(diagnostics.Where(d => d.IsError).Select(d => d.ToString()));
        weavers.Add(new FodyWeaver());
        weavers.Add(new MSBuildWeaver());

        return new WeaveSetup(target, weavers, [.. files, .. WeavePipeline.Inputs(target, weavers), string.Join(';', target.Defines)]);
    }
}
