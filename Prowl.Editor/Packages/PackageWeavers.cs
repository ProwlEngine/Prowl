// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>
/// The commands that rewrite a compiled assembly (IL weavers), taken from the project's packages. Each package's commands come
/// from the "weavers" entry for it in Packages/manifest.json if there is one, else from the weavers.json in the package.
/// A command is a program and its arguments. {package} is the package folder, {tools} the folder the editor's own tools are
/// in, and {assembly} the file to rewrite in place. An empty list in the manifest switches a package's weavers off.
/// </summary>
public static class PackageWeavers
{
    public const string FileName = "weavers.json";

    /// <summary>
    /// Every weaver command for a compile, packages in folder order. Editor-only packages count only for an editor assembly.
    /// A manifest or weavers.json that can't be read, or an entry without a "run" list, goes in <paramref name="errors"/>.
    /// </summary>
    /// <param name="unitFolder">The folder of the assembly's definition, where its own FodyWeavers.xml may be.</param>
    /// <param name="defines">The assembly's preprocessor symbols, which Fody weavers read.</param>
    public static IReadOnlyList<string[]> For(Project project, bool editorUnit, List<string> errors, string? unitFolder = null, IEnumerable<string>? defines = null)
    {
        if (!Directory.Exists(project.PackagesPath)) return [];

        JsonObject overrides = [];
        HashSet<string> editorOnly = new(StringComparer.OrdinalIgnoreCase);
        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        try
        {
            editorOnly = new(ProjectManifest.Load(manifestPath).EditorOnly, StringComparer.OrdinalIgnoreCase);
            if (File.Exists(manifestPath) && JsonNode.Parse(File.ReadAllText(manifestPath), documentOptions: ProjectManifest.ReadOptions) is JsonObject root
                && root["weavers"] is JsonObject weavers)
                overrides = weavers;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            errors.Add($"Packages/manifest.json could not be read for its weavers: {ex.Message}");
        }

        var result = new List<string[]>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fody = new List<string>();
        int fodyAt = -1;
        foreach (string folder in project.PackageFolders())
        {
            string name = Path.GetFileName(folder);
            if (!editorUnit && editorOnly.Contains(name)) continue;

            JsonNode? list = overrides.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
            if (list == null && File.Exists(Path.Combine(folder, FileName)))
            {
                try { list = (JsonNode.Parse(File.ReadAllText(Path.Combine(folder, FileName))) as JsonObject)?["weavers"]; }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    errors.Add($"{name}/{FileName} could not be read: {ex.Message}");
                    continue;
                }
            }

            foreach (JsonNode? entry in list as JsonArray ?? [])
            {
                if (entry?["fody"] is JsonValue fv && fv.TryGetValue(out string? weaver))
                {
                    string path = weaver.Replace("{package}", folder);
                    if (fodyAt < 0) fodyAt = result.Count;
                    if (!fody.Any(f => Path.GetFileName(f).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase))) fody.Add(path);
                }
                else if (entry?["run"] is JsonArray { Count: > 0 } run && run.All(a => a is JsonValue v && v.TryGetValue(out string? _)))
                {
                    string[] command = [.. run.Select(a => ((string)a!).Replace("{package}", folder).Replace("{tools}", AppContext.BaseDirectory.TrimEnd('/', '\\')))];
                    // Files count by name, so one weaver shipped by two packages runs once.
                    if (seen.Add(string.Join('\0', command.Select(a => File.Exists(a) ? Path.GetFileName(a) : a))))
                        result.Add(command);
                }
                else
                    errors.Add($"A weaver of {name} in {FileName} or the manifest needs a \"run\" list of strings.");
            }
        }
        // Every Fody weaver runs in one pass, where the first one was listed, so FodyWeavers.xml can order and configure them.
        if (fody.Count > 0)
        {
            var command = new List<string> { "dotnet", Path.Combine(AppContext.BaseDirectory, "FodyWeaver", "Prowl.FodyWeaver.dll"), "{assembly}", "--solution", project.RootPath };
            command.AddRange(["--config", Path.Combine(project.RootPath, FodyConfig)]);
            if (unitFolder != null)
            {
                command.AddRange(["--project", unitFolder]);
                if (!Path.GetFullPath(unitFolder).Equals(Path.GetFullPath(project.RootPath), StringComparison.Ordinal))
                    command.AddRange(["--config", Path.Combine(unitFolder, FodyConfig)]);
            }
            foreach (string define in defines ?? []) command.AddRange(["--define", define]);
            result.Insert(fodyAt, [.. command, .. fody]);
        }
        return result;
    }

    /// <summary>Fody's configuration file: in the project folder for every assembly, or beside an assembly definition for that one.</summary>
    public const string FodyConfig = "FodyWeavers.xml";
}
