// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Reflection;

using Prowl.Graphite.Rendering;
using Prowl.Runtime.Resources;

using GTexture = Prowl.Graphite.Texture;

namespace Prowl.Runtime;

/// <summary>
/// The shader includes that shaders share, such as Prowl's own as <c>Prowl/Name.glsl</c>, and the named
/// default textures its Properties blocks use beyond Graphite's own (white, black, gray, normal).
/// </summary>
public static class BuiltInShaders
{
    // Copy on write, as shaders compile on other threads.
    private static volatile IncludeRoot[] s_roots = [new("Prowl/", typeof(BuiltInShaders).Assembly, "Assets/Defaults/Shaders")];

    private sealed record IncludeRoot(string Prefix, Assembly Assembly, string Folder);

    private static readonly List<GTexture> s_defaults = [];

    /// <summary>Lets shaders include the files embedded in an assembly's folder, by this prefix such as "Foo/". Two can share one.</summary>
    public static void AddIncludeRoot(string prefix, Assembly assembly, string resourceFolder)
    {
        IncludeRoot root = new(prefix, assembly, resourceFolder.Replace('\\', '/').Trim('/'));
        // Replaced rather than added again when a hot reload registers the new build.
        string? name = assembly.GetName().Name;
        s_roots = [.. Array.FindAll(s_roots, r => r.Prefix != prefix || r.Folder != root.Folder || r.Assembly.GetName().Name != name), root];
    }

    /// <summary>Whether an include is one of these, by its prefix.</summary>
    internal static bool IsBuiltIn(string name) => Array.Exists(s_roots, root => name.StartsWith(root.Prefix, StringComparison.Ordinal));

    /// <summary>The source of a built-in include, null for any other name.</summary>
    internal static string? Resolve(string name)
    {
        foreach (IncludeRoot root in s_roots)
        {
            if (!name.StartsWith(root.Prefix, StringComparison.Ordinal)) continue;
            string path = $"{root.Folder}/{name[root.Prefix.Length..]}";
            if (EmbeddedResources.Exists(path, root.Assembly)) return EmbeddedResources.ReadAllText(path, root.Assembly);
        }
        return null;
    }

    /// <summary>Every include, as shaders write it.</summary>
    internal static IEnumerable<string> IncludeNames()
    {
        foreach (IncludeRoot root in s_roots)
        {
            // MSBuild names resources with dots unless given a LogicalName.
            string slashed = root.Folder + "/", dotted = slashed.Replace('/', '.');
            foreach (string resource in root.Assembly.GetManifestResourceNames())
            {
                if (!resource.EndsWith(".glsl", StringComparison.OrdinalIgnoreCase)) continue;
                string name = resource.Replace('\\', '/');
                int at = name.IndexOf(slashed, StringComparison.Ordinal);
                if (at < 0) at = name.IndexOf(dotted, StringComparison.Ordinal);
                if (at >= 0) yield return root.Prefix + name[(at + slashed.Length)..];
            }
        }
    }

    internal static void RegisterDefaults(Renderer renderer)
    {
        Register(renderer, "surface", 0, 255, 0, 255);
        Register(renderer, "emission", 0, 0, 0, 255);
        Register(renderer, "gray18", 45, 45, 45, 255);
    }

    private static void Register(Renderer renderer, string name, byte r, byte g, byte b, byte a)
    {
        GTexture texture = renderer.Device.ResourceFactory.CreateTexture(Graphite.TextureDescription.Texture2D(1, 1, 1, 1, Graphite.PixelFormat.R8_G8_B8_A8_UNorm, Graphite.TextureUsage.Sampled));
        texture.Name = $"Prowl default {name}";
        renderer.Device.UpdateTexture<byte>(texture, [r, g, b, a]);
        renderer.Textures.RegisterDefault(name, texture);
        s_defaults.Add(texture);
    }

    internal static void Release()
    {
        foreach (GTexture texture in s_defaults) texture.Dispose();
        s_defaults.Clear();
    }
}
