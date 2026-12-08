// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

using Prowl.Editor.Projects;

namespace Prowl.Editor;

/// <summary>
/// A .prowl-lock.json file in a folder locks it against editor-initiated changes. It does not stop
/// other programs. Only the "locked" and "reason" fields are read here.
/// </summary>
public static class FolderLock
{
    public const string FileName = ".prowl-lock.json";

    /// <summary> True when the asset path is a locked folder or inside one. </summary>
    public static bool IsLocked(string assetPath, out string reason)
    {
        reason = "";
        return Project.Current is { } project && IsLocked(project, assetPath, out reason);
    }

    /// <summary> True when the asset path is a locked folder of <paramref name="project"/> or inside one. </summary>
    public static bool IsLocked(Project project, string assetPath, out string reason)
    {
        reason = "";
        assetPath = Project.ResolveDots(assetPath);
        string absolute = project.GetAbsolutePath(assetPath);
        string? folder = Directory.Exists(absolute) ? absolute : Path.GetDirectoryName(absolute);
        string stop = Path.GetFullPath(Project.IsPackagePath(assetPath) ? project.PackagesPath : project.AssetsPath);

        while (folder != null && Path.GetFullPath(folder).StartsWith(stop, StringComparison.OrdinalIgnoreCase))
        {
            if (ReadMarker(folder, out reason)) return true;
            folder = Path.GetDirectoryName(folder);
        }
        return false;
    }

    /// <summary> Like IsLocked, but a folder that contains a locked folder also blocks removal. </summary>
    public static bool BlocksRemoval(string assetPath, out string reason)
    {
        reason = "";
        return Project.Current is { } project && BlocksRemoval(project, assetPath, out reason);
    }

    public static bool BlocksRemoval(Project project, string assetPath, out string reason)
    {
        if (IsLocked(project, assetPath, out reason)) return true;

        string absolute = project.GetAbsolutePath(assetPath);
        if (!Directory.Exists(absolute)) return false;
        // A folder link's target is not removed with the folder, so a lock behind one doesn't block it.
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string marker in Directory.EnumerateFiles(absolute, FileName, options))
            if (ReadMarker(Path.GetDirectoryName(marker)!, out reason)) return true;
        return false;
    }

    public static void Write(string folder, bool locked, string reason, JsonObject? extra = null)
    {
        var json = new JsonObject { ["locked"] = locked, ["reason"] = reason };
        if (extra != null)
            foreach (var pair in extra)
                json[pair.Key] = pair.Value?.DeepClone();
        // Whole or not at all: a reader halfway through a plain write sees no lock, and a package that needs restoring.
        Packages.PackageJson.WriteAtomic(Path.Combine(folder, FileName), json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static void Clear(string folder)
    {
        string path = Path.Combine(folder, FileName);
        if (File.Exists(path)) File.Delete(path);
    }

    private static bool ReadMarker(string folder, out string reason)
    {
        reason = "";
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return false;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject json) return false;
            if (json["locked"]?.GetValue<bool>() != true) return false;
            reason = json["reason"]?.GetValue<string>() ?? "This folder is locked.";
            return true;
        }
        catch { return false; }
    }
}
