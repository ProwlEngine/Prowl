// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

using Prowl.Editor.Projects.Scripting;

namespace Prowl.Editor.Packages;

/// <summary>The checks on a package that compiling it does not make.</summary>
public static class Verifier
{
    public static List<string> Verify(PackageRepo repo, bool strict, IReadOnlyCollection<string>? only = null)
    {
        var errors = new List<string>();
        IReadOnlyList<RepoPackage> packages = repo.Packages();
        var byName = packages.ToDictionary(p => p.Info.Name, StringComparer.OrdinalIgnoreCase);
        string engine = repo.EngineVersion();

        // Asmdef name to the package holding it, for layering across packages.
        var asmdefs = packages
            .SelectMany(p => Asmdefs(p).Select(a => (Package: p, a.File, a.Definition)))
            .ToList();
        var owners = new Dictionary<string, (RepoPackage Package, AssemblyDefinition Definition)>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in asmdefs)
            if (!owners.TryAdd(a.Definition.Name, (a.Package, a.Definition)))
                errors.Add($"{a.Package.Info.Name}: the assembly name {a.Definition.Name} is used twice.");

        var versions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (RepoPackage p in packages.Where(p => only == null || only.Contains(p.Info.Name)))
        {
            PackageInfo info = p.Info;
            void Fail(string message) => errors.Add($"{info.Name}: {message}");

            if (info.Name != Path.GetFileName(p.Folder)) Fail($"the folder is named {Path.GetFileName(p.Folder)}.");
            if (info.Hotfix is { } hotfix)
            {
                if (PackageInfo.EngineOfHotfix(hotfix) is not { } fixes) Fail($"the hotfix '{hotfix}' is not the engine version and another number, as in {engine}.1.");
                else if (fixes > PackageVersion.ParseOrNull(engine)!.Value) Fail($"the hotfix {hotfix} is for a newer engine than {engine}.");
            }
            if (!SemRange.TryParse(info.Engine, out _)) Fail($"prowl.engine '{info.Engine}' is not a version range.");
            else if (!SemRange.Allows(info.Engine, engine)) Fail($"prowl.engine '{info.Engine}' leaves out this engine, {engine}.");
            if (info.Kind is not (PackageInfo.RuntimeKind or PackageInfo.EditorKind)) Fail($"unknown prowl.kind '{info.Kind}'.");

            foreach (string dependency in info.Dependencies.Where(d => d.Value.StartsWith("prowl:", StringComparison.Ordinal)).Select(d => d.Key))
            {
                if (!byName.TryGetValue(dependency, out RepoPackage? target)) Fail($"depends on {dependency}, which is not in the repository.");
                else if (!info.IsEditorOnly && target.Info.IsEditorOnly) Fail($"is a runtime package and depends on the editor package {dependency}.");
                else if (Reaches(byName, dependency, info.Name)) Fail($"depends on {dependency}, which depends back on it.");
            }

            List<LibraryReference> libraries = [.. PackageLibraries.References(p)];
            foreach ((string id, string? version) in info.NuGet)
            {
                if (!info.Dependencies.ContainsKey(id.ToLowerInvariant())) Fail($"the dependency on nuget:{id} must be named {id.ToLowerInvariant()}.");
                if (libraries.Find(l => l.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is not { } library) Fail($"depends on nuget:{id}, which no .build project references.");
                else if (library.Project == null && library.Version != version) Fail($"depends on nuget:{id} {version}, and its .build project references {library.Version}.");
            }
            foreach (LibraryReference library in libraries)
            {
                if (!info.NuGet.ContainsKey(library.Id)) Fail($"a .build project references {library.Id}, which package.json does not depend on.");
                if (library.Project != null) continue;
                if (library.Id.StartsWith("Prowl.", StringComparison.OrdinalIgnoreCase)) Fail($"reference the project of {library.Id} in Anthology/, not its NuGet package.");
                if (library.Version == null) Fail($"the .build project's reference to {library.Id} needs a version.");
                if (!versions.TryAdd(library.Id, library.Version!) && versions[library.Id] != library.Version) Fail($"uses {library.Id} {library.Version}, and another package {versions[library.Id]}.");
            }

            foreach (var (_, file, definition) in asmdefs.Where(a => a.Package == p))
            {
                string relative = Path.GetRelativePath(p.Folder, file).Replace('\\', '/');
                if (relative.StartsWith("Editor/", StringComparison.Ordinal) && !definition.IsEditorOnly)
                    Fail($"{relative} must set IncludePlatforms: [Editor].");
                foreach (string required in definition.Requires.Where(r => !byName.ContainsKey(r)))
                    Fail($"{relative} requires {required}, which is not in the repository.");
                foreach (string define in definition.DefineConstraints.Where(d => d.TrimStart('!').StartsWith("PACKAGE_", StringComparison.Ordinal)))
                    Fail($"{relative} names {define} in defineConstraints. List the package in requires instead.");

                foreach (string reference in definition.References)
                {
                    if (!owners.TryGetValue(reference, out var owner)) { Fail($"{relative} references {reference}, which no package holds."); continue; }
                    if (owner.Package != p && !info.Dependencies.ContainsKey(owner.Package.Info.Name)
                        && !definition.Requires.Contains(owner.Package.Info.Name, StringComparer.OrdinalIgnoreCase))
                        Fail($"{relative} references {reference} without depending on {owner.Package.Info.Name} or listing it in requires.");
                    if (!definition.IsEditorOnly && !info.IsEditorOnly && owner.Definition.IsEditorOnly)
                        Fail($"{relative} is a runtime assembly and references the editor assembly {reference}.");
                }
            }

            foreach ((string file, int line, string symbol) in ConditionalSymbols(p))
                Fail($"{file}:{line} tests {symbol}. {Instead(symbol)}");

            if (Packer.Pack(p).ArchiveHash != Packer.Pack(p).ArchiveHash) Fail("two packs of it differ.");

            string tag = PackageRepo.TagOf(info);
            if (strict && repo.Commit(tag) != null && !repo.MatchesTag(p, tag))
                Fail($"changed since {tag} was released. Bump the engine version, or set a new hotfix on that release's branch.");
        }

        var defaults = repo.Defaults();
        foreach (string name in defaults.Keys.Where(n => !byName.ContainsKey(n)))
            errors.Add($"defaults.json names {name}, which is not in the repository.");
        foreach (string name in defaults.Keys.Where(byName.ContainsKey))
            foreach (string dependency in byName[name].Info.Dependencies.Where(d => d.Value.StartsWith("prowl:", StringComparison.Ordinal)).Select(d => d.Key))
                if (!defaults.ContainsKey(dependency))
                    errors.Add($"defaults.json lists {name} but not {dependency}, which it depends on.");

        // Source and NuGet runtime builds take their package list from this file.
        var listed = XDocument.Load(Path.Combine(repo.PackagesPath, "Prowl.Packages.props"))
            .Descendants("_ProwlSource").Select(e => (string?)e.Attribute("Include") ?? "");
        var runtime = defaults.Keys.Where(n => byName.TryGetValue(n, out RepoPackage? p) && !p.Info.IsEditorOnly);
        if (!listed.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(runtime))
            errors.Add("Prowl.Packages.props does not list the runtime packages of defaults.json.");

        return errors;
    }

    // The editor's bundle compiles a package once for the editor and every player, so its code can't test what differs between them.
    private static IEnumerable<(string File, int Line, string Symbol)> ConditionalSymbols(RepoPackage package)
    {
        foreach (string file in Directory.EnumerateFiles(package.Folder, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            string relative = Path.GetRelativePath(package.Folder, file).Replace('\\', '/');
            if (relative.Split('/').Any(s => s.StartsWith('.'))) continue;
            string[] lines = File.ReadAllLines(file);
            for (int i = 0; i < lines.Length; i++)
                if (s_conditional.Match(lines[i]) is { Success: true } directive)
                    foreach (System.Text.RegularExpressions.Match symbol in s_symbol.Matches(directive.Groups[1].Value))
                        yield return (relative, i + 1, symbol.Value);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex s_conditional = new(@"^\s*#\s*(?:if|elif)\b(.*)$");
    private static readonly System.Text.RegularExpressions.Regex s_symbol = new(@"\b(?:PROWL|PACKAGE)_[A-Za-z0-9_]+\b");

    private static string Instead(string symbol) => symbol switch
    {
        "PROWL_EDITOR" => "Put editor-only code in its own asmdef under Editor/, with includePlatforms: [Editor].",
        _ when symbol.StartsWith("PACKAGE_", StringComparison.Ordinal) => "Put code that needs another package in a bridge asmdef that lists it in requires.",
        _ => "Packages are compiled once for every platform. Check at run time instead, such as with OperatingSystem.IsWindows().",
    };

    private static IEnumerable<(string File, AssemblyDefinition Definition)> Asmdefs(RepoPackage package)
        => Directory.EnumerateFiles(package.Folder, "*.asmdef", SearchOption.AllDirectories)
            .Select(f => (f, AssemblyDefinition.ReadFromFile(f)));

    private static bool Reaches(Dictionary<string, RepoPackage> packages, string from, string to, HashSet<string>? seen = null)
        => from.Equals(to, StringComparison.OrdinalIgnoreCase)
            || (seen ??= []).Add(from) && packages.TryGetValue(from, out RepoPackage? p) && p.Info.Dependencies.Keys.Any(d => Reaches(packages, d, to, seen));
}
