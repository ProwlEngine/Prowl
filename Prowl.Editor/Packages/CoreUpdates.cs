// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

public sealed record CoreUpdate(string Name, string From, string To);

/// <summary>Updates of core packages waiting to be offered when the project is next opened.</summary>
public sealed class CoreUpdates
{
    private sealed class FileModel
    {
        public List<CoreUpdate> Updates { get; set; } = [];
        public Dictionary<string, string> Skipped { get; set; } = [];
    }

    private readonly string _path;

    public CoreUpdates(string libraryFolder) => _path = Path.Combine(libraryFolder, "PendingCoreUpdates.json");

    private FileModel Load()
    {
        try { return File.Exists(_path) ? IndexJson.Read<FileModel>(File.ReadAllText(_path)) : new(); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return new(); }
    }

    private void Save(FileModel model)
    {
        try { PackageJson.WriteAtomic(_path, IndexJson.Write(model)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.LogWarning($"[Packages] Could not save {_path}: {ex.Message}");
        }
    }

    public void Record(IEnumerable<CoreUpdate> updates)
    {
        FileModel model = Load();
        model.Updates = [.. updates];
        Save(model);
    }

    public void Skip(CoreUpdate update)
    {
        FileModel model = Load();
        model.Skipped[update.Name] = update.To;
        Save(model);
    }

    /// <summary>What to offer now: updates found earlier, and defaults too old for this engine that the bundle has newer.</summary>
    public IReadOnlyList<CoreUpdate> Pending(IReadOnlyList<InstalledPackage> installed)
    {
        FileModel model = Load();
        var found = new Dictionary<string, CoreUpdate>(StringComparer.OrdinalIgnoreCase);
        foreach (CoreUpdate update in model.Updates) found[update.Name] = update;

        foreach (InstalledPackage p in installed)
            if (p is { SourceScheme: "prowl", Folder: { } folder } && BundledPackages.Current?.Find(p.Name) is { } bundled
                && PackageDescriptor.TryRead(folder, out _) is { } descriptor && !BundledPackages.SupportsEngine(descriptor.Engine))
                found[p.Name] = new CoreUpdate(p.Name, p.Version, bundled.Version);

        // A pinned package is never offered one, nor a version already reached or skipped.
        return [.. found.Values.Where(u => installed.FirstOrDefault(p => p.Name.Equals(u.Name, StringComparison.OrdinalIgnoreCase)) is { Pin: null } p
            && PackageVersion.ParseOrNull(p.Resolved) is { } have && PackageVersion.ParseOrNull(u.To) is { } to && to > have
            && model.Skipped.GetValueOrDefault(u.Name) != u.To)];
    }
}
