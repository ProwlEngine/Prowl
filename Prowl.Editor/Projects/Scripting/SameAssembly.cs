// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// The one rule for files that are the same assembly: the first of each identity is used, and a later one is dropped,
/// told of only when its bytes differ, since then something it ships never runs.
/// </summary>
public static class SameAssembly
{
    /// <summary>The assembly name of a file, or its file name without the extension when it has none to read.</summary>
    public static string NameOf(string file)
    {
        try { return AssemblyName.GetAssemblyName(file).Name ?? Path.GetFileNameWithoutExtension(file); }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Path.GetFileNameWithoutExtension(file);
        }
    }

    /// <summary>
    /// The first item of each <paramref name="identity"/>, in order. <paramref name="differs"/> hears of each later one whose
    /// <paramref name="file"/> has other bytes than the kept one's, as (kept, dropped).
    /// </summary>
    public static List<T> FirstOfEach<T>(IEnumerable<T> items, Func<T, string> identity, Func<T, string> file, Action<T, T>? differs = null)
    {
        var kept = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        var result = new List<T>();
        foreach (T item in items)
        {
            if (kept.TryAdd(identity(item), item)) result.Add(item);
            else if (differs != null && kept[identity(item)] is var first && !SameBytes(file(first), file(item))) differs(first, item);
        }
        return result;
    }

    /// <summary>The words for a dropped file that differs from the one kept.</summary>
    public static string Warning(string kept, string dropped)
        => $"{dropped} has the same name as {kept} but differs from it, so it is left out and {kept} is used.";

    private static bool SameBytes(string a, string b)
    {
        try
        {
            if (Path.GetFullPath(a).Equals(Path.GetFullPath(b), StringComparison.Ordinal)) return true;
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
