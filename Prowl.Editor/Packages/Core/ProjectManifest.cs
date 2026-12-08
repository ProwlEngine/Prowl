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

/// <summary>
/// <c>Packages/manifest.json</c>: what the project asks for. Each dependency names its source ("git:...", "nuget:...")
/// and a version, which is the pin. Meant to be committed and edited by hand; properties it does not know are kept.
/// </summary>
public sealed class ProjectManifest
{
    public SortedDictionary<string, PackageDependency> Dependencies { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Packages whose files may be edited.</summary>
    public SortedSet<string> Editable { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Packages only editor assemblies reference.</summary>
    public SortedSet<string> EditorOnly { get; } = new(StringComparer.OrdinalIgnoreCase);

    private JsonObject _extra = [];

    /// <summary>How the manifest is parsed: hand edited, so comments and trailing commas are fine.</summary>
    internal static readonly JsonDocumentOptions s_readOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public static ProjectManifest Load(string path) => Parse(File.Exists(path) ? File.ReadAllText(path) : null, path);

    /// <summary>The manifest in <paramref name="text"/>, read from <paramref name="path"/>, or an empty one for null.</summary>
    public static ProjectManifest Parse(string? text, string path)
    {
        if (text == null) return new ProjectManifest();
        // A key written twice, as a merge can leave, throws ArgumentException when the object is first read.
        try { return Read(text, path); }
        catch (ArgumentException ex) { throw new JsonException($"'{path}' has a key written twice: {ex.Message}", ex); }
    }

    private static ProjectManifest Read(string text, string path)
    {
        var manifest = new ProjectManifest();
        // An empty file, as a tool that truncated it or a fresh checkout leaves, asks for nothing.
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

        root.Remove("dependencies");
        root.Remove("editable");
        root.Remove("editorOnly");
        manifest._extra = root;
        return manifest;
    }

    /// <summary>
    /// The editor-only package names in the manifest at <paramref name="path"/>. A manifest that can't be read throws
    /// rather than reading as none, which would ship editor-only packages in a player.
    /// </summary>
    public static HashSet<string> LoadEditorOnly(string path)
    {
        try { return new(Load(path).EditorOnly, StringComparer.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Packages/manifest.json can't be read, so which packages are editor only is unknown: {ex.Message}", ex);
        }
    }

    internal static PackageDependency ReadDependency(string name, JsonNode? node)
    {
        if (node is not JsonObject obj || obj["source"] is not JsonValue sv || !sv.TryGetValue(out string? source) || string.IsNullOrWhiteSpace(source))
            throw new JsonException($"Dependency '{name}' needs a \"source\", such as \"git:owner/repo\".");
        return new PackageDependency(source.Trim(), Text(obj["version"]), Text(obj["range"]));
    }

    // A version written as a number (1.2) is kept as its text rather than dropped, and so rewritten as a string.
    private static string? Text(JsonNode? node) => node is JsonValue value
        ? value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>() is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null,
            JsonValueKind.Number => value.ToJsonString(),
            _ => null,
        }
        : null;

    // A list of names, or one name written alone. Anything else throws rather than reading as none, which for editorOnly
    // would ship editor tools in a player.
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

        foreach ((string key, JsonNode? value) in _extra)
            root[key] = value?.DeepClone();

        return root.ToJsonString(PackageJson.Indented) + "\n";
    }

    internal static JsonObject WriteDependencies(IEnumerable<KeyValuePair<string, PackageDependency>> dependencies)
    {
        var deps = new JsonObject();
        foreach ((string name, PackageDependency dep) in dependencies)
        {
            var entry = new JsonObject { ["source"] = dep.Source };
            if (dep.Version != null) entry["version"] = dep.Version;
            if (dep.Range != null) entry["range"] = dep.Range;
            deps[name] = entry;
        }
        return deps;
    }
}

/// <summary>
/// <c>Packages/packages-lock.json</c>: what was installed for each package, exactly, so every machine restores the
/// same thing. Written by the editor only.
/// </summary>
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

    /// <summary>The lock in <paramref name="text"/>, read from <paramref name="path"/>, or an empty one for null.</summary>
    public static PackageLock Parse(string? text, string path)
    {
        var result = new PackageLock();
        // Empty, as a tool that truncated it leaves it, it records nothing, as an empty manifest asks for nothing.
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

/// <summary>One package's record in the lock file.</summary>
public sealed class PackageLockEntry
{
    /// <summary>The normalized source, without the version.</summary>
    public string Spec { get; set; } = "";

    /// <summary>The version the manifest asked for when this was installed.</summary>
    public string? Pin { get; set; }

    /// <summary>What the pin resolved to (a commit, revision or exact version). Only its source reads it.</summary>
    public string Resolved { get; set; } = "";

    /// <summary>The version from the package's package.json.</summary>
    public string? Version { get; set; }

    /// <summary>The version of the extraction rules that made the folder.</summary>
    public int Converter { get; set; } = 1;

    public string? ArchiveHash { get; set; }

    /// <summary>Hash of the package's files as installed (see <see cref="PackageFiles.ContentHash"/>).</summary>
    public string? ContentHash { get; set; }

    /// <summary>For a package installed only because others need it, those packages; it goes with the last one.</summary>
    public List<string>? AddedFor { get; set; }

    /// <summary>For a local copy of a remote package, where it came from.</summary>
    public string? Origin { get; set; }

    public string? OriginResolved { get; set; }

    /// <summary>The pin the origin was installed with.</summary>
    public string? OriginPin { get; set; }
}
