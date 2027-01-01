// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

using Prowl.OrigamiUI;
using Prowl.Rosetta;
using Prowl.Runtime;

namespace Prowl.Editor.Utils;

public static class EditorUtils
{
    public static bool TryParseNonEmptyGuid(string? s, out Guid result)
    {
        result = Guid.Empty;
        return !string.IsNullOrEmpty(s) && Guid.TryParse(s, out result) && result != Guid.Empty;
    }

    public static bool MatchesSearch(string text, string? search) =>
        string.IsNullOrEmpty(search) || text.Contains(search, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Formats a size in bytes for display, such as "512 B", "12.8 KB" or "3.4 GB".
    /// </summary>
    /// <param name="bytes">The size in bytes. A negative size is shown as zero.</param>
    /// <returns>The size in the largest unit that keeps the number at least 1, with one decimal place above bytes.</returns>
    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{Math.Max(bytes, 0)} B";
        string[] units = ["KB", "MB", "GB", "TB"];
        double size = bytes / 1024.0;
        int unit = 0;
        // Compared after rounding, so 1023.97 KB reads "1.0 MB" rather than "1024.0 KB".
        while (Math.Round(size, 1) >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return $"{size:0.0} {units[unit]}";
    }

    /// <summary>
    /// Turns arbitrary text into something safe to use as a single path segment.
    /// </summary>
    /// <remarks>
    /// Anywhere a name the user typed becomes a folder or a file. Dropping the invalid characters is not
    /// enough on its own: "." and ".." survive that filter and still walk up a directory, and a name that
    /// is rooted or carries a separator makes <see cref="Path.Combine"/> return somewhere else entirely
    /// rather than a child of the folder that was meant.
    /// </remarks>
    public static string SafeFileName(string name, string fallback)
    {
        string safe = string.Join('_', name.Split(Path.GetInvalidFileNameChars())).Trim();
        return safe.TrimStart('.').Length == 0 ? fallback : safe;
    }

    /// <summary>Copies a settings file that could not be read beside itself, so saving over it loses nothing.</summary>
    internal static void KeepUnreadable(string path)
    {
        string copy = path + ".unreadable";
        try
        {
            File.Copy(path, copy, overwrite: true);
            Runtime.Debug.LogWarning($"The unreadable file was kept as '{copy}'.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Runtime.Debug.LogWarning($"Could not keep a copy of '{path}': {ex.Message}");
        }
    }

    /// <summary>
    /// Every non framework type. Sourced from the live assembly set rather than the domain, so a hot reload's
    /// superseded build cannot contribute a second, stale copy of every user type.
    /// </summary>
    public static IEnumerable<Type> GetAllTypes()
    {
        foreach (Assembly assembly in RuntimeUtils.AssemblySource())
        {
            if (IsFrameworkAssembly(assembly)) continue;
            foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
                yield return type;
        }
    }

    /// <summary>
    /// The types of <see cref="GetAllTypes"/> that are in assemblies built against the engine: Prowl.Runtime, Prowl.Editor,
    /// and every assembly that references either of them, directly or through other assemblies. Only these can declare
    /// editor extensions, such as custom editors, importers and menu items, which derive from or are marked with engine
    /// types.
    /// </summary>
    /// <returns>The types, in assembly order.</returns>
    public static IEnumerable<Type> GetEngineTypes()
    {
        foreach (Assembly assembly in GetEngineAssemblies())
            foreach (Type type in RuntimeUtils.GetLoadableTypes(assembly))
                yield return type;
    }

    /// <summary>The assemblies <see cref="GetEngineTypes"/> takes its types from, in the same order.</summary>
    public static IEnumerable<Assembly> GetEngineAssemblies()
    {
        // This method is faster than GetAllTypes() as it skips libraries such as Silk.NET.
        Assembly[] assemblies = [.. RuntimeUtils.AssemblySource()];

        // Looked up by name, as references are. Built for each call, since a hot reload replaces assemblies.
        Dictionary<string, Assembly> byName = [];
        foreach (Assembly assembly in assemblies)
            if (assembly.GetName().Name is { } name)
                byName.TryAdd(name, assembly);
        Dictionary<string, bool> builtAgainstEngine = [];

        foreach (Assembly assembly in assemblies)
        {
            if (IsFrameworkAssembly(assembly) || !IsBuiltAgainstEngine(assembly, byName, builtAgainstEngine)) continue;
            yield return assembly;
        }
    }

    /// <summary>Whether the assembly is the runtime or the editor, or references either of them through any chain of references.</summary>
    private static bool IsBuiltAgainstEngine(Assembly assembly, Dictionary<string, Assembly> byName, Dictionary<string, bool> known)
    {
        string? name = assembly.GetName().Name;
        if (name == null || assembly.IsDynamic) return true; // References unknown, so kept, as before
        if (known.TryGetValue(name, out bool result)) return result;
        if (name == typeof(Game).Assembly.GetName().Name || name == typeof(EditorUtils).Assembly.GetName().Name)
            return known[name] = true;

        known[name] = false; // Settles reference cycles
        foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
        {
            if (reference.Name == null || IsFrameworkName(reference.Name)) continue;
            // A reference that hasn't loaded can't be followed, so it might lead to the engine.
            if (!byName.TryGetValue(reference.Name, out Assembly? referenced) || IsBuiltAgainstEngine(referenced, byName, known))
                return known[name] = true;
        }
        return false;
    }

    /// <summary>Whether an assembly is part of .NET itself, rather than the engine, a library or a project.</summary>
    /// <param name="assembly">The assembly to check.</param>
    /// <returns><c>true</c> if the assembly belongs to .NET; otherwise <c>false</c>.</returns>
    private static bool IsFrameworkAssembly(Assembly assembly)
    {
        string? name = assembly.GetName().Name;
        return string.IsNullOrEmpty(name) || IsFrameworkName(name);
    }

    /// <summary>Whether an assembly name belongs to .NET itself.</summary>
    private static bool IsFrameworkName(string name)
        => name.StartsWith("System.", StringComparison.Ordinal) ||
           name.StartsWith("Microsoft.", StringComparison.Ordinal) ||
           name == "mscorlib" || name == "netstandard" || name == "WindowsBase";

    public static string GetHierarchyPath(GameObject go)
    {
        GameObject? parent = go.Parent;
        if (!parent.IsValid()) return "";
        var parts = new List<string>();
        while (parent.IsValid())
        {
            parts.Add(parent.Name);
            parent = parent.Parent;
        }
        parts.Reverse();
        return string.Join("/", parts);
    }

    public static void OpenUrl(string url)
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Process.StartAndForget("open", [url]);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                Process.StartAndForget("xdg-open", [url]);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Unable to open link: {ex.Message}");
        }
    }

    // Opens the file in its default application, where OpenFileSystemPath only shows it in the file manager.
    public static void OpenFile(string absPath)
    {
        if (File.Exists(absPath)) OpenUrl(Path.GetFullPath(absPath));
    }

    /// <summary>Shows a file or folder in the system's file manager. Tells the user if it can't be shown.</summary>
    public static void OpenFileSystemPath(string absPath)
    {
        try
        {
            // Normalize separators to the platform's native form
            absPath = Path.GetFullPath(absPath);
            if (!Path.Exists(absPath)) throw new FileNotFoundException($"Path not found: {absPath}");

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                if (Directory.Exists(absPath))
                    Process.StartAndForget("explorer.exe", [absPath]);
                else if (File.Exists(absPath))
                    Process.StartAndForget(new ProcessStartInfo("explorer.exe", $"/select,\"{absPath}\""));
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                Process.StartAndForget("open", ["-R", absPath]);
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                if (Directory.Exists(absPath))
                    Process.StartAndForget("xdg-open", [absPath]);
                else if (File.Exists(absPath))
                    Process.StartAndForget("xdg-open", [Path.GetDirectoryName(absPath)!]);
            }
        }
        catch (Exception ex)
        {
            Runtime.Debug.LogError($"Failed to show '{absPath}' in the file manager: {ex.Message}");
            Toasts.Error(Loc.Get("project.show_failed_title"), ex.Message);
        }
    }
}
