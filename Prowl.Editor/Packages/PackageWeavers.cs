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

    /// <summary>Every weaver command for a compile, packages in folder order. Editor-only packages count only for an editor assembly.</summary>
    public static IReadOnlyList<string[]> For(Project project, bool editorUnit)
    {
        if (!Directory.Exists(project.PackagesPath)) return [];

        JsonObject overrides = [];
        HashSet<string> editorOnly = new(StringComparer.OrdinalIgnoreCase);
        string manifestPath = Path.Combine(project.PackagesPath, "manifest.json");
        try
        {
            editorOnly = new(ProjectManifest.Load(manifestPath).EditorOnly, StringComparer.OrdinalIgnoreCase);
            if (File.Exists(manifestPath) && JsonNode.Parse(File.ReadAllText(manifestPath), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject root
                && root["weavers"] is JsonObject weavers)
                overrides = weavers;
        }
        catch (Exception ex) when (ex is JsonException or IOException) { }

        var result = new List<string[]>();
        foreach (string folder in project.PackageFolders())
        {
            string name = Path.GetFileName(folder);
            if (!editorUnit && editorOnly.Contains(name)) continue;

            JsonNode? list = overrides.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
            if (list == null && File.Exists(Path.Combine(folder, FileName)))
            {
                try { list = (JsonNode.Parse(File.ReadAllText(Path.Combine(folder, FileName))) as JsonObject)?["weavers"]; }
                catch (JsonException ex) { Runtime.Debug.LogWarning($"[Packages] {name}/{FileName} is not valid: {ex.Message}"); }
            }

            foreach (JsonNode? entry in list as JsonArray ?? [])
                if (entry?["run"] is JsonArray run && run.Select(a => (string?)a).OfType<string>().ToArray() is { Length: > 0 } command)
                    result.Add([.. command.Select(a => a.Replace("{package}", folder).Replace("{tools}", AppContext.BaseDirectory.TrimEnd('/', '\\')))]);
        }
        return result;
    }
}
