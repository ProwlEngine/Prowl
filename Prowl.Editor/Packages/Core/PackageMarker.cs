// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Text.Json.Nodes;

namespace Prowl.Editor.Packages;

internal sealed record PackageMarker(bool Locked, string Spec, string? Pin, string Resolved, int Converter, string? ContentHash, string? Build = null)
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
                json["contentHash"]?.GetValue<string>(),
                json["build"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    public bool Matches(PackageLockEntry entry, int converter)
        => Spec == entry.Spec && Pin == entry.Pin && Resolved == entry.Resolved && Converter == entry.Converter && entry.Converter == converter;

    /// <summary>For dlls replaced in place: the folder now hashes as <paramref name="contentHash"/>.</summary>
    public static void SetBuild(string folder, string build, string contentHash)
    {
        string path = Path.Combine(folder, FolderLock.FileName);
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["build"] = build;
        json["contentHash"] = contentHash;
        PackageJson.WriteAtomic(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    public static void SetPin(string folder, string? pin)
    {
        string path = Path.Combine(folder, FolderLock.FileName);
        JsonObject json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["pin"] = pin;
        PackageJson.WriteAtomic(path, json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    public static void SetLocked(string folder, bool locked, string reason)
    {
        string path = Path.Combine(folder, FolderLock.FileName);
        JsonObject json = File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject existing ? existing : [];
        json.Remove("locked");
        json.Remove("reason");
        FolderLock.Write(folder, locked, reason, json);
    }
}
