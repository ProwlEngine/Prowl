// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Prowl.Editor.Packages;

/// <summary>Picking the build of a package that suits the editor's target framework, the way NuGet does for the common cases.</summary>
public static class NuGetFrameworks
{
    /// <summary>The framework user scripts build for.</summary>
    public const string ScriptFramework = "net11.0";

    /// <summary>
    /// The best of <paramref name="available"/> (NuGet folder names such as <c>net8.0</c>, <c>netstandard2.0</c>) for a
    /// project targeting <paramref name="target"/>: the newest <c>netX.Y</c> not above it, else the newest .NET Standard.
    /// Null when nothing is compatible.
    /// </summary>
    public static string? BestMatch(IEnumerable<string> available, string target)
    {
        Version? targetVersion = ParseNet(target);
        string? best = null;
        int bestRank = -1;
        Version bestVersion = new(0, 0);

        foreach (string raw in available)
        {
            string tfm = raw.ToLowerInvariant();
            if (tfm.Contains('-')) continue; // net8.0-windows and the like need a platform the script projects do not target
            int rank;
            Version? version;
            if ((version = ParseNet(tfm)) != null)
            {
                if (targetVersion == null || version > targetVersion) continue;
                rank = 2;
            }
            else if (tfm.StartsWith("netstandard", StringComparison.Ordinal) && Version.TryParse(tfm["netstandard".Length..], out version))
            {
                if (version > new Version(2, 1)) continue;
                rank = 1;
            }
            else continue;

            if (rank > bestRank || rank == bestRank && version > bestVersion)
            {
                best = raw;
                bestRank = rank;
                bestVersion = version;
            }
        }
        return best;
    }

    /// <summary>A nuspec framework name (<c>.NETStandard2.0</c>, <c>.NETStandard,Version=v2.0</c>, <c>net8.0</c>) in folder form, lowercase.</summary>
    public static string Normalize(string framework)
    {
        string f = framework.Trim().ToLowerInvariant();
        if (f.Contains(',') && NuGet.Frameworks.NuGetFramework.Parse(f) is { IsUnsupported: false } parsed) return parsed.GetShortFolderName();
        if (f.StartsWith(".netstandard", StringComparison.Ordinal)) return "netstandard" + f[".netstandard".Length..];
        if (f.StartsWith(".netcoreapp", StringComparison.Ordinal)) return "netcoreapp" + f[".netcoreapp".Length..];
        return f.TrimStart('.');
    }

    // net5.0 and later (netcoreapp3.1 counts as 3.1), with any platform suffix (net8.0-windows) left out.
    private static Version? ParseNet(string tfm)
    {
        string t = tfm.ToLowerInvariant();
        int dash = t.IndexOf('-');
        if (dash >= 0) t = t[..dash];
        if (t.StartsWith("netcoreapp", StringComparison.Ordinal)) t = t["netcoreapp".Length..];
        else if (t.StartsWith("net", StringComparison.Ordinal) && !t.StartsWith("netstandard", StringComparison.Ordinal) && t.Contains('.'))
            return Version.TryParse(t[3..], out Version? net) && net.Major >= 5 ? net : null;
        else return null;
        return Version.TryParse(t, out Version? v) ? v : null;
    }
}
