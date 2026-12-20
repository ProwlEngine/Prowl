// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// The assemblies beside the editor that a player never has: those Prowl.Runtime doesn't reach, such as Prowl.Editor
/// itself and the libraries only the editor uses. Game assemblies don't compile against them.
/// </summary>
internal static class EditorOnlyAssemblies
{
    private static readonly Lazy<Dictionary<string, string>> s_all = new(Find);
    private static readonly Lazy<(Dictionary<string, string> Namespaces, Dictionary<string, string> Types)> s_index = new(Index);

    public static bool Contains(string name) => s_all.Value.ContainsKey(name);

    // By name, with the path of each.
    private static Dictionary<string, string> Find()
    {
        string engineDir = Path.GetDirectoryName(typeof(EditorOnlyAssemblies).Assembly.Location)!;
        string runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
        bool selfContained = Path.GetFullPath(runtimeDir).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(engineDir).TrimEnd(Path.DirectorySeparatorChar);

        var loaded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            loaded.TryAdd(Path.GetFileNameWithoutExtension(path), path);

        var runtime = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>([typeof(Runtime.Application).Assembly.GetName().Name!, typeof(Ember.IReloadAware).Assembly.GetName().Name!]);
        while (pending.TryPop(out string? name))
        {
            if (!runtime.Add(name) || !loaded.TryGetValue(name, out string? path)) continue;
            foreach (string reference in References(path)) pending.Push(reference);
        }

        bool Beside(string name) => loaded.TryGetValue(name, out string? path) && IsUnder(path, engineDir) && !(selfContained && ScriptCompiler.IsFrameworkAssembly(name));

        // An extension of the runtime, such as a runtime package's assembly, needs nothing more than a player has.
        string runtimeName = typeof(Runtime.Application).Assembly.GetName().Name!;
        var candidates = loaded.Keys.Where(n => !runtime.Contains(n) && Beside(n)).ToDictionary(n => n, n => References(loaded[n]).ToArray(), StringComparer.OrdinalIgnoreCase);
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach ((string name, string[] references) in candidates)
                if (!runtime.Contains(name) && references.Contains(runtimeName) && references.All(r => runtime.Contains(r) || !Beside(r)))
                    grew |= runtime.Add(name);
        }

        return loaded.Where(a => !runtime.Contains(a.Key) && Beside(a.Key)).ToDictionary(a => a.Key, a => a.Value, StringComparer.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> References(string path)
    {
        try
        {
            using var pe = new PEReader(File.OpenRead(path));
            if (!pe.HasMetadata) return [];
            MetadataReader metadata = pe.GetMetadataReader();
            return [.. metadata.AssemblyReferences.Select(h => metadata.GetString(metadata.GetAssemblyReference(h).Name))];
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException) { return []; }
    }

    private static bool IsUnder(string path, string dir)
        => Path.GetFullPath(path).StartsWith(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // The public namespaces and types of each, built only once a game assembly fails to compile.
    private static (Dictionary<string, string>, Dictionary<string, string>) Index()
    {
        var namespaces = new Dictionary<string, string>(StringComparer.Ordinal);
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string assembly, string path) in s_all.Value.OrderBy(a => a.Key == "Prowl.Editor" ? 0 : 1))
        {
            try
            {
                using var pe = new PEReader(File.OpenRead(path));
                if (!pe.HasMetadata) continue;
                MetadataReader metadata = pe.GetMetadataReader();
                foreach (TypeDefinitionHandle handle in metadata.TypeDefinitions)
                {
                    TypeDefinition type = metadata.GetTypeDefinition(handle);
                    if ((type.Attributes & TypeAttributes.VisibilityMask) != TypeAttributes.Public) continue;
                    string ns = metadata.GetString(type.Namespace);
                    string name = metadata.GetString(type.Name).Split('`')[0];
                    types.TryAdd(ns.Length > 0 ? ns + "." + name : name, assembly);
                    for (string part = ns; part.Length > 0; part = part.Contains('.') ? part[..part.LastIndexOf('.')] : "")
                        namespaces.TryAdd(part, assembly);
                }
            }
            catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException) { }
        }
        return (namespaces, types);
    }

    /// <summary>What to tell a game assembly that failed to find a name only the editor has, or null.</summary>
    public static string? Hint(Diagnostic d, ScriptCompiler.CompilationUnit unit)
    {
        if (unit.IsEditorOnly || d.Id is not ("CS0103" or "CS0234" or "CS0246") || d.Location.SourceTree is not { } tree) return null;
        string text = tree.GetText().ToString();
        int start = d.Location.SourceSpan.Start, end = d.Location.SourceSpan.End;
        while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '.')) start--;
        string full = string.Concat(text[start..end].Where(c => !char.IsWhiteSpace(c))).Split('<')[0].Trim('.');
        if (full.Length == 0) return null;

        (Dictionary<string, string> namespaces, Dictionary<string, string> types) = s_index.Value;
        string? assembly = namespaces.GetValueOrDefault(full) ?? types.GetValueOrDefault(full);
        if (assembly == null && !full.Contains('.'))
            foreach (UsingDirectiveSyntax directive in tree.GetRoot().DescendantNodes().OfType<UsingDirectiveSyntax>())
                if (directive.Name != null && types.TryGetValue(directive.Name.ToString() + "." + full, out assembly)) break;
        if (assembly == null) return null;

        string install = assembly == "Prowl.Editor" ? "" : $", or install the package that has {assembly} so the player has it too";
        return $"'{full}' is in {assembly}, which only the editor has and game scripts can't use. "
            + $"Move this script into an Editor/ folder or an assembly with an editor-only asmdef{install}.";
    }
}
