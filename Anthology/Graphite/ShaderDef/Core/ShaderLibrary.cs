using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace Prowl.Graphite.ShaderDef;


/// <summary>
/// Shader files any include can reach by a name starting with "Graphite/". Assemblies register their embedded resources
/// named that way, so the renderer and the compiler each ship part of the library.
/// </summary>
public static class ShaderLibrary
{
    /// <summary>Prefix every library file name starts with.</summary>
    public const string Prefix = "Graphite/";

    private static readonly ConcurrentDictionary<string, string> s_files = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Assembly, bool> s_assemblies = new();


    /// <summary>
    /// Adds every embedded resource of the assembly whose name starts with the prefix, except binary data files. Repeat
    /// calls do nothing.
    /// </summary>
    /// <param name="assembly">The assembly whose embedded resources are added.</param>
    public static void Register(Assembly assembly)
    {
        if (s_assemblies.ContainsKey(assembly))
            return;

        foreach (string resource in assembly.GetManifestResourceNames())
        {
            if (!resource.StartsWith(Prefix, StringComparison.Ordinal) || IsBinaryData(resource))
                continue;

            using Stream stream = assembly.GetManifestResourceStream(resource)!;
            using StreamReader reader = new(stream);
            s_files[resource.Replace('\\', '/')] = reader.ReadToEnd();
        }
        s_assemblies.TryAdd(assembly, true);
    }


    /// <summary>
    /// Whether a resource holds binary data, such as a lookup table, rather than shader source.
    /// </summary>
    private static bool IsBinaryData(string resource) => resource.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);


    /// <summary>Source of a library file, or null when no registered assembly has it.</summary>
    public static string? Get(string name) => s_files.TryGetValue(name, out string? source) ? source : null;

    /// <summary>Name of every registered library file, such as "Graphite/Core.glsl".</summary>
    public static IEnumerable<string> Names => s_files.Keys;
}
