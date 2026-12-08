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

    /// <summary>
    /// What the wanted packages asking for <paramref name="name"/> from the source of <paramref name="spec"/> agree on,
    /// with <paramref name="also"/> asked first. Requests from another source are left out.
    /// </summary>
    public VersionChoice? Choose(string name, string spec, params (string By, PackageDependency Dep)[] also)
        => VersionChoice.Combine(name, spec, [.. also, .. Requests(name).Where(r => r.Declared != null).Select(r => (r.Parent, r.Declared!))]);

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

/// <summary>One package's version as every request for it from one source combines: one pin, and each requester's range.</summary>
internal sealed record VersionChoice(string Name, string Spec, string? Pin, IReadOnlyList<(string Range, string By)> Ranges, string? Conflict)
{
    /// <summary>Combines the requests from the same source as <paramref name="spec"/>. Its scheme must be readable.</summary>
    public static VersionChoice? Combine(string name, string spec, IEnumerable<(string By, PackageDependency Dep)> requests)
    {
        IPackageSource source = PackageSources.For(spec);
        string identity = source.Identity(spec);
        string? pin = null, pinBy = null, conflict = null;
        var ranges = new List<(string, string)>();
        foreach ((string by, PackageDependency dep) in requests)
        {
            if (PackageSources.IdentityOf(dep.Source) != identity) continue;
            if (dep.Range != null) ranges.Add((dep.Range, by));
            if (pinBy == null) { (pin, pinBy) = (dep.Version, by); continue; }
            string? both = source.Reconcile(pin, dep.Version);
            if (both == null && (pin != null || dep.Version != null))
                conflict ??= $"'{name}' is asked for at two versions: {pin ?? "the default"} ({pinBy}) and {dep.Version ?? "the default"} ({by}).";
            else if (both != pin) (pin, pinBy) = (both, by);
        }
        return pinBy == null ? null : new VersionChoice(name, spec, pin, ranges, conflict);
    }

    /// <summary>Throws the conflict, or the first range <paramref name="resolved"/> is outside of.</summary>
    public void Check(string resolved)
    {
        if (Conflict != null) throw new PackageException(Conflict);
        foreach ((string range, string by) in Unmet(resolved).Take(1))
            throw new PackageException($"'{Name}' would be at {resolved}, but {by} only works with {range}. Pick versions that agree, or drop one of the packages.");
    }

    public IEnumerable<(string Range, string By)> Unmet(string resolved)
    {
        IPackageSource source = PackageSources.For(Spec);
        return Ranges.Where(r => !source.Satisfies(resolved, r.Range));
    }
}
