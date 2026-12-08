// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Prowl.Editor.Projects;

namespace Prowl.Editor.Packages;

/// <summary>
/// Which packages the manifest makes editor only, read once for a compile or a build. A compile or player build fails while
/// the manifest can't be read; loading built assemblies and writing project files take any package as either.
/// </summary>
public sealed class EditorOnlyPackages
{
    /// <summary>For the editor, which loads every package whatever the manifest says.</summary>
    public static readonly EditorOnlyPackages None = new([], null, false);

    private readonly HashSet<string> _names;

    /// <summary>Why the manifest can't be read, or null when it was read.</summary>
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
        try { return new(new(ProjectManifest.Load(manifestPath).EditorOnly, StringComparer.OrdinalIgnoreCase), null, false); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return new([], $"Packages/manifest.json can't be read, so which packages are editor only is unknown: {ex.Message}",
                ex is IOException or UnauthorizedAccessException);
        }
    }

    /// <summary>Whether the package of this folder name is editor only. None are while the manifest can't be read.</summary>
    public bool Contains(string package) => _names.Contains(package);

    /// <summary>Throws InvalidOperationException when the manifest can't be read.</summary>
    public void ThrowIfUnreadable()
    {
        if (Unreadable != null) throw new InvalidOperationException(Unreadable);
    }

    /// <summary>What a compile reads from the manifest: the names, or that they are unknown.</summary>
    public override string ToString() => Unreadable != null ? "unreadable" : string.Join(',', _names.Order(StringComparer.OrdinalIgnoreCase));
}
