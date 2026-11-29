// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Prowl.Editor.Packages;

/// <summary>
/// <c>Packages/manifest.json</c>: what the project asks for. It lists the remote (GitHub) packages by spec, and which
/// packages have had their editing lock changed from the default. It is meant to be committed and edited by hand.
/// </summary>
/// <remarks>
/// Local packages are not listed: like Unity's embedded packages, they are whatever folder in the project's
/// <c>Packages</c> folder or <c>Assets/Packages</c> has a <c>package.json</c> and no remote entry. NuGet packages live in
/// <c>Directory.Build.props</c>, which MSBuild reads, so there is one place each kind of package is declared.
/// Properties this class does not know are kept as they were.
/// </remarks>
public sealed class ProjectManifest
{
    /// <summary>Package name to GitHub spec.</summary>
    public SortedDictionary<string, string> Dependencies { get; } = new(StringComparer.Ordinal);

    /// <summary>Package name to whether its files may be edited, for packages set apart from their default.</summary>
    public SortedDictionary<string, bool> Editable { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The GitHub packages kept in Assets/Packages rather than the project's Packages folder, so a restore elsewhere puts
    /// them there too. A local package's place is where its committed folder is.
    /// </summary>
    public SortedSet<string> InAssets { get; } = new(StringComparer.Ordinal);

    private JsonObject _extra = [];

    public static ProjectManifest Load(string path)
    {
        var manifest = new ProjectManifest();
        if (!File.Exists(path)) return manifest;

        JsonObject root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        }) as JsonObject ?? throw new JsonException($"'{path}' must contain a JSON object.");

        if (root["dependencies"] is JsonObject deps)
            foreach ((string name, JsonNode? spec) in deps)
                if (spec is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s))
                    manifest.Dependencies[name] = s.Trim();

        if (root["editable"] is JsonObject editable)
            foreach ((string name, JsonNode? value) in editable)
                if (value is JsonValue v && v.TryGetValue(out bool b))
                    manifest.Editable[name] = b;

        if (root["inAssets"] is JsonArray inAssets)
            foreach (JsonNode? value in inAssets)
                if (value is JsonValue v && v.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name))
                    manifest.InAssets.Add(name.Trim());

        root.Remove("dependencies");
        root.Remove("editable");
        root.Remove("inAssets");
        manifest._extra = root;
        return manifest;
    }

    public void Save(string path)
    {
        var root = new JsonObject();
        var deps = new JsonObject();
        foreach ((string name, string spec) in Dependencies) deps[name] = spec;
        root["dependencies"] = deps;

        if (Editable.Count > 0)
        {
            var editable = new JsonObject();
            foreach ((string name, bool value) in Editable) editable[name] = value;
            root["editable"] = editable;
        }

        // Only the packages the manifest lists: a name left over from one removed says nothing.
        List<string> inAssets = [.. InAssets.Where(Dependencies.ContainsKey)];
        if (inAssets.Count > 0)
        {
            var listed = new JsonArray();
            foreach (string name in inAssets) listed.Add(name);
            root["inAssets"] = listed;
        }

        foreach ((string key, JsonNode? value) in _extra)
            root[key] = value?.DeepClone();

        PackageJson.WriteAtomic(path, root.ToJsonString(PackageJson.Indented) + "\n");
    }
}

/// <summary>
/// <c>Packages/packages-lock.json</c>: what was actually installed for each package, so every machine restores the
/// same commit, and what the package manager did on its behalf so it can undo it. Written by the editor only.
/// </summary>
public sealed class PackageLock
{
    public SortedDictionary<string, PackageLockEntry> Packages { get; } = new(StringComparer.Ordinal);

    private static readonly JsonSerializerOptions s_options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class FileModel
    {
        public int Version { get; set; } = 1;
        public SortedDictionary<string, PackageLockEntry> Packages { get; set; } = new(StringComparer.Ordinal);
    }

    public static PackageLock Load(string path)
    {
        var result = new PackageLock();
        if (!File.Exists(path)) return result;

        FileModel? model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(path), s_options);
        if (model?.Packages != null)
            foreach ((string name, PackageLockEntry entry) in model.Packages)
                if (entry != null) result.Packages[name] = entry;
        return result;
    }

    public void Save(string path)
    {
        var model = new FileModel();
        foreach ((string name, PackageLockEntry entry) in Packages) model.Packages[name] = entry;
        PackageJson.WriteAtomic(path, JsonSerializer.Serialize(model, s_options) + "\n");
    }
}

/// <summary>One package's record in the lock file.</summary>
public sealed class PackageLockEntry
{
    /// <summary>The spec it was installed from (remote packages), or where a local copy was taken from.</summary>
    public string? Spec { get; set; }

    /// <summary>The commit the spec resolved to.</summary>
    public string? Commit { get; set; }

    /// <summary>The package version from its package.json when it was installed.</summary>
    public string? Version { get; set; }

    /// <summary>Hash of the package's files as installed (see <see cref="PackageFiles.ContentHash"/>), to tell when they have been changed.</summary>
    public string? ContentHash { get; set; }

    public DateTime? InstalledAt { get; set; }

    /// <summary>For a local copy, the spec of the remote package it was copied from.</summary>
    public string? Origin { get; set; }

    /// <summary>For a local copy, the commit it was copied at.</summary>
    public string? OriginCommit { get; set; }

    /// <summary>NuGet ids added to Directory.Build.props because this package needed them, removed with it.</summary>
    public List<string>? IntroducedNuGet { get; set; }

    /// <summary>
    /// For a package installed only because others depend on it, those packages. Null when the user asked for it, so
    /// it stays until they remove it; otherwise it goes with the last package that needed it.
    /// </summary>
    public List<string>? AddedFor { get; set; }

    /// <summary>For a local copy of a NuGet package, whether the reference was editor only, to put it back as it was.</summary>
    public bool? EditorOnly { get; set; }
}
