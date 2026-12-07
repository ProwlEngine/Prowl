// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>
/// What rewrites one compiled assembly, read from the packages as they are laid out: Fody weavers, run by the Fody package's
/// own task, and the MSBuild targets of packages that have targets of their own, run by the user's .NET SDK.
/// </summary>
public sealed record WeavePlan(
    string ProjectRoot, string UnitFolder, IReadOnlyList<string> Defines,
    string? FodyTask, IReadOnlyList<string> FodyWeavers,
    IReadOnlyList<string> MsBuildImports, IReadOnlyList<string> MsBuildPackages,
    IReadOnlyDictionary<string, string> GeneratorProperties)
{
    public bool IsEmpty => FodyWeavers.Count == 0 && MsBuildPackages.Count == 0;

    /// <summary>The files and settings the result depends on, so a change to any of them weaves again.</summary>
    public IEnumerable<string> Inputs => [.. FodyWeavers, .. MsBuildImports, .. FodyTask == null ? [] : new[] { FodyTask },
        Path.Combine(ProjectRoot, PackageWeavers.FodyConfig), Path.Combine(UnitFolder, PackageWeavers.FodyConfig), string.Join(';', Defines)];
}

public static class PackageWeavers
{
    /// <summary>Where a NuGet package keeps the folders only MSBuild reads (build/, tools/, task folders), as the package has them.</summary>
    public const string MsBuildFolder = ".nuget";

    /// <summary>Fody's configuration file: in the project folder for every assembly, or beside an assembly definition for that one.</summary>
    public const string FodyConfig = "FodyWeavers.xml";

    /// <summary>Where a package keeps its Fody weavers, whatever folder its nupkg had them in.</summary>
    public const string FodyWeaverFolder = ".tools/fody";

    private const string FodyPackage = "fody";

    /// <summary>Where the Fody package keeps the task .NET's MSBuild runs, newest layout first (Fody 6.9, then earlier).</summary>
    internal static readonly string[] FodyTaskPaths = ["tasks/netstandard2.0/FodyTasks.dll", "netstandardtask/Fody.dll"];

    /// <summary>
    /// The weave plan of an assembly. Editor-only packages count only for an editor assembly. A manifest that can't be read,
    /// a broken targets file, or a Fody weaver without the Fody package goes in <paramref name="errors"/>.
    /// </summary>
    public static WeavePlan For(Project project, bool editorUnit, List<string> errors, string? unitFolder = null, IEnumerable<string>? defines = null)
    {
        var fodyWeavers = new List<string>();
        var imports = new List<string>();
        var needsMsBuild = new List<string>();
        string? fodyTask = null;

        HashSet<string> editorOnly = [];
        try { editorOnly = ProjectManifest.LoadEditorOnly(Path.Combine(project.PackagesPath, "manifest.json")); }
        catch (InvalidOperationException ex) { errors.Add(ex.Message); }

        foreach (string folder in Directory.Exists(project.PackagesPath) ? project.PackageFolders() : [])
        {
            string name = Path.GetFileName(folder);
            if (name.Equals(FodyPackage, StringComparison.OrdinalIgnoreCase))
            {
                fodyTask = FodyTaskPaths.Select(p => Path.Combine(folder, MsBuildFolder, p)).FirstOrDefault(File.Exists) ?? fodyTask;
                continue;
            }
            if (!editorUnit && editorOnly.Contains(name)) continue;

            string weavers = Path.Combine(folder, FodyWeaverFolder);
            if (Directory.Exists(weavers))
                foreach (string dll in Directory.EnumerateFiles(weavers, "*.Fody.dll").Order(StringComparer.Ordinal))
                    if (!fodyWeavers.Any(w => Path.GetFileName(w).Equals(Path.GetFileName(dll), StringComparison.OrdinalIgnoreCase)))
                        fodyWeavers.Add(dll);

            foreach (string file in BuildFiles(folder, name))
            {
                imports.Add(file);
                try
                {
                    if (XDocument.Load(file).Descendants().Any(e => e.Name.LocalName is "Target" or "UsingTask") && !needsMsBuild.Contains(name))
                        needsMsBuild.Add(name);
                }
                catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{name}/{Path.GetRelativePath(folder, file).Replace('\\', '/')} could not be read: {ex.Message}");
                }
            }
        }

        if (fodyWeavers.Count > 0 && fodyTask == null)
            errors.Add($"{string.Join(", ", fodyWeavers.Select(Path.GetFileNameWithoutExtension))} needs the Fody package. Add nuget:Fody to the project.");

        // The props go first and the targets last, as MSBuild imports a package's files around a project.
        imports = [.. imports.OrderBy(f => f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))];
        return new WeavePlan(project.RootPath, unitFolder ?? project.RootPath, [.. defines ?? []], fodyTask, fodyWeavers, imports, needsMsBuild,
            GeneratorProperties(project, imports));
    }

    /// <summary>
    /// The properties the packages' props mark with CompilerVisibleProperty, as source generators read them through
    /// build_property.*. Read without MSBuild: only unconditional values and defaults guarded by '$(Name)' == '' count.
    /// </summary>
    private static Dictionary<string, string> GeneratorProperties(Project project, IEnumerable<string> imports)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProjectDir"] = Path.TrimEndingDirectorySeparator(project.RootPath) + Path.DirectorySeparatorChar,
            ["TargetFramework"] = NuGetFrameworks.ScriptFramework,
        };
        var visible = new HashSet<string>(values.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (string file in imports)
        {
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { continue; }

            foreach (XElement element in doc.Root?.Elements() ?? [])
            {
                if (element.Attribute("Condition") != null) continue;
                if (element.Name.LocalName == "PropertyGroup")
                {
                    foreach (XElement property in element.Elements())
                    {
                        string name = property.Name.LocalName;
                        string? condition = property.Attribute("Condition")?.Value;
                        if (condition != null && !(IsUnsetCheck(condition, name) && string.IsNullOrEmpty(values.GetValueOrDefault(name))))
                            continue;
                        values[name] = s_propertyRef.Replace(property.Value.Trim(), m => values.GetValueOrDefault(m.Groups[1].Value, ""));
                    }
                }
                else if (element.Name.LocalName == "ItemGroup")
                {
                    foreach (XElement item in element.Elements().Where(i => i.Name.LocalName == "CompilerVisibleProperty" && i.Attribute("Condition") == null))
                        foreach (string name in (item.Attribute("Include")?.Value ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            visible.Add(name);
                }
            }
        }
        return visible.ToDictionary(n => n, n => values.GetValueOrDefault(n, ""), StringComparer.OrdinalIgnoreCase);
    }

    private static readonly Regex s_propertyRef = new(@"\$\(([A-Za-z_][\w.-]*)\)");

    private static bool IsUnsetCheck(string condition, string name)
        => Regex.IsMatch(condition, $@"^\s*'\$\({Regex.Escape(name)}\)'\s*==\s*''\s*$", RegexOptions.IgnoreCase);

    // The files NuGet imports for a package: build/<id>.props and .targets, or those of buildTransitive/, at the root of the
    // folder or in the framework folder that suits scripts best.
    private static IEnumerable<string> BuildFiles(string folder, string id)
    {
        foreach (string kind in new[] { "buildTransitive", "build" })
        {
            string root = Path.Combine(folder, MsBuildFolder, kind);
            if (!Directory.Exists(root)) continue;
            string? tfm = NuGetFrameworks.BestMatch([.. Directory.EnumerateDirectories(root).Select(Path.GetFileName).OfType<string>()], NuGetFrameworks.ScriptFramework);
            string dir = tfm != null ? Path.Combine(root, tfm) : root;
            string[] files = [.. Directory.EnumerateFiles(dir).Where(f => Path.GetFileNameWithoutExtension(f).Equals(id, StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(f).ToLowerInvariant() is ".props" or ".targets").Order(StringComparer.Ordinal)];
            if (files.Length > 0) return files;
        }
        return [];
    }
}
