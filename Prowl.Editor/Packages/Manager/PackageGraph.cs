// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Prowl.Editor.Packages;

/// <summary>
/// Which packages something needs: everything reached from the roots (the manifest and the project's own packages)
/// through what each package depends on. Worked out whole from the packages each time, rather than kept up by every change.
/// </summary>
internal sealed class PackageGraph
{
    public static readonly PackageGraph Empty = new();

    private readonly HashSet<string> _wanted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Parent, PackageDependency? Declared)>> _requests = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a root or something reached from one needs <paramref name="name"/>.</summary>
    public bool IsWanted(string name) => _wanted.Contains(name);

    public IReadOnlyCollection<string> Wanted => _wanted;

    /// <summary>The wanted packages that need <paramref name="name"/>, in order.</summary>
    public IReadOnlyList<string> NeededBy(string name)
        => _requests.TryGetValue(name, out var requests) ? [.. requests.Select(r => r.Parent).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)] : [];

    /// <summary>What each package that needs <paramref name="name"/> asks for, where its package.json says.</summary>
    public IReadOnlyList<(string Parent, PackageDependency? Declared)> Requests(string name)
        => _requests.TryGetValue(name, out var requests) ? requests : [];

    /// <param name="edges">What a package depends on, with the dependency as declared when it is known.</param>
    public static PackageGraph Build(IEnumerable<string> roots, Func<string, IEnumerable<(string Name, PackageDependency? Declared)>> edges)
    {
        var graph = new PackageGraph();
        var queue = new Queue<string>();
        foreach (string root in roots)
            if (graph._wanted.Add(root)) queue.Enqueue(root);

        while (queue.TryDequeue(out string? name))
        {
            foreach ((string dependency, PackageDependency? declared) in edges(name))
            {
                if (dependency.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                if (!graph._requests.TryGetValue(dependency, out var requests)) graph._requests[dependency] = requests = [];
                requests.Add((name, declared));
                if (graph._wanted.Add(dependency)) queue.Enqueue(dependency);
            }
        }
        return graph;
    }
}
