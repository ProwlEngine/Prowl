// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

using NuGet.Frameworks;

namespace Prowl.Ember.Weavers.MSBuild;

/// <summary>The props and targets NuGet would import for installed packages, and what can be read from them without MSBuild.</summary>
public static class PackageBuildFiles
{
    /// <summary>Where a NuGet package keeps the folders only MSBuild reads (build/, tools/, task folders), as the package has them.</summary>
    public const string Folder = ".nuget";

    /// <summary>
    /// A package's build/&lt;id&gt;.props and .targets, or those of buildTransitive/, at the root of the folder or in the framework
    /// folder nearest <paramref name="framework"/>. The id is the package folder's name.
    /// </summary>
    public static IReadOnlyList<string> Of(string packageFolder, string framework)
    {
        string id = Path.GetFileName(Path.TrimEndingDirectorySeparator(packageFolder));
        foreach (string kind in new[] { "buildTransitive", "build" })
        {
            string root = Path.Combine(packageFolder, Folder, kind);
            if (!Directory.Exists(root)) continue;
            string dir = NearestFramework(root, framework) ?? root;
            string[] files = [.. Directory.EnumerateFiles(dir).Where(f => Path.GetFileNameWithoutExtension(f).Equals(id, StringComparison.OrdinalIgnoreCase)
                && Path.GetExtension(f).ToLowerInvariant() is ".props" or ".targets").Order(StringComparer.Ordinal)];
            if (files.Length > 0) return files;
        }
        return [];
    }

    /// <summary>Every package's build files, props before targets, as MSBuild imports them around a project.</summary>
    public static IReadOnlyList<string> All(IEnumerable<string> packageFolders, string framework)
        => [.. packageFolders.SelectMany(f => Of(f, framework)).OrderBy(f => f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase))];

    private static string? NearestFramework(string root, string framework)
    {
        var folders = Directory.EnumerateDirectories(root)
            .Select(d => (Path: d, Framework: NuGetFramework.ParseFolder(Path.GetFileName(d))))
            .Where(f => !f.Framework.IsUnsupported).ToList();
        NuGetFramework? nearest = NuGetFrameworkUtility.GetNearest(folders.Select(f => f.Framework), NuGetFramework.ParseFolder(framework), f => f);
        return nearest == null ? null : folders.First(f => f.Framework.Equals(nearest)).Path;
    }

    /// <summary>
    /// The properties the files mark with CompilerVisibleProperty, with their values, as source generators read them through
    /// build_property.*. Only unconditional values and defaults guarded by '$(Name)' == '' count; <paramref name="seed"/> is
    /// what the project already defines, and all of it stays visible.
    /// </summary>
    public static Dictionary<string, string> CompilerVisibleProperties(IEnumerable<string> files, IReadOnlyDictionary<string, string> seed)
    {
        var values = new Dictionary<string, string>(seed, StringComparer.OrdinalIgnoreCase);
        var visible = new HashSet<string>(seed.Keys, StringComparer.OrdinalIgnoreCase);

        foreach (string file in files)
        {
            XDocument doc;
            try { doc = XDocument.Load(file); }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { continue; }

            foreach (XElement group in doc.Root?.Elements().Where(e => e.Attribute("Condition") == null) ?? [])
            {
                if (group.Name.LocalName == "PropertyGroup")
                {
                    foreach (XElement property in group.Elements())
                    {
                        string name = property.Name.LocalName;
                        string? condition = property.Attribute("Condition")?.Value;
                        if (condition != null && !(IsUnsetCheck(condition, name) && string.IsNullOrEmpty(values.GetValueOrDefault(name))))
                            continue;
                        values[name] = s_propertyRef.Replace(property.Value.Trim(), m => values.GetValueOrDefault(m.Groups[1].Value, ""));
                    }
                }
                else if (group.Name.LocalName == "ItemGroup")
                {
                    foreach (XElement item in group.Elements().Where(i => i.Name.LocalName == "CompilerVisibleProperty" && i.Attribute("Condition") == null))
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
}
