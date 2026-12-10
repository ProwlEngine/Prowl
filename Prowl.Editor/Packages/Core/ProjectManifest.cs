// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Prowl.Editor.Packages;

/// <summary>Packages/manifest.json. Hand edited, so unknown properties are kept.</summary>
public sealed class ProjectManifest
{
    public SortedDictionary<string, PackageDependency> Dependencies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SortedSet<string> Editable { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SortedSet<string> EditorOnly { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default packages the user removed, which an engine update does not add back.</summary>
    public SortedSet<string> RemovedDefaults { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Default packages this project has been given or already had, so only newer ones are added.</summary>
    public SortedSet<string> OfferedDefaults { get; } = new(StringComparer.OrdinalIgnoreCase);

    private JsonObject _extra = [];

    internal static readonly JsonDocumentOptions s_readOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static ProjectManifest Load(string path) => Parse(File.Exists(path) ? File.ReadAllText(path) : null, path);

    public static ProjectManifest Parse(string? text, string path)
    {
        if (text == null) return new ProjectManifest();
        // A key written twice, as a merge can leave, throws ArgumentException.
        try { return Read(text, path); }
        catch (ArgumentException ex) { throw new JsonException($"'{path}' has a key written twice: {ex.Message}", ex); }
    }

    private static ProjectManifest Read(string text, string path)
    {
        var manifest = new ProjectManifest();
        if (string.IsNullOrWhiteSpace(text)) return manifest;
        JsonObject root = JsonNode.Parse(text, documentOptions: s_readOptions) as JsonObject
            ?? throw new JsonException($"'{path}' must contain a JSON object.");

        // Anything but an object or nothing would read as no dependencies and be written over on the next save.
        if (root["dependencies"] is not (null or JsonObject))
            throw new JsonException($"'{path}': \"dependencies\" must be an object of package names.");
        if (root["dependencies"] is JsonObject deps)
            foreach ((string name, JsonNode? node) in deps)
            {
                // Names are folder names, which Windows and macOS don't tell apart by case.
                if (manifest.Dependencies.ContainsKey(name))
                    throw new JsonException($"'{path}' lists '{name}' twice, in different case.");
                manifest.Dependencies[name] = ReadDependency(name, node);
            }

        ReadNames(root["editable"], manifest.Editable, "editable");
        ReadNames(root["editorOnly"], manifest.EditorOnly, "editorOnly");
        ReadNames(root["removedDefaults"], manifest.RemovedDefaults, "removedDefaults");
        ReadNames(root["offeredDefaults"], manifest.OfferedDefaults, "offeredDefaults");

        root.Remove("dependencies");
        root.Remove("editable");
        root.Remove("editorOnly");
        root.Remove("removedDefaults");
        root.Remove("offeredDefaults");
        manifest._extra = root;
        return manifest;
    }

    internal static PackageDependency ReadDependency(string name, JsonNode? node)
    {
        if (node is not JsonObject obj || obj["source"] is not JsonValue sv || !sv.TryGetValue(out string? source) || string.IsNullOrWhiteSpace(source))
            throw new JsonException($"Dependency '{name}' needs a \"source\", such as \"git:owner/repo\".");
        source = source.Trim();
        if (source == ProwlSource.Prefix) source += name.Trim().ToLowerInvariant();
        return new PackageDependency(source, Text(obj["version"]), Text(obj["range"]));
    }

    // A version written as a number (1.2) is kept as its text.
    private static string? Text(JsonNode? node) => node is JsonValue value
        ? value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null,
            JsonValueKind.Number => value.ToJsonString(),
            _ => null,
        }
        : null;

    // Anything else throws rather than reading as none, which for editorOnly would ship editor tools in a player.
    private static void ReadNames(JsonNode? node, ISet<string> into, string key)
    {
        if (node == null) return;
        if (node is JsonValue single && single.TryGetValue(out string? one))
        {
            if (!string.IsNullOrWhiteSpace(one)) into.Add(one.Trim());
            return;
        }
        if (node is not JsonArray array) throw new JsonException($"\"{key}\" must be a list of package names.");
        foreach (JsonNode? value in array)
            if (value is JsonValue v && v.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name))
                into.Add(name.Trim());
    }

    public void Save(string path) => PackageJson.WriteAtomic(path, ToText());

    public string ToText()
    {
        var root = new JsonObject { ["dependencies"] = WriteDependencies(Dependencies) };
        if (Editable.Count > 0) root["editable"] = new JsonArray([.. Editable.Select(n => (JsonNode?)JsonValue.Create(n))]);
        if (EditorOnly.Count > 0) root["editorOnly"] = new JsonArray([.. EditorOnly.Select(n => (JsonNode?)JsonValue.Create(n))]);

        if (RemovedDefaults.Count > 0) root["removedDefaults"] = new JsonArray([.. RemovedDefaults.Select(n => (JsonNode?)JsonValue.Create(n))]);
        if (OfferedDefaults.Count > 0) root["offeredDefaults"] = new JsonArray([.. OfferedDefaults.Select(n => (JsonNode?)JsonValue.Create(n))]);

        foreach ((string key, JsonNode? value) in _extra)
            root[key] = value?.DeepClone();

        return root.ToJsonString(PackageJson.Indented) + "\n";
    }

    internal static JsonObject WriteDependencies(IEnumerable<KeyValuePair<string, PackageDependency>> dependencies)
    {
        var deps = new JsonObject();
        foreach ((string name, PackageDependency dep) in dependencies)
        {
            bool ownName = dep.Source.Equals(ProwlSource.Prefix + name, StringComparison.OrdinalIgnoreCase);
            var entry = new JsonObject { ["source"] = ownName ? ProwlSource.Prefix : dep.Source };
            if (dep.Version != null) entry["version"] = dep.Version;
            if (dep.Range != null) entry["range"] = dep.Range;
            deps[name] = entry;
        }
        return deps;
    }
}

public sealed class PackageLock
{
    public SortedDictionary<string, PackageLockEntry> Packages { get; } = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
    };

    private sealed class FileModel
    {
        public const int CurrentVersion = 1;
        public int Version { get; set; } = CurrentVersion;
        public SortedDictionary<string, PackageLockEntry> Packages { get; set; } = new(StringComparer.Ordinal);
    }

    public static PackageLock Load(string path) => Parse(File.Exists(path) ? File.ReadAllText(path) : null, path);

    public static PackageLock Parse(string? text, string path)
    {
        var result = new PackageLock();
        if (string.IsNullOrWhiteSpace(text)) return result;
        FileModel? model;
        try { model = JsonSerializer.Deserialize<FileModel>(text, s_options); }
        catch (ArgumentException ex) { throw new JsonException($"'{path}' has a key written twice: {ex.Message}", ex); }
        if (model != null && model.Version > FileModel.CurrentVersion)
            throw new JsonException($"'{path}' was written by a newer editor (format {model.Version}). Update the editor to change packages.");
        if (model?.Packages != null)
            foreach ((string name, PackageLockEntry entry) in model.Packages)
            {
                if (entry == null) continue;
                if (result.Packages.ContainsKey(name)) throw new JsonException($"'{path}' lists '{name}' twice, in different case.");
                // Hand edits and merges can null out fields the rest of the code takes as always set.
                entry.Spec ??= "";
                entry.Resolved ??= "";
                entry.AddedFor?.RemoveAll(string.IsNullOrWhiteSpace);
                result.Packages[name] = entry;
            }
        return result;
    }

    public void Save(string path) => PackageJson.WriteAtomic(path, ToText());

    public string ToText()
    {
        var model = new FileModel();
        foreach ((string name, PackageLockEntry entry) in Packages) model.Packages[name] = entry;
        return JsonSerializer.Serialize(model, s_options) + "\n";
    }
}

public sealed class PackageLockEntry
{
    public string Spec { get; set; } = "";

    public string? Pin { get; set; }

    public string Resolved { get; set; } = "";

    public string? Version { get; set; }

    public int Converter { get; set; } = 1;

    public string? ArchiveHash { get; set; }

    public string? ContentHash { get; set; }

    public List<string>? AddedFor { get; set; }

    public string? Origin { get; set; }

    public string? OriginResolved { get; set; }

    public string? OriginPin { get; set; }
}
