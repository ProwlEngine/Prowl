// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

namespace Prowl.Ember.Weavers;

/// <summary>
/// Loads the weavers in a weaver assembly. Each version of a file gets a context of its own, where this contract and
/// Mono.Cecil are always the host's copies, so a weaver that ships its own still hands the host types it knows.
/// </summary>
public static class WeaverLoader
{
    private static readonly Dictionary<string, Assembly> s_loaded = new(StringComparer.Ordinal);
    private static readonly Assembly s_contract = typeof(IWeaver).Assembly;
    private static readonly Assembly s_cecil = typeof(Mono.Cecil.ModuleDefinition).Assembly;

    /// <summary>
    /// The weavers <paramref name="path"/> defines, new instances each call. A file that isn't a .NET assembly or doesn't
    /// reference this contract is a helper and gives none; one that does but can't be loaded is an error.
    /// </summary>
    public static IReadOnlyList<IWeaver> Load(string path, List<WeaveDiagnostic> diagnostics)
    {
        if (!ReferencesContract(path)) return [];

        string file = Path.GetFileName(path);
        try
        {
            Assembly assembly;
            lock (s_loaded)
            {
                // Keyed by every assembly beside it too, so an updated helper gets a fresh context, not the old one.
                string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
                string key = Path.GetFullPath(path) + "|" + FolderStamp(dir, "*.dll");
                if (!s_loaded.TryGetValue(key, out assembly!))
                    s_loaded[key] = assembly = new WeaverContext(dir).LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
            }

            var weavers = new List<IWeaver>();
            foreach (Type type in assembly.GetTypes())
            {
                if (type.IsAbstract || !typeof(IWeaver).IsAssignableFrom(type) || type.GetCustomAttribute<WeaverAttribute>() == null) continue;
                if (type.GetConstructor(Type.EmptyTypes) == null)
                {
                    diagnostics.Add(new WeaveDiagnostic(true, $"The weaver {type.FullName} in {file} needs a public parameterless constructor."));
                    continue;
                }
                weavers.Add((IWeaver)Activator.CreateInstance(type)!);
            }
            return weavers;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            string why = ex is ReflectionTypeLoadException load ? string.Join("; ", load.LoaderExceptions.Select(e => e?.Message).Distinct()) : ex.Message;
            diagnostics.Add(new WeaveDiagnostic(true, $"The weavers in {file} could not be loaded: {why}"));
            return [];
        }
    }

    // Each file by name, time and size, so one replaced in place gives a new stamp.
    internal static string FolderStamp(string folder, string pattern)
        => string.Join("|", Directory.EnumerateFiles(folder, pattern).Order(StringComparer.Ordinal)
            .Select(f => new FileInfo(f)).Select(f => $"{f.Name}:{f.LastWriteTimeUtc.Ticks}:{f.Length}"));

    private static bool ReferencesContract(string path)
    {
        try
        {
            using FileStream stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return false;
            MetadataReader metadata = pe.GetMetadataReader();
            string contract = s_contract.GetName().Name!;
            return metadata.AssemblyReferences.Any(r => metadata.GetString(metadata.GetAssemblyReference(r).Name) == contract);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class WeaverContext(string directory) : AssemblyLoadContext("Weaver: " + directory)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == s_contract.GetName().Name) return s_contract;
            if (name.Name == s_cecil.GetName().Name) return s_cecil;
            if (name.Name != null && name.Name.StartsWith("Mono.Cecil.", StringComparison.Ordinal))
                return (GetLoadContext(s_cecil) ?? Default).LoadFromAssemblyName(name);
            string beside = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(beside) ? LoadFromStream(new MemoryStream(File.ReadAllBytes(beside))) : null;
        }
    }
}
