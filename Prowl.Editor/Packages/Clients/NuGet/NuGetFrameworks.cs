// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.Linq;

using NuGet.Frameworks;

using static NuGet.Frameworks.FrameworkConstants.FrameworkIdentifiers;

namespace Prowl.Editor.Packages;

public static class NuGetFrameworks
{
    public const string ScriptFramework = "net11.0";

    // The nearest .NET or .NET Standard folder; platform ones (net8.0-windows) need a platform the scripts don't target.
    public static string? BestMatch(IEnumerable<string> available, string target)
    {
        List<(string Raw, NuGetFramework Framework)> candidates = [.. available.Where(a => !a.Contains('-'))
            .Select(a => (a, NuGetFramework.Parse(a))).Where(c => c.Item2.Framework is NetCoreApp or NetStandard)];
        NuGetFramework? best = new FrameworkReducer().GetNearest(NuGetFramework.Parse(target), candidates.Select(c => c.Framework));
        return best == null ? null : candidates.First(c => c.Framework.Equals(best)).Raw;
    }
}
