// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

public sealed class EditorOnlyPackages
{
    public static readonly EditorOnlyPackages None = new([], null, false);

    private readonly HashSet<string> _names;

    public string? Unreadable { get; }

    internal bool InUse { get; }

    private EditorOnlyPackages(HashSet<string> names, string? unreadable, bool inUse)
    {
        _names = names;
        Unreadable = unreadable;
        InUse = inUse;
    }

    public static EditorOnlyPackages Read(Project project) => Read(Path.Combine(project.PackagesPath, "manifest.json"));

    public static EditorOnlyPackages Read(string manifestPath)
    {
        try
        {
            ProjectManifest manifest = ProjectManifest.Load(manifestPath);
            var names = new HashSet<string>(manifest.EditorOnly, StringComparer.OrdinalIgnoreCase);
            AddEditorKind(names, Path.GetDirectoryName(Path.GetFullPath(manifestPath))!, manifest);
            return new(names, null, false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new([], $"Packages/manifest.json can't be read, so which packages are editor only is unknown: {ex.Message}",
                ex is IOException or UnauthorizedAccessException);
        }
    }

    // Packages whose own package.json says they are editor only, and the NuGet libraries only those bring in.
    private static void AddEditorKind(HashSet<string> names, string packages, ProjectManifest manifest)
    {
        if (!Directory.Exists(packages)) return;
        var installed = new Dictionary<string, PackageDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in Directory.EnumerateDirectories(packages))
            if (PackageDescriptor.TryRead(folder, out _) is { } descriptor) installed[Path.GetFileName(folder)] = descriptor;

        string[] editorKind = [.. installed.Where(p => p.Value.Kind == PackageInfo.EditorKind).Select(p => p.Key)];
        names.UnionWith(editorKind);

        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddLibraries(string package)
        {
            if (!installed.TryGetValue(package, out PackageDescriptor? descriptor)) return;
            foreach ((string name, PackageDependency dependency) in descriptor.Dependencies)
                if (dependency.Source.StartsWith("nuget:", StringComparison.Ordinal) && !manifest.Dependencies.ContainsKey(name) && libraries.Add(name))
                    AddLibraries(name);
        }
        foreach (string package in editorKind) AddLibraries(package);

        // One that something in the game also uses has to ship, as do its own libraries.
        while (libraries.RemoveWhere(l => installed.Any(p => !names.Contains(p.Key) && !libraries.Contains(p.Key) && p.Value.Dependencies.ContainsKey(l))) > 0) { }
        names.UnionWith(libraries);
    }

    public bool Contains(string package) => _names.Contains(package);

    public void ThrowIfUnreadable()
    {
        if (Unreadable != null) throw new InvalidOperationException(Unreadable);
    }

    public override string ToString() => Unreadable != null ? "unreadable" : string.Join(',', _names.Order(StringComparer.OrdinalIgnoreCase));
}
