// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

using Prowl.Echo;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// A managed or native plugin discovered under a <c>Plugins/</c> folder. Managed plugins are
/// referenced by user code and copied next to the player; native plugins are copied into the
/// platform-specific <c>runtimes/{rid}/native</c> layout.
/// </summary>
public sealed class PluginInfo
{
    /// <summary>Meta setting keys (stored in the asset's .meta Settings compound).</summary>
    public static class Keys
    {
        public const string EditorOnly = "editorOnly";
        public const string AutoReferenced = "autoReferenced";
        public const string AnyPlatform = "anyPlatform";
        public const string Windows = "platWindows";
        public const string Linux = "platLinux";
        public const string MacOS = "platMacOS";
        public const string Cpu = "cpu"; // "AnyCPU" | "x64" | "arm64"
        public const string PlatformChosen = "platformChosen";
    }

    public required string AbsolutePath { get; init; }
    public string FileName => Path.GetFileName(AbsolutePath);

    /// <summary>True for native libraries (.so/.dylib, or a .dll without a managed assembly header).</summary>
    public required bool IsNative { get; init; }

    /// <summary>Plugin is available only inside the editor and never shipped in a build.</summary>
    public required bool EditorOnly { get; init; }

    /// <summary>Managed plugins only: whether user assemblies reference it automatically.</summary>
    public bool AutoReferenced { get; init; } = true;

    /// <summary>When true the plugin applies to every player platform.</summary>
    public bool AnyPlatform { get; init; } = true;

    /// <summary>Explicit player platforms (only consulted when <see cref="AnyPlatform"/> is false).</summary>
    public HashSet<string> Platforms { get; init; } = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Native CPU architecture: "x64", "arm64", or "AnyCPU".</summary>
    public string Cpu { get; init; } = "x64";

    /// <summary>True when <see cref="Cpu"/> was taken from the runtimes folder the native sits in.</summary>
    public bool CpuFromRuntimeFolder { get; init; }

    public bool IsManaged => !IsNative;

    /// <summary>Whether the editor on this machine takes this plugin.</summary>
    public bool LoadsInEditor => AnyPlatform || Platforms.Contains(BuildPlatforms.Host);

    /// <summary>Whether this plugin runs on the given CPU architecture.</summary>
    public bool RunsOn(string architecture)
        => Cpu.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase) || Cpu.Equals(architecture, StringComparison.OrdinalIgnoreCase);

    internal PluginInfo WithEditorOnly() => new()
    {
        AbsolutePath = AbsolutePath, IsNative = IsNative, EditorOnly = true, AutoReferenced = AutoReferenced,
        AnyPlatform = AnyPlatform, Platforms = Platforms, Cpu = Cpu, CpuFromRuntimeFolder = CpuFromRuntimeFolder,
    };

    /// <summary>Whether this plugin should be shipped when building for the given player platform.</summary>
    /// <remarks>
    /// "Any platform" is taken literally for a managed assembly and not for a native one, because a
    /// native library's extension already states which platform it is for. Without that, a .dll left at
    /// the default ships inside every Linux and macOS build.
    /// </remarks>
    public bool AppliesToBuild(string platform)
    {
        if (EditorOnly) return false;
        if (!AnyPlatform) return Platforms.Contains(platform);

        return ImpliedPlatform() is not { } implied
            || implied.Equals(platform, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The platform this file's extension implies, or null when it implies nothing.</summary>
    public string? ImpliedPlatform()
    {
        if (!IsNative) return null;

        return Path.GetExtension(AbsolutePath).ToLowerInvariant() switch
        {
            ".dll" => BuildPlatforms.Windows,
            ".so" => BuildPlatforms.Linux,
            ".dylib" => BuildPlatforms.MacOS,
            _ => null,
        };
    }

    /// <summary>Runtime identifier this native plugin maps to for a given player platform.</summary>
    /// <param name="buildArchitecture">The architecture being built, where a plugin for any CPU goes.</param>
    public string RuntimeIdentifierFor(string platform, string buildArchitecture = "x64")
    {
        // Case insensitive because platform names travel through target metadata and project files, and
        // a mismatch here silently files a macOS plugin under runtimes/win-x64 where nothing looks.
        string prefix =
            platform.Equals(BuildPlatforms.Linux, StringComparison.OrdinalIgnoreCase) ? "linux" :
            platform.Equals(BuildPlatforms.MacOS, StringComparison.OrdinalIgnoreCase) ? "osx" :
            "win";
        string arch = Cpu.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase) ? buildArchitecture
            : Cpu.Equals("arm64", StringComparison.OrdinalIgnoreCase) ? "arm64" : "x64";
        return $"{prefix}-{arch}";
    }
}

/// <summary>
/// Marker asset produced by the plugin importer so a plugin gets a main-asset type and uses the
/// normal type-keyed inspector. The plugin's settings live in its .meta (a binary DLL can't carry
/// them like a text .asmdef does). Editor-only; never shipped as a runtime asset.
/// </summary>
public sealed class PluginAsset : Prowl.Runtime.Asset { }

/// <summary>Scans a project for plugins and applies the Plugins-folder convention.</summary>
public static class PluginScanner
{
    private static readonly string[] s_extensions = [".dll", ".so", ".dylib"];

    /// <summary>
    /// Find every plugin under a <c>Plugins/</c> folder in the project's Assets directory.
    /// DLLs outside a Plugins folder are ignored (treated as build artefacts, not plugins).
    /// </summary>
    /// <param name="editorOnlyPackages">The editor-only packages, read from the manifest when null.</param>
    public static List<PluginInfo> ScanAll(Project project, HashSet<string>? editorOnlyPackages = null)
    {
        var result = new List<PluginInfo>();
        var roots = new List<string> { project.AssetsPath };
        foreach (string package in project.PackageFolders())
            roots.Add(package);
        editorOnlyPackages ??= EditorOnlyPackages(project);

        foreach (string root in roots)
        {
            string relativeBase = root == project.AssetsPath ? root : project.PackagesPath;
            foreach (string file in Project.EnumerateVisible(root))
            {
                string ext = Path.GetExtension(file);
                if (!s_extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    continue;

                string relative = Path.GetRelativePath(relativeBase, file);
                string[] segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!segments.Any(s => s.Equals("Plugins", StringComparison.OrdinalIgnoreCase)))
                    continue; // only files inside a Plugins/ folder are plugins

                PluginInfo plugin = Build(file, segments, ext);
                if (root != project.AssetsPath && editorOnlyPackages.Contains(segments[0]) && !plugin.EditorOnly)
                    plugin = plugin.WithEditorOnly();
                result.Add(plugin);
            }
        }

        return result;
    }

    /// <summary>
    /// The plugins a build of this platform and architecture ships. A native of another CPU is left out
    /// when its CPU came from a runtimes folder or another plugin of its file name matches the build.
    /// </summary>
    public static List<PluginInfo> ForBuild(IEnumerable<PluginInfo> plugins, string platform, string architecture)
    {
        List<PluginInfo> applicable = plugins.Where(p => p.AppliesToBuild(platform)).ToList();
        var matched = applicable.Where(p => p.IsNative && p.RunsOn(architecture))
            .Select(p => p.FileName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return applicable
            .Where(p => !p.IsNative || p.RunsOn(architecture) || (!p.CpuFromRuntimeFolder && !matched.Contains(p.FileName)))
            .ToList();
    }

    /// <summary>
    /// The managed plugin of each file name the editor loads and scripts compile against: the first that loads in this
    /// editor, else the first of its name. Two that differ and would both load in the editor are an error.
    /// </summary>
    public static (Dictionary<string, PluginInfo> Chosen, string? Error, List<string> Warnings) ChooseManaged(IEnumerable<PluginInfo> plugins)
    {
        var chosen = new Dictionary<string, PluginInfo>(StringComparer.OrdinalIgnoreCase);
        string? error = null;
        var warnings = new List<string>();

        foreach (IGrouping<string, PluginInfo> group in plugins.Where(p => p.IsManaged).GroupBy(p => p.FileName, StringComparer.OrdinalIgnoreCase))
        {
            PluginInfo pick = group.FirstOrDefault(p => p.LoadsInEditor) ?? group.First();
            chosen[group.Key] = pick;

            foreach (PluginInfo other in group)
            {
                if (ReferenceEquals(other, pick) || SameBytes(pick.AbsolutePath, other.AbsolutePath)) continue;
                if (pick.LoadsInEditor && other.LoadsInEditor)
                    error ??= $"The plugins {pick.AbsolutePath} and {other.AbsolutePath} have the same name. Remove or rename one of them.";
                else
                    warnings.Add($"The plugin {other.AbsolutePath} has the same name as {pick.AbsolutePath}, which is used in its place.");
            }
        }

        return (chosen, error, warnings);
    }

    private static bool SameBytes(string a, string b)
    {
        try
        {
            if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
            return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The editor-only packages. Throws InvalidOperationException when the manifest can't be read.</summary>
    internal static HashSet<string> EditorOnlyPackages(Project project)
        => Packages.ProjectManifest.LoadEditorOnly(Path.Combine(project.PackagesPath, "manifest.json"));

    private static PluginInfo Build(string file, string[] segments, string ext)
    {
        bool underEditor = segments.Any(s => s.Equals("Editor", StringComparison.OrdinalIgnoreCase));
        bool isNative = !ext.Equals(".dll", StringComparison.OrdinalIgnoreCase) || !IsManagedAssembly(file);

        // Defaults; overridden by any values stored in the .meta companion.
        bool editorOnly = underEditor;
        bool autoReferenced = true;
        bool anyPlatform = true;
        var platforms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string cpu = "x64";
        bool platformChosen = false;
        bool cpuFromFolder = false;

        string metaPath = MetaFile.GetMetaPath(file);
        if (File.Exists(metaPath))
        {
            try
            {
                EchoObject? settings = MetaFile.Read(metaPath).Settings;
                if (settings != null)
                {
                    if (settings.TryGet(PluginInfo.Keys.EditorOnly, out EchoObject? eo)) editorOnly = underEditor || eo.BoolValue;
                    if (settings.TryGet(PluginInfo.Keys.AutoReferenced, out EchoObject? arf)) autoReferenced = arf.BoolValue;
                    if (settings.TryGet(PluginInfo.Keys.AnyPlatform, out EchoObject? ap)) anyPlatform = ap.BoolValue;
                    if (settings.TryGet(PluginInfo.Keys.Windows, out EchoObject? w) && w.BoolValue) platforms.Add(BuildPlatforms.Windows);
                    if (settings.TryGet(PluginInfo.Keys.Linux, out EchoObject? l) && l.BoolValue) platforms.Add(BuildPlatforms.Linux);
                    if (settings.TryGet(PluginInfo.Keys.MacOS, out EchoObject? m) && m.BoolValue) platforms.Add(BuildPlatforms.MacOS);
                    if (settings.TryGet(PluginInfo.Keys.Cpu, out EchoObject? c) && !string.IsNullOrWhiteSpace(c.StringValue)) cpu = c.StringValue;
                    if (settings.TryGet(PluginInfo.Keys.PlatformChosen, out EchoObject? pc)) platformChosen = pc.BoolValue;
                }
            }
            catch { /* fall back to defaults */ }
        }

        // A NuGet package lays natives out as runtimes/<rid>/native, which names their platform and CPU unless the meta
        // was changed from its defaults.
        bool platformDefaults = !platformChosen && anyPlatform && platforms.Count == 0 && cpu.Equals("x64", StringComparison.OrdinalIgnoreCase);
        if (isNative && platformDefaults && RuntimeFolder(segments) is ({ } platform, { } arch))
        {
            anyPlatform = false;
            platforms.Add(platform);
            cpu = arch;
            cpuFromFolder = true;
        }

        return new PluginInfo
        {
            AbsolutePath = file,
            IsNative = isNative,
            EditorOnly = editorOnly,
            AutoReferenced = autoReferenced,
            AnyPlatform = anyPlatform,
            Platforms = platforms,
            Cpu = cpu,
            CpuFromRuntimeFolder = cpuFromFolder,
        };
    }

    // The platform and CPU of a runtimes/<os>-<arch>/native or runtimes/<os>/native folder, or nulls when the file isn't in one.
    private static (string? Platform, string? Cpu) RuntimeFolder(string[] segments)
    {
        int at = Array.FindLastIndex(segments, s => s.Equals("runtimes", StringComparison.OrdinalIgnoreCase));
        if (at < 0 || at + 2 >= segments.Length || !segments[at + 2].Equals("native", StringComparison.OrdinalIgnoreCase)) return (null, null);
        string[] rid = segments[at + 1].ToLowerInvariant().Split('-');
        string? platform = rid[0] switch
        {
            "win" => BuildPlatforms.Windows,
            "linux" => BuildPlatforms.Linux,
            "osx" => BuildPlatforms.MacOS,
            _ => null,
        };
        // An OS only rid, like the universal binaries of osx, runs on any CPU of that OS.
        string? cpu = rid.Length == 1 ? "AnyCPU" : rid.Length == 2 && rid[1] is "x64" or "arm64" ? rid[1] : null;
        return platform == null || cpu == null ? (null, null) : (platform, cpu);
    }

    /// <summary>True when the file is a managed .NET assembly (false for native libraries).</summary>
    public static bool IsManagedAssembly(string path)
    {
        try
        {
            AssemblyName.GetAssemblyName(path);
            return true;
        }
        catch (BadImageFormatException) { return false; } // native binary
        catch (FileLoadException) { return true; }         // already loaded => was managed
        catch { return false; }
    }
}
