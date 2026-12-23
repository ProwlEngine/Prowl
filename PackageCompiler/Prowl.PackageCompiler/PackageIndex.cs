// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Prowl.Editor.Packages;

/// <summary>Packages/index.json beside the editor: what it carries.</summary>
public sealed class BundleIndex
{
    public const string FileName = "index.json";
    public const string NuGetFolder = "NuGet";

    public string Engine { get; set; } = "";
    /// <summary>Built from the repository rather than released, so its packages are what its editor uses.</summary>
    public bool FromSource { get; set; }
    public List<BundleEntry> Packages { get; set; } = [];

    public BundleEntry? Find(string name) => Packages.Find(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}

public sealed class BundleEntry
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public string Kind { get; set; } = PackageInfo.RuntimeKind;
    public string? Engine { get; set; }
    public bool Core { get; set; }
    public bool NewProjects { get; set; } = true;
    public string[] Detect { get; set; } = [];
    public string Source { get; set; } = "prowl:";
    public string? Commit { get; set; }
    public string Archive { get; set; } = "";
    public string ArchiveHash { get; set; } = "";
    public string ContentHash { get; set; } = "";
    /// <summary>Of the compiled dlls the archive carries, which change with the engine and the build while the version does not.</summary>
    public string? BuildHash { get; set; }
}

/// <summary>The package-index branch's index.json: every released version of every package.</summary>
public sealed class ReleaseIndex
{
    public SortedDictionary<string, List<ReleaseEntry>> Packages { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ReleaseEntry
{
    public string Version { get; set; } = "";
    public string? Engine { get; set; }
    public string Commit { get; set; } = "";
    public string Path { get; set; } = "";
    public string? ArchiveHash { get; set; }
    public string? ContentHash { get; set; }
    public string? Notes { get; set; }
}

public static class IndexJson
{
    private static readonly JsonSerializerOptions s_options = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static T Read<T>(string json) where T : new() => JsonSerializer.Deserialize<T>(json, s_options) ?? new T();

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, s_options) + "\n";
}
