// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>A package fetched and extracted into a staging folder, ready to be read and installed.</summary>
internal sealed record StagedPackage(string Name, ResolvedPackage Resolved, string ArchiveHash, long ArchiveBytes, string Folder, PackageMetadata Metadata);

/// <summary>Turns a request into a staged package. The resolver asks; the installer knows how (cache, fetch, extract).</summary>
internal interface IPackageStager
{
    Task<StagedPackage> StageAsync(string name, string spec, string? pin, CancellationToken cancel);
    void Discard(StagedPackage package);
}

/// <summary>One package in a resolved plan.</summary>
internal sealed record PlannedPackage(string Name, string Spec, string? Pin, StagedPackage Staged, IReadOnlyList<string> AddedFor,
    IReadOnlyList<(string Range, string Chain)>? Ranges = null);

/// <summary>
/// Collects requests from the manifest and from every package's dependencies. Each package gets one exact pin;
/// requests that cannot be combined are an error naming both chains, and nothing is installed.
/// </summary>
internal sealed class PackageResolver(IPackageStager stager)
{
    public const int MaxDepth = 16;
    public const int MaxPackages = 64;
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

    public const string Root = "(manifest)";

    private sealed class Node
    {
        public required string Name;
        public required string Spec;
        public required string Identity;
        public string? Pin;
        public required StagedPackage Staged;
        public readonly HashSet<string> Requesters = new(StringComparer.OrdinalIgnoreCase);
        public string FirstChain = "";
        public readonly List<(string Range, string Chain)> Ranges = [];
    }

    private sealed record Request(string Name, PackageDependency Dependency, string[] Path);

    /// <summary>
    /// Resolves <paramref name="roots"/> and everything they need. Returns the packages with dependencies first. A
    /// dependency that is already <paramref name="installed"/> from the same source starts from its installed version.
    /// </summary>
    public async Task<IReadOnlyList<PlannedPackage>> ResolveAsync(IEnumerable<KeyValuePair<string, PackageDependency>> roots, CancellationToken cancel,
        IReadOnlyDictionary<string, PackageLockEntry>? installed = null)
    {
        KeyValuePair<string, PackageDependency>[] rootList = [.. roots];
        var raised = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        // A package moved to another version may need other things, so the pass starts over with the new version
        // from the start; each start over raises a version, which bounds them.
        for (int pass = 0; pass <= MaxPackages; pass++)
        {
            IReadOnlyList<PlannedPackage>? plan = await ResolvePassAsync(rootList, raised, installed, cancel);
            if (plan != null) return plan;
        }
        throw new PackageException("Dependency versions kept changing while resolving. Pin the packages involved to versions that agree.");
    }

    private async Task<IReadOnlyList<PlannedPackage>?> ResolvePassAsync(KeyValuePair<string, PackageDependency>[] roots, Dictionary<string, string?> raised,
        IReadOnlyDictionary<string, PackageLockEntry>? installed, CancellationToken cancel)
    {
        var nodes = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        var edges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Request>(roots.Select(r => new Request(r.Key, r.Value, [Root])));

        try
        {
            while (queue.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                Request request = queue.Dequeue();
                string requester = request.Path[^1];
                string chain = string.Join(" > ", request.Path.Append(request.Name));

                if (request.Path.Length > MaxDepth)
                    throw new PackageException($"Dependencies nest deeper than {MaxDepth} levels at {chain}.");
                if (request.Path.Contains(request.Name, StringComparer.OrdinalIgnoreCase))
                    throw new PackageException($"Dependency cycle: {chain}.");

                IPackageSource source = PackageSources.For(request.Dependency.Source);
                string spec = source.Normalize(request.Dependency.Source);
                string identity = source.Identity(request.Dependency.Source);

                if (!edges.TryGetValue(requester, out List<string>? list)) edges[requester] = list = [];
                if (!list.Contains(request.Name, StringComparer.OrdinalIgnoreCase)) list.Add(request.Name);

                if (nodes.TryGetValue(request.Name, out Node? node))
                {
                    if (node.Identity != identity)
                        throw new PackageException($"'{request.Name}' is asked for from two places: {node.Spec} ({node.FirstChain}) and {spec} ({chain}).");
                    string? combined = source.Reconcile(node.Pin, request.Dependency.Version);
                    if (combined == null && !(node.Pin == null && request.Dependency.Version == null))
                        throw new PackageException($"'{request.Name}' is asked for at two versions: {Describe(node.Pin)} ({node.FirstChain}) and {Describe(request.Dependency.Version)} ({chain}).");
                    node.Requesters.Add(requester);
                    if (request.Dependency.Range != null) node.Ranges.Add((request.Dependency.Range, chain));
                    if (combined == node.Pin)
                    {
                        CheckRanges(node, source);
                        continue;
                    }

                    raised[request.Name] = combined;
                    foreach (Node n in nodes.Values) stager.Discard(n.Staged);
                    return null;
                }

                string sameRepo = nodes.Values.FirstOrDefault(n => n.Identity == identity)?.Name ?? "";
                if (sameRepo != "")
                    throw new PackageException($"'{request.Name}' and '{sameRepo}' are the same package ({spec}).");

                string? pin = request.Dependency.Version;
                if (raised.TryGetValue(request.Name, out string? higher))
                    pin = source.Reconcile(higher, pin) ?? pin;
                else if (requester != Root && installed?.GetValueOrDefault(request.Name) is { } have && have.Spec == spec)
                    pin = source.Reconcile(have.Pin, pin) ?? pin;
                StagedPackage staged = await stager.StageAsync(request.Name, spec, pin, cancel);
                // The package's own spelling names its folder, not the dependent's ("COM.A.LIB" for com.a.lib).
                node = new Node { Name = staged.Name, Spec = spec, Identity = identity, Pin = pin, Staged = staged, FirstChain = chain };
                node.Requesters.Add(requester);
                if (request.Dependency.Range != null) node.Ranges.Add((request.Dependency.Range, chain));
                nodes[request.Name] = node;
                CheckRanges(node, source);
                CheckLimits(nodes);
                Enqueue(node, queue, request.Path);
            }
        }
        catch
        {
            foreach (Node n in nodes.Values) stager.Discard(n.Staged);
            throw;
        }

        return Order(nodes, edges);
    }

    // The version that won must be one every dependent says it works with, or the install stops before anything is written.
    private static void CheckRanges(Node node, IPackageSource source)
    {
        string resolved = node.Staged.Resolved.Resolved;
        foreach ((string range, string chain) in node.Ranges)
            if (!source.Satisfies(resolved, range))
                throw new PackageException($"'{node.Name}' would be installed at {resolved} ({node.FirstChain}), but {chain} only works with {range}. Pick versions that agree, or drop one of the packages.");
    }

    private static void Enqueue(Node node, Queue<Request> queue, string[] parentPath)
    {
        string[] path = [.. parentPath, node.Name];
        foreach ((string name, PackageDependency dep) in node.Staged.Metadata.Dependencies)
            queue.Enqueue(new Request(name, dep, path));
    }

    private static void CheckLimits(Dictionary<string, Node> nodes)
    {
        if (nodes.Count > MaxPackages)
            throw new PackageException($"An install may bring in at most {MaxPackages} packages.");
        if (nodes.Values.Sum(n => n.Staged.ArchiveBytes) > MaxTotalBytes)
            throw new PackageException("An install may download at most 2 GB.");
    }

    private static string Describe(string? version) => version ?? "the default";

    private static List<PlannedPackage> Order(Dictionary<string, Node> nodes, Dictionary<string, List<string>> edges)
    {
        var result = new List<PlannedPackage>();
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Visit(string name)
        {
            if (!nodes.TryGetValue(name, out Node? node) || !done.Add(name)) return;
            if (edges.TryGetValue(name, out List<string>? deps))
                foreach (string dep in deps) Visit(dep);

            bool direct = node.Requesters.Contains(Root);
            string[] addedFor = direct ? [] : [.. node.Requesters.Order(StringComparer.OrdinalIgnoreCase)];
            result.Add(new PlannedPackage(node.Name, node.Spec, node.Pin, node.Staged, addedFor, [.. node.Ranges]));
        }

        foreach (string name in nodes.Keys.Order(StringComparer.OrdinalIgnoreCase)) Visit(name);
        return result;
    }
}
