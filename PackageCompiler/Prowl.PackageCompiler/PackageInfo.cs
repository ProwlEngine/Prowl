// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prowl.Editor.Packages;

/// <summary>The parts of a package.json the package tools need. DefaultRange is what its engine and package ranges are when it names none.</summary>
public sealed record PackageInfo(string Name, string Version, string Kind, string Engine, string DefaultRange, IReadOnlyDictionary<string, string> Dependencies, string? NuGetId = null, string? Hotfix = null)
{
    public const string RuntimeKind = "runtime";
    public const string EditorKind = "editor";

    public bool IsEditorOnly => Kind == EditorKind;

    public static PackageInfo Read(string folder, string engine) => Parse(File.ReadAllText(Path.Combine(folder, "package.json")), engine);

    /// <summary>A package of this repository, whose version and engine range follow the engine's version.</summary>
    public static PackageInfo Parse(string json, string engine)
    {
        JsonObject root = Object(json);

        var dependencies = new Dictionary<string, string>();
        if (root["dependencies"] is JsonObject deps)
            foreach ((string name, JsonNode? node) in deps)
                dependencies[name] = Text(node?["source"]) ?? "";

        string? hotfix = Text(root["hotfix"]);
        return new PackageInfo(Text(root["name"]) ?? "", hotfix != null && IsHotfixOf(hotfix, engine) ? hotfix : engine,
            Text(root["prowl"]?["kind"]) ?? RuntimeKind, Text(root["prowl"]?["engine"]) ?? RangeOf(engine), RangeOf(engine), dependencies, Text(root["prowl"]?["nuget"]), hotfix);
    }

    public static JsonObject Object(string json)
    {
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        return JsonNode.Parse(json, documentOptions: options) as JsonObject
            ?? throw new JsonException("package.json must contain a JSON object.");
    }

    public static bool IsHotfixOf(string hotfix, string engine)
        => hotfix.StartsWith(engine + ".", StringComparison.Ordinal);

    /// <summary>The engine version a hotfix is for, or null when it isn't a version with one more number.</summary>
    public static PackageVersion? EngineOfHotfix(string hotfix)
    {
        int dot = hotfix.LastIndexOf('.');
        return dot > 0 && int.TryParse(hotfix[(dot + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int n) && n > 0
            && hotfix.Split('-')[0].Split('.').Length == (hotfix.Contains('-') ? 3 : 4)
            ? PackageVersion.ParseOrNull(hotfix[..dot]) : null;
    }

    private static string RangeOf(string engine)
        => PackageVersion.TryParse(engine, out PackageVersion v) ? $">={engine} <{v.Major}.{v.Minor + 1}.0-0" : engine;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : null;
}
