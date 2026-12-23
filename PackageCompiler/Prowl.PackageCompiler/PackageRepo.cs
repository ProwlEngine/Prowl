// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

public sealed record RepoPackage(string Folder, string Path, PackageInfo Info);

/// <param name="Detect">Patterns in a project's scripts, scenes or settings that show an existing project uses it.</param>
public sealed record DefaultPackage(bool Core, bool NewProjects, string[] Detect);

/// <summary>The Packages folder of the engine repository.</summary>
public sealed class PackageRepo
{
    public const string FolderName = "Packages";

    public string Root { get; }
    public string PackagesPath => Path.Combine(Root, FolderName);
    public string DefaultsPath => Path.Combine(PackagesPath, "defaults.json");

    public PackageRepo(string root) => Root = Path.GetFullPath(root);

    // A package sits in Packages/, or one level down in a group folder.
    public IReadOnlyList<RepoPackage> Packages()
    {
        string engine = EngineVersion();
        return [.. Directory.EnumerateDirectories(PackagesPath)
            .SelectMany(d => File.Exists(Path.Combine(d, "package.json")) ? [d] : Directory.EnumerateDirectories(d))
            .Where(d => File.Exists(Path.Combine(d, "package.json")))
            .Select(d => new RepoPackage(d, Path.GetRelativePath(Root, d).Replace('\\', '/'), PackageInfo.Read(d, engine)))
            .OrderBy(p => p.Info.Name, StringComparer.Ordinal)];
    }

    public IReadOnlyDictionary<string, DefaultPackage> Defaults()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(DefaultsPath));
        return doc.RootElement.GetProperty("packages").EnumerateObject().ToDictionary(
            p => p.Name,
            p => new DefaultPackage(Flag(p.Value, "core", false), Flag(p.Value, "newProjects", true),
                p.Value.TryGetProperty("detect", out JsonElement d) ? [.. d.EnumerateArray().Select(e => e.GetString()!)] : []),
            StringComparer.OrdinalIgnoreCase);

        static bool Flag(JsonElement e, string name, bool fallback) => e.TryGetProperty(name, out JsonElement v) ? v.GetBoolean() : fallback;
    }

    /// <summary>The engine's version here, or as it was at a git reference.</summary>
    public string EngineVersion(string? reference = null)
    {
        const string Props = "Directory.Build.props";
        XDocument props = reference == null
            ? XDocument.Load(Path.Combine(Root, Props))
            : XDocument.Parse(Git("show", $"{reference}:{Props}") ?? throw new InvalidOperationException($"{reference} has no {Props}."));
        return props.Descendants("Version").First().Value.Trim();
    }

    public static string TagOf(PackageInfo info) => $"pkg/{info.Name}/{info.Version}";

    public string? Commit(string reference) => Git("rev-parse", "--verify", "--quiet", reference + "^{commit}");

    /// <summary>Whether the folder's files are what the tag holds, new files included.</summary>
    public bool MatchesTag(RepoPackage package, string tag)
    {
        if (Commit(tag) == null || Git("ls-files", "--others", "--exclude-standard", "--", package.Path) is not "") return false;
        string manifest = package.Path + "/package.json";
        string? changed = Git("diff", "--name-only", tag, "--", package.Path);
        return changed == "" || changed == manifest && Git("show", $"{tag}:{manifest}") is { } tagged
            && JsonNode.DeepEquals(WithoutHotfix(tagged), WithoutHotfix(File.ReadAllText(Path.Combine(package.Folder, "package.json"))));

        // CI clears a stale hotfix after an engine bump, which changes nothing that ships.
        static JsonObject WithoutHotfix(string json)
        {
            JsonObject root = PackageInfo.Object(json);
            root.Remove("hotfix");
            return root;
        }
    }

    /// <summary>Removes the hotfixes of engine versions older than this one, and names their packages.</summary>
    public List<string> ClearHotfixes()
    {
        PackageVersion engine = PackageVersion.ParseOrNull(EngineVersion())!.Value;
        var cleared = new List<string>();
        foreach (RepoPackage package in Packages())
        {
            if (package.Info.Hotfix is not { } hotfix || PackageInfo.EngineOfHotfix(hotfix) is not { } fixes || fixes.CompareTo(engine) >= 0) continue;

            string path = Path.Combine(package.Folder, "package.json");
            File.WriteAllText(path, Regex.Replace(File.ReadAllText(path), """,\s*"hotfix"\s*:\s*"[^"]*"|"hotfix"\s*:\s*"[^"]*"\s*,\s*""", ""));
            cleared.Add(package.Info.Name);
        }
        return cleared;
    }

    /// <summary>Git's output, or null when git is missing or fails.</summary>
    public string? Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        try
        {
            using Process process = Process.Start(start)!;
            // Git stalls once an unread pipe is full.
            process.BeginErrorReadLine();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
