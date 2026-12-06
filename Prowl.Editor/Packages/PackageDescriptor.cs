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

/// <summary>
/// The <c>package.json</c> at the root of a package: who it is, what it depends on, and what to show for it.
/// Unity's field names are used where they mean the same thing, so a package written for one reads in the other.
/// </summary>
/// <remarks>
/// <c>dependencies</c> maps a package name to a GitHub spec (any form <see cref="GitHubLocator.TryParse"/> takes), and
/// <c>nugetDependencies</c> maps a NuGet id to the lowest version the package needs.
/// </remarks>
public sealed partial class PackageDescriptor
{
    /// <summary>The file a package folder is recognised by.</summary>
    public const string FileName = "package.json";

    /// <summary>The largest package.json read: far more than any description needs.</summary>
    private const long MaxFileBytes = 1024 * 1024;

    /// <summary>Longest name accepted, the npm and Unity limit.</summary>
    public const int MaxNameLength = 214;

    public string Name = "";
    public string DisplayName = "";
    public string Version = "";
    public string Description = "";
    public string Author = "";
    public string License = "";
    public string DocumentationUrl = "";
    public List<string> Keywords = [];
    public SortedDictionary<string, string> Dependencies = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> NuGetDependencies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The name to show: the display name, or the package name when it has none.</summary>
    public string Title => string.IsNullOrWhiteSpace(DisplayName) ? Name : DisplayName;

    [GeneratedRegex("^[a-z0-9]+(?:[._-][a-z0-9]+)*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    // Windows refuses these as a file or folder name, with or without an extension, so a package named after one
    // could never be installed there.
    private static readonly HashSet<string> s_reservedDeviceNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "con", "prn", "aux", "nul",
        "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9",
    ];

    /// <summary>
    /// Whether <paramref name="name"/> can name a package: lowercase letters and digits in parts joined by
    /// <c>.</c>, <c>-</c> or <c>_</c>, such as <c>com.studio.tool</c>. It is also the package's folder name.
    /// </summary>
    public static bool IsValidName(string? name, out string error)
    {
        error = "";
        if (string.IsNullOrEmpty(name)) { error = "A package needs a name."; return false; }
        if (name.Length > MaxNameLength) { error = $"A package name can be at most {MaxNameLength} characters."; return false; }
        if (!NamePattern().IsMatch(name))
        {
            error = "Use lowercase letters and digits, in parts joined by '.', '-' or '_' (for example com.studio.tool).";
            return false;
        }
        if (s_reservedDeviceNames.Contains(name.Split('.')[0]))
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

    /// <summary>
    /// Turns anything (a repository or file name) into a valid package name, or the fallback when nothing usable is
    /// left. Used when a package arrives without a <c>package.json</c>.
    /// </summary>
    public static string ToValidName(string text, string fallback = "package")
    {
        var chars = new List<char>(text.Length);
        foreach (char c in text.ToLowerInvariant())
            chars.Add(c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-' or '_' ? c : '-');

        string collapsed = Regex.Replace(new string([.. chars]), "[._-]{2,}", m => m.Value[..1]).Trim('.', '-', '_');
        if (collapsed.Length > MaxNameLength) collapsed = collapsed[..MaxNameLength].TrimEnd('.', '-', '_');
        return IsValidName(collapsed) ? collapsed : fallback;
    }

    /// <summary>Reads the descriptor of the package in <paramref name="folder"/>, or null with the reason when there is none or it is unreadable.</summary>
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
            // Read on the main thread as the package list loads, so a huge one is refused rather than read.
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                error = $"{FileName} in '{folder}' is larger than {MaxFileBytes / (1024 * 1024)} MB, which no package description needs.";
                return null;
            }
            return Parse(File.ReadAllText(path));
        }
        // Anything at all: the file is someone else's, and a bad one (a duplicate key throws ArgumentException) must
        // never stop the package list, or the project, from loading.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            error = $"{FileName} could not be read: {ex.Message}";
            return null;
        }
    }

    /// <summary>Parses a descriptor. Unknown fields are ignored; a malformed document throws <see cref="JsonException"/>.</summary>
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

        if (obj["keywords"] is JsonArray keywords)
            descriptor.Keywords.AddRange(keywords.OfType<JsonValue>().Select(k => k.TryGetValue(out string? s) ? s : null).OfType<string>());

        ReadMap(obj, "dependencies", descriptor.Dependencies);
        ReadMap(obj, "nugetDependencies", descriptor.NuGetDependencies);
        return descriptor;
    }

    /// <summary>The descriptor as indented JSON, fields written only when set.</summary>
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
        if (Dependencies.Count > 0) obj["dependencies"] = ToObject(Dependencies);
        if (NuGetDependencies.Count > 0) obj["nugetDependencies"] = ToObject(NuGetDependencies);
        return obj.ToJsonString(PackageJson.Indented) + "\n";
    }

    private static JsonObject ToObject(IEnumerable<KeyValuePair<string, string>> map)
    {
        var obj = new JsonObject();
        foreach ((string key, string value) in map) obj[key] = value;
        return obj;
    }

    private static string String(JsonObject obj, string key)
        => obj[key] is JsonValue v && v.TryGetValue(out string? s) ? s.Trim() : "";

    private static void ReadMap(JsonObject obj, string key, IDictionary<string, string> into)
    {
        if (obj[key] is not JsonObject map) return;
        foreach ((string name, JsonNode? value) in map)
            if (value is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(name))
                into[name.Trim()] = s.Trim();
    }
}

/// <summary>Shared JSON settings for the files the package manager writes.</summary>
internal static class PackageJson
{
    public static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Writes <paramref name="text"/> through a temporary file, so a crash mid-write leaves the old file whole.</summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        try
        {
            // On the disk before the rename, so a power loss can't leave the new name on a file that was never written.
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            // The file is open elsewhere, say: the old one is whole, and no half step is left beside it.
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
