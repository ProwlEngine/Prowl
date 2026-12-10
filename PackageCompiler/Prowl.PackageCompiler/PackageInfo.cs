// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prowl.Editor.Packages;

/// <summary>The parts of a package.json the package tools need.</summary>
public sealed record PackageInfo(string Name, string Version, string Kind, string? Engine, IReadOnlyDictionary<string, string> Dependencies, string? NuGetId = null)
{
    public const string RuntimeKind = "runtime";
    public const string EditorKind = "editor";

    public bool IsEditorOnly => Kind == EditorKind;

    public static PackageInfo Read(string folder) => Parse(File.ReadAllText(Path.Combine(folder, "package.json")));

    public static PackageInfo Parse(string json)
    {
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        JsonObject root = JsonNode.Parse(json, documentOptions: options) as JsonObject
            ?? throw new JsonException("package.json must contain a JSON object.");

        var dependencies = new Dictionary<string, string>();
        if (root["dependencies"] is JsonObject deps)
            foreach ((string name, JsonNode? node) in deps)
                dependencies[name] = Text(node?["source"]) ?? "";

        return new PackageInfo(Text(root["name"]) ?? "", Text(root["version"]) ?? "",
            Text(root["prowl"]?["kind"]) ?? RuntimeKind, Text(root["prowl"]?["engine"]), dependencies, Text(root["prowl"]?["nuget"]));
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : null;
}
