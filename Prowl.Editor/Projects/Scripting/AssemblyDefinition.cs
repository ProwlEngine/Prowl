// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Marker asset produced by the assembly-definition importer so the .asmdef gets a main-asset type
/// and can use the normal type-keyed inspector (<see cref="AssemblyDefinition"/> data lives in the
/// file itself). It is editor-only and never shipped.
/// </summary>
public sealed class AssemblyDefinitionAsset : Prowl.Runtime.Asset { }

/// <summary>An assembly definition file discovered on disk, paired with its owning directory.</summary>
public sealed class AsmDefFile
{
    public required AssemblyDefinition Definition { get; init; }
    public required string FilePath { get; init; }

    /// <summary>Absolute directory that the asmdef governs (its own folder and all subfolders
    /// not claimed by a nested asmdef).</summary>
    public required string Directory { get; init; }

    public string Name => Definition.Name;
}

/// <summary>Discovery and ownership resolution for assembly definition files.</summary>
public static class AssemblyDefinitionDatabase
{
    public const string Extension = ".asmdef";

    /// <summary>A package's folder of this name beside an asmdef is compiled into that assembly as resources.</summary>
    public const string EmbeddedFolder = "Embedded";

    /// <summary>Whether a path under a folder of packages, or under one package, is in an asmdef's Embedded folder.</summary>
    internal static bool IsEmbedded(string root, string relative)
    {
        string[] segments = relative.Split('/', '\\');
        for (int i = 0; i < segments.Length - 1; i++)
            if (IsEmbeddedFolder(Path.Combine(root, string.Join('/', segments[..(i + 1)])))) return true;
        return false;
    }

    internal static bool IsEmbeddedFolder(string folder)
        => Path.GetFileName(folder) == EmbeddedFolder && Path.GetDirectoryName(folder) is { } parent
            && System.IO.Directory.Exists(parent) && System.IO.Directory.EnumerateFiles(parent, "*" + Extension).Any();

    /// <summary>The resources of a package's assembly, named by their path in its Embedded folder.</summary>
    internal static List<(string Name, string File)> EmbeddedResources(AsmDefFile asmdef)
    {
        string folder = Path.Combine(asmdef.Directory, EmbeddedFolder);
        return [.. Project.EnumerateVisible(folder)
            .Where(f => !f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Name: Path.GetRelativePath(folder, f).Replace('\\', '/'), File: f))
            .OrderBy(r => r.Name, StringComparer.Ordinal)];
    }

    /// <summary>Load every <c>.asmdef</c> under the project's Assets folder.</summary>
    public static List<AsmDefFile> LoadAll(Project project)
    {
        var result = new List<AsmDefFile>();
        foreach (string file in project.EnumerateContent("*" + Extension))
        {
            AssemblyDefinition def;
            try { def = AssemblyDefinition.ReadFromFile(file); }
            catch (Exception ex)
            {
                Runtime.Debug.LogError($"[AsmDef] Failed to parse '{Path.GetFileName(file)}': {ex.Message}");
                continue;
            }

            result.Add(new AsmDefFile
            {
                Definition = def,
                FilePath = file,
                Directory = Path.GetFullPath(Path.GetDirectoryName(file)!),
            });
        }

        return result;
    }

    /// <summary>
    /// Resolve which assembly definition owns a given script. A script belongs to the asmdef
    /// in the nearest ancestor directory; if none, it belongs to a default assembly (null).
    /// </summary>
    public static AsmDefFile? FindOwner(string scriptAbsolutePath, IReadOnlyList<AsmDefFile> asmdefs)
    {
        string scriptDir = Path.GetFullPath(Path.GetDirectoryName(scriptAbsolutePath)!);

        AsmDefFile? best = null;
        int bestLen = -1;
        foreach (AsmDefFile asm in asmdefs)
        {
            if (IsWithin(scriptDir, asm.Directory) && asm.Directory.Length > bestLen)
            {
                best = asm;
                bestLen = asm.Directory.Length;
            }
        }
        return best;
    }

    private static bool IsWithin(string path, string root)
    {
        if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return true;
        string rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return path.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }
}
