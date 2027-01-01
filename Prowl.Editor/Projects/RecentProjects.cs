using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Prowl.Editor.Projects;

/// <summary> Represents a single entry in the recent projects list. </summary>
public class RecentProjectEntry
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime LastOpened { get; set; }
    public bool Favorite { get; set; }
}

/// <summary>
/// Persists the list of recently opened projects in the user's AppData.
/// </summary>
public static class RecentProjects
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    private const int MaxRecent = 20;

    private static readonly string s_filePath = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Prowl", "RecentProjects.json");

    private static List<RecentProjectEntry>? s_entries;

    public static IReadOnlyList<RecentProjectEntry> Entries
    {
        get
        {
            s_entries ??= Load();
            return s_entries;
        }
    }

    /// <summary> Adds or moves a project to the top of the recent list. If the path already exists its favorite flag is preserved. Non-favorite entries beyond the maximum are evicted. </summary>
    public static void AddRecent(string path, string name)
    {
        s_entries ??= Load();

        // Remove existing entry for this path, preserving its favorite flag
        bool wasFavorite = s_entries.Find(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase))?.Favorite ?? false;
        s_entries.RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));

        // Add at front
        s_entries.Insert(0, new RecentProjectEntry
        {
            Path = path,
            Name = name,
            LastOpened = DateTime.UtcNow,
            Favorite = wasFavorite
        });

        // Trim the non-favorite tail to MaxRecent entries. Favorites are never evicted regardless
        // of count or age - starring a project is meant to pin it in this list permanently.
        int nonFavoriteCount = s_entries.Count(e => !e.Favorite);
        if (nonFavoriteCount > MaxRecent)
        {
            int toRemove = nonFavoriteCount - MaxRecent;
            for (int i = s_entries.Count - 1; i >= 0 && toRemove > 0; i--)
            {
                if (!s_entries[i].Favorite)
                {
                    s_entries.RemoveAt(i);
                    toRemove--;
                }
            }
        }

        Save();
    }

    /// <summary> Removes a project from the recent list by its path. </summary>
    public static void Remove(string path)
    {
        s_entries ??= Load();
        s_entries.RemoveAll(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        Save();
    }

    /// <summary>Mark a recent project as a favorite (or clear it) and persist.</summary>
    public static void SetFavorite(string path, bool favorite)
    {
        s_entries ??= Load();
        RecentProjectEntry? entry = s_entries.Find(e => e.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (entry == null || entry.Favorite == favorite) return;
        entry.Favorite = favorite;
        Save();
    }

    /// <summary>Recent entries with favorites floated to the top; each group keeps recency order.</summary>
    public static List<RecentProjectEntry> FavoritesFirst()
    {
        s_entries ??= Load();
        var ordered = new List<RecentProjectEntry>(s_entries.Count);
        foreach (RecentProjectEntry e in s_entries) if (e.Favorite) ordered.Add(e);
        foreach (RecentProjectEntry e in s_entries) if (!e.Favorite) ordered.Add(e);
        return ordered;
    }

    private static List<RecentProjectEntry> Load()
    {
        try
        {
            if (File.Exists(s_filePath))
            {
                string json = File.ReadAllText(s_filePath);
                return JsonSerializer.Deserialize<List<RecentProjectEntry>>(json) ?? [];
            }
        }
        catch { }
        return [];
    }

    private static void Save()
    {
        try
        {
            string dir = System.IO.Path.GetDirectoryName(s_filePath)!;
            Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(s_entries, s_indented);
            Packages.PackageJson.WriteAtomic(s_filePath, json);
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogWarning($"Failed to save recent projects: {ex.Message}");
        }
    }
}
