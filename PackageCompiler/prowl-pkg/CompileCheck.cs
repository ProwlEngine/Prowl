// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

/// <summary>Compiles the packages' assemblies against a build of the engine, as the editor would.</summary>
internal static class CompileCheck
{
    public static List<string> Run(PackageRepo repo, IReadOnlyList<string> references, bool editor)
    {
        var errors = new List<string>();
        MetadataReference[] engine = [.. references.Select(r => MetadataReference.CreateFromFile(r))];

        var left = new List<(string File, AssemblyDefinition Definition)>();
        foreach (RepoPackage package in repo.Packages())
            foreach (string file in Files(package.Folder, "*.asmdef"))
                if (AssemblyDefinition.ReadFromFile(file) is var definition && (editor || !definition.IsEditorOnly))
                    left.Add((file, definition));

        var built = new Dictionary<string, MetadataReference>(StringComparer.OrdinalIgnoreCase);
        string[] folders = [.. left.Select(a => Path.GetDirectoryName(a.File)!)];
        while (left.Count > 0)
        {
            // Those whose references are built. Verify reports a reference nothing holds.
            var ready = left.Where(a => !a.Definition.References.Any(r => left.Any(o => o.File != a.File && o.Definition.Name.Equals(r, StringComparison.OrdinalIgnoreCase)))).ToList();
            if (ready.Count == 0)
            {
                errors.Add($"Assemblies reference each other: {string.Join(", ", left.Select(a => a.Definition.Name))}.");
                break;
            }

            foreach (var (file, definition) in ready)
            {
                string folder = Path.GetDirectoryName(file)!;
                var parse = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: editor && definition.IsEditorOnly ? ["PROWL", "PROWL_EDITOR"] : ["PROWL"]);
                IEnumerable<SyntaxTree> sources = Files(folder, "*.cs")
                    .Where(f => !f.StartsWith(Path.Combine(folder, "Embedded") + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .Where(f => !folders.Any(o => o.Length > folder.Length && f.StartsWith(o + Path.DirectorySeparatorChar, StringComparison.Ordinal)))
                    .Select(f => CSharpSyntaxTree.ParseText(SourceText.From(File.ReadAllText(f), Encoding.UTF8), parse, f));
                var compilation = CSharpCompilation.Create(definition.Name, sources,
                    [.. engine, .. definition.References.Where(built.ContainsKey).Select(r => built[r])],
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: definition.AllowUnsafeCode));
                using var image = new MemoryStream();
                errors.AddRange(compilation.Emit(image).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
                // A broken one gives its dependents nothing to reference, and its own errors are enough.
                if (image.Length > 0) built[definition.Name] = MetadataReference.CreateFromImage(image.ToArray());
            }
            left.RemoveAll(ready.Contains);
        }
        return errors;
    }

    private static IEnumerable<string> Files(string folder, string pattern)
        => Directory.EnumerateFiles(folder, pattern, SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(folder, f).Replace('\\', '/').Split('/').Any(p => p.StartsWith('.') || p is "bin" or "obj"))
            .Order(StringComparer.Ordinal);
}
