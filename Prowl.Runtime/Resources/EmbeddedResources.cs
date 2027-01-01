// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace Prowl.Runtime.Resources;

/// <summary>
/// Loads embedded resources, from the Prowl.Runtime assembly unless told another.
/// </summary>
internal static class EmbeddedResources
{
    /// <summary>
    /// Gets an embedded resource stream by path
    /// </summary>
    public static Stream GetStream(string resourcePath, Assembly? assembly = null)
    {
        assembly ??= typeof(EmbeddedResources).Assembly;
        if (!TryGetResourceName(resourcePath, assembly, out string? resourceName) || resourceName == null)
            throw new FileNotFoundException($"Embedded resource '{resourcePath}' not found.");

        return assembly.GetManifestResourceStream(resourceName)
            ?? throw new FileNotFoundException($"Failed to load embedded resource '{resourceName}'.");
    }

    /// <summary>
    /// Reads an embedded resource as text
    /// </summary>
    public static string ReadAllText(string resourcePath, Assembly? assembly = null)
    {
        using Stream stream = GetStream(resourcePath, assembly);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Checks if an embedded resource exists
    /// </summary>
    public static bool Exists(string resourcePath, Assembly? assembly = null)
    {
        return TryGetResourceName(resourcePath, assembly ?? typeof(EmbeddedResources).Assembly, out _);
    }

    private static bool TryGetResourceName(string resourcePath, Assembly assembly, out string? resourceName)
    {
        resourceName = null;

        // Normalize path separators
        resourcePath = resourcePath.Replace('\\', '/');

        string[] resourceNames = assembly.GetManifestResourceNames();

        // Try exact match first
        resourceName = resourceNames.FirstOrDefault(r => r.Replace('\\', '/') == resourcePath)
                    ?? resourceNames.FirstOrDefault(r => r.Replace('\\', '/').EndsWith(resourcePath, StringComparison.OrdinalIgnoreCase) ||
                                                         r.Replace('\\', '/').EndsWith("." + resourcePath.Split('/').Last(), StringComparison.OrdinalIgnoreCase))
                    ?? resourceNames.FirstOrDefault(r => r.EndsWith(Path.GetFileName(resourcePath), StringComparison.OrdinalIgnoreCase));

        return resourceName != null;
    }
}
