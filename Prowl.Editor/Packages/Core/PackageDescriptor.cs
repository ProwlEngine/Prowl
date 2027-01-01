// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Prowl.Editor.Packages;

/// <summary>A package's package.json. Field names follow Unity's, so a package written for one reads in the other.</summary>
public sealed partial class PackageDescriptor
{
    public const string FileName = "package.json";

    private const long MaxFileBytes = 1024 * 1024;

    // The npm and Unity limit.
    public const int MaxNameLength = 214;

    public string Name = "";
    public string DisplayName = "";
    public string Version = "";
    public string Description = "";
    public string Author = "";
    public string License = "";
    public string DocumentationUrl = "";
    public List<string> Keywords = [];
    /// <summary>"prowl.kind": "editor" makes the whole package editor only.</summary>
    public string Kind = "";
    /// <summary>"prowl.engine": the engine versions this works with.</summary>
    public string? Engine;
    public SortedDictionary<string, PackageDependency> Dependencies = new(StringComparer.OrdinalIgnoreCase);

    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;

    [GeneratedRegex("^[a-z0-9]+(?:[._-][a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    public static bool IsValidName(string? name, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(name)) { error = "A package needs a name."; return false; }
        if (name.Length > MaxNameLength) { error = $"A package name can be at most {MaxNameLength} characters."; return false; }
        if (!NamePattern().IsMatch(name))
        {
            error = "Use lowercase letters and digits, in parts joined by '.', '-' or '_' (for example my-package).";
            return false;
        }
        if (PackageFiles.s_reservedNames.Contains(name.Split('.')[0]))
        {
            error = $"'{name.Split('.')[0]}' is a reserved device name on Windows and cannot start a package name.";
            return false;
        }
        // The package folder takes this name, and these folder names change how the scripts inside are compiled.
        if (name is "editor" or "plugins")
        {
            error = $"'{name}' is a special folder name in Assets and can't be a package name.";
            return false;
        }
        return true;
    }

    public static bool IsValidName(string? name) => IsValidName(name, out _);

    public static string ToValidName(string text, string fallback = "package")
    {
        var chars = new List<char>(text.Length);
        foreach (char c in text.ToLowerInvariant())
            chars.Add(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_' ? c : '-');

        string collapsed = Regex.Replace(new string([.. chars]), "[._-]{2,}", m => m.Value[..1]).Trim('.', '-', '_');
        if (collapsed.Length > MaxNameLength) collapsed = collapsed[..MaxNameLength].TrimEnd('.', '-', '_');
        if (IsValidName(collapsed)) return collapsed;
        // Only a reserved word in front ("con.tools", "editor") is wrong: keep the rest, behind the fallback.
        string prefixed = $"{fallback}-{collapsed}";
        if (prefixed.Length > MaxNameLength) prefixed = prefixed[..MaxNameLength].TrimEnd('.', '-', '_');
        return collapsed.Length > 0 && IsValidName(prefixed) ? prefixed : fallback;
    }

    public static PackageDescriptor? TryRead(string folder, out string? error)
    {
        error = null;
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
        {
            error = $"No {FileName} in '{folder}'.";
            return null;
        }

        try
        {
            // Read on the main thread as the package list loads, so a huge one is refused.
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                error = $"{FileName} in '{folder}' is larger than {MaxFileBytes / (1024 * 1024)} MB, which no package description needs.";
                return null;
            }
            return Parse(File.ReadAllText(path));
        }
        // Anything at all (a duplicate key throws ArgumentException): a bad file must never stop the project loading.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"{FileName} could not be read: {ex.Message}";
            return null;
        }
    }

    public static PackageDescriptor Parse(string json)
    {
        JsonNode? root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        });
        if (root is not JsonObject obj)
            throw new JsonException($"{FileName} must contain a JSON object.");

        var descriptor = new PackageDescriptor
        {
            Name = String(obj, "name"),
            DisplayName = String(obj, "displayName"),
            Version = String(obj, "version"),
            Description = String(obj, "description"),
            License = String(obj, "license"),
            DocumentationUrl = String(obj, "documentationUrl"),
            Author = obj["author"] switch
            {
                JsonValue v when v.TryGetValue(out string? s) => s,
                JsonObject a => String(a, "name"),
                _ => "",
            },
        };

        if (obj["prowl"] is JsonObject prowl)
        {
            descriptor.Kind = String(prowl, "kind");
            descriptor.Engine = String(prowl, "engine") is { Length: > 0 } engine ? engine : null;
        }

        if (obj["keywords"] is JsonArray keywords)
            descriptor.Keywords.AddRange(keywords.OfType<JsonValue>().Select(k => k.TryGetValue(out string? s) ? s : null).OfType<string>());

        if (obj["dependencies"] is JsonObject deps)
            foreach ((string name, JsonNode? node) in deps)
                if (!string.IsNullOrWhiteSpace(name) && ProjectManifest.ReadDependency(name, node) is var dependency && !ShippedWithEditor(dependency))
                    descriptor.Dependencies[name.Trim()] = dependency;
        return descriptor;
    }

    private static bool ShippedWithEditor(PackageDependency dependency)
        => dependency.Source.StartsWith("nuget:", StringComparison.OrdinalIgnoreCase)
            && NuGetSource.IsProvidedByEditor(PackageSources.AddressOf(dependency.Source), dependency.Version, dependency.Range);

    public string ToJson()
    {
        var obj = new JsonObject { ["name"] = Name };
        if (!string.IsNullOrEmpty(DisplayName)) obj["displayName"] = DisplayName;
        if (!string.IsNullOrEmpty(Version)) obj["version"] = Version;
        if (!string.IsNullOrEmpty(Description)) obj["description"] = Description;
        if (!string.IsNullOrEmpty(Author)) obj["author"] = new JsonObject { ["name"] = Author };
        if (!string.IsNullOrEmpty(License)) obj["license"] = License;
        if (!string.IsNullOrEmpty(DocumentationUrl)) obj["documentationUrl"] = DocumentationUrl;
        if (Keywords.Count > 0) obj["keywords"] = new JsonArray([.. Keywords.Select(k => (JsonNode)k)]);
        if (Dependencies.Count > 0) obj["dependencies"] = ProjectManifest.WriteDependencies(Dependencies);
        return obj.ToJsonString(PackageJson.Indented) + "\n";
    }

    private static string String(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";
}

internal static class PackageJson
{
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        try
        {
            // Flushed before the rename, so a power loss can't leave the new name on an unwritten file.
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
