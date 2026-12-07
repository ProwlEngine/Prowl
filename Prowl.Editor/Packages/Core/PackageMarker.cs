// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Text.Json.Nodes;

namespace Prowl.Editor.Packages;

/// <summary>What <c>.prowl-lock.json</c> records about an installed package, beyond the lock flag itself.</summary>
internal sealed record PackageMarker(bool Locked, string Spec, string? Pin, string Resolved, int Converter, string? ContentHash)
{
    public static PackageMarker? Read(string folder)
    {
        string path = Path.Combine(folder, FolderLock.FileName);
        if (!File.Exists(path)) return null;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json || json["spec"] is not JsonValue spec) return null;
            return new PackageMarker(
                json["locked"]?.GetValue<bool>() ?? false,
                spec.GetValue<string>(),
                json["pin"]?.GetValue<string>(),
                json["resolved"]?.GetValue<string>() ?? "",
                json["converter"]?.GetValue<int>() ?? 1,
                json["contentHash"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the marker says the same as the lock entry.</summary>
    public bool Matches(PackageLockEntry entry, int converter)
        => Spec == entry.Spec && Pin == entry.Pin && Resolved == entry.Resolved && Converter == entry.Converter && entry.Converter == converter;

    /// <summary>Rewrites only the lock flag and reason, keeping every other field.</summary>
    public static void SetLocked(string folder, bool locked, string reason)
    {
        string path = Path.Combine(folder, FolderLock.FileName);
        JsonObject json = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing ? existing : [];
        json.Remove("locked");
        json.Remove("reason");
        FolderLock.Write(folder, locked, reason, json);
    }
}
