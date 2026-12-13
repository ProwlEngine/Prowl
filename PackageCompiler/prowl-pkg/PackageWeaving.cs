// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;

using Prowl.Ember.Weavers;

namespace Prowl.Editor.Packages;

/// <summary>
/// Runs the packages' native weavers (each package's Weavers folder) over an assembly, as the editor does for the
/// assemblies it compiles from source, so a precompiled package matches one compiled in a project.
/// </summary>
internal static class PackageWeaving
{
    public const string Folder = "Weavers";

    /// <summary>The weavers of every package in the repository; editor-only packages only weave editor assemblies.</summary>
    public static List<IWeaver> Load(PackageRepo repo, bool editorUnit, List<string> errors)
    {
        var diagnostics = new List<WeaveDiagnostic>();
        var weavers = new List<IWeaver>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (RepoPackage package in repo.Packages())
        {
            if (package.Info.IsEditorOnly && !editorUnit) continue;
            string folder = Path.Combine(package.Folder, Folder);
            if (!Directory.Exists(folder)) continue;

            foreach (string dll in Directory.EnumerateFiles(folder, "*.dll", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
                foreach (IWeaver weaver in WeaverLoader.Load(dll, diagnostics))
                    if (seen.Add(weaver.GetType().AssemblyQualifiedName ?? weaver.GetType().FullName!))
                        weavers.Add(weaver);
        }

        errors.AddRange(diagnostics.Where(d => d.IsError).Select(d => d.ToString()));
        return weavers;
    }

    private static readonly Dictionary<string, string> s_hostAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private static bool s_resolving;

    /// <summary>
    /// Weavers may use engine types the editor has loaded. This tool has not, so they load from the compile's references,
    /// taking the implementation beside a reference assembly (obj/ref/X.dll is obj/X.dll), which can't run.
    /// </summary>
    private static void ProvideHostAssemblies(IEnumerable<string> references)
    {
        foreach (string reference in references)
        {
            string name = Path.GetFileNameWithoutExtension(reference);
            string? folder = Path.GetDirectoryName(reference);
            string implementation = folder != null && Path.GetFileName(folder) == "ref"
                ? Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(reference))
                : reference;
            if (File.Exists(implementation)) s_hostAssemblies.TryAdd(name, implementation);
        }

        if (s_resolving) return;
        s_resolving = true;
        AssemblyLoadContext.Default.Resolving += (context, name) =>
            name.Name != null && s_hostAssemblies.TryGetValue(name.Name, out string? path) ? context.LoadFromAssemblyPath(path) : null;
    }

    /// <summary>The woven image, or null with the reasons in <paramref name="errors"/>.</summary>
    public static byte[]? Weave(byte[] image, WeaveTarget target, IReadOnlyList<IWeaver> weavers, List<string> errors)
    {
        if (weavers.Count == 0) return image;

        ProvideHostAssemblies(target.References);

        WeaveResult result = WeavePipeline.Run(image, target, weavers);
        errors.AddRange(result.Diagnostics.Where(d => d.IsError).Select(d => d.ToString()));
        foreach (WeaveDiagnostic warning in result.Diagnostics.Where(d => !d.IsError))
            Console.WriteLine($"warning: {warning}");
        return result.Success ? result.Image : null;
    }

    /// <summary>Weaves an assembly file in place with the repository's weavers.</summary>
    public static List<string> WeaveFile(PackageRepo repo, string assembly, IReadOnlyList<string> references, string unitFolder, bool editor)
    {
        var errors = new List<string>();
        List<IWeaver> weavers = Load(repo, editor, errors);
        if (errors.Count > 0 || weavers.Count == 0) return errors;

        var target = new WeaveTarget
        {
            AssemblyName = Path.GetFileNameWithoutExtension(assembly),
            ProjectRoot = repo.Root,
            UnitFolder = unitFolder,
            References = references,
            IsEditor = editor,
        };

        byte[]? woven = Weave(File.ReadAllBytes(assembly), target, weavers, errors);
        if (woven != null) File.WriteAllBytes(assembly, woven);
        return errors;
    }
}
