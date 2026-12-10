// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;

namespace Prowl.Editor.Packages;

public sealed record RepoPackage(string Folder, string Path, PackageInfo Info);

public sealed record DefaultPackage(bool Core, bool NewProjects);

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
        => [.. Directory.EnumerateDirectories(PackagesPath)
            .SelectMany(d => File.Exists(Path.Combine(d, "package.json")) ? [d] : Directory.EnumerateDirectories(d))
            .Where(d => File.Exists(Path.Combine(d, "package.json")))
            .Select(d => new RepoPackage(d, Path.GetRelativePath(Root, d).Replace('\\', '/'), PackageInfo.Read(d)))
            .OrderBy(p => p.Info.Name, StringComparer.Ordinal)];

    public IReadOnlyDictionary<string, DefaultPackage> Defaults()
    {
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(DefaultsPath));
        return doc.RootElement.GetProperty("packages").EnumerateObject().ToDictionary(
            p => p.Name,
            p => new DefaultPackage(Flag(p.Value, "core", false), Flag(p.Value, "newProjects", true)),
            StringComparer.OrdinalIgnoreCase);

        static bool Flag(JsonElement e, string name, bool fallback) => e.TryGetProperty(name, out JsonElement v) ? v.GetBoolean() : fallback;
    }

    public string EngineVersion()
        => XDocument.Load(Path.Combine(Root, "Directory.Build.props")).Descendants("Version").First().Value.Trim();

    public static string TagOf(PackageInfo info) => $"pkg/{info.Name}/{info.Version}";

    public string? Commit(string reference) => Git("rev-parse", "--verify", "--quiet", reference + "^{commit}");

    /// <summary>Whether the folder's files are what the tag holds, new files included.</summary>
    public bool MatchesTag(RepoPackage package, string tag)
        => Commit(tag) != null
            && Git("diff", "--name-only", tag, "--", package.Path) is ""
            && Git("ls-files", "--others", "--exclude-standard", "--", package.Path) is "";

    /// <summary>Git's output, or null when git is missing or fails.</summary>
    public string? Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        try
        {
            using Process process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? output.Trim() : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }
}
