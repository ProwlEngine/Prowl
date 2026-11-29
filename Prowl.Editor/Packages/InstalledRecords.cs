// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Prowl.Editor.Packages;

/// <summary>
/// What this computer has of each GitHub package: the commit in its folder and the hash of its files as installed here.
/// Kept in <c>Library</c>, since it describes this checkout's files rather than the project. The lock file says what the
/// project should have; after a pull it may pin another commit than the one on disk, and this is how that is noticed.
/// </summary>
internal sealed class InstalledRecords
{
    public sealed class Entry
    {
        public string Spec { get; set; } = "";
        public string? Commit { get; set; }
        public string? ContentHash { get; set; }
    }

    private static readonly JsonSerializerOptions s_options = new() { WriteIndented = true };

    /// <summary>
    /// The file in a GitHub package's folder that says what was installed there. It lives and moves with the files, so
    /// it survives a deleted Library or a cached Assets folder. A dot file, so the asset database and the content hash
    /// pass it by, and the folder's .gitignore keeps it out of version control.
    /// </summary>
    public const string MarkerName = ".prowl-install.json";

    /// <summary>The marker in <paramref name="folder"/>, or null when there is none or it cannot be read.</summary>
    public static Entry? ReadMarker(string? folder)
    {
        if (folder == null) return null;
        string path = Path.Combine(folder, MarkerName);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
            Entry? entry = JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), s_options);
            return entry is { Spec.Length: > 0 } ? entry : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Writes the marker into a staged folder, before it is put in place.</summary>
    public static void WriteMarker(string folder, Entry entry)
        => File.WriteAllText(Path.Combine(folder, MarkerName), JsonSerializer.Serialize(entry, s_options));

    public SortedDictionary<string, Entry> Packages { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Reads the records, or none when there are none or they cannot be read: they only add to what the lock says.</summary>
    public static InstalledRecords Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return new InstalledRecords();
            InstalledRecords? records = JsonSerializer.Deserialize<InstalledRecords>(File.ReadAllText(path), s_options);
            if (records?.Packages == null) return new InstalledRecords();
            // Read back with the comparer the names are looked up by.
            return new InstalledRecords { Packages = new SortedDictionary<string, Entry>(records.Packages, StringComparer.Ordinal) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return new InstalledRecords();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        PackageJson.WriteAtomic(path, JsonSerializer.Serialize(this, s_options));
    }
}
