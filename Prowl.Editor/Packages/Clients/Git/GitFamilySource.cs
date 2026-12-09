// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Runtime;

namespace Prowl.Editor.Packages;

public abstract class GitFamilySource : IPackageSource
{
    public abstract string Scheme { get; }
    public abstract string Normalize(string spec);
    public string Identity(string spec) => Parse(spec).Identity;
    public string? VersionIn(string spec) => Parse(spec).Ref;
    public abstract Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel);
    public abstract Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    public PackageDescriptor ReadManifest(string stagedFolder, ResolvedPackage package)
        => File.Exists(Path.Combine(stagedFolder, PackageDescriptor.FileName))
            ? StagedDescriptor.Read(stagedFolder, "This repo")
            : throw new PackageException($"This repo is not a Prowl package: it has no {PackageDescriptor.FileName}.");

    public Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText)
    {
        string? sub = Parse(package.Spec).SubPath;
        return entryPath =>
        {
            int slash = entryPath.IndexOf('/');
            if (slash < 0) return null;
            string inside = entryPath[(slash + 1)..];
            if (string.IsNullOrEmpty(sub)) return inside;
            return inside.StartsWith(sub + "/", StringComparison.Ordinal) ? inside[(sub.Length + 1)..] : null;
        };
    }

    protected abstract RepositoryLocator Parse(string spec);

    protected abstract Task<string> ResolveCommitAsync(RepositoryLocator l, string? reference, CancellationToken cancel);

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        RepositoryLocator l = Parse(spec);
        string? reference = PinOr(pin, l);
        string commit = await ResolveCommitAsync(l, reference, cancel);
        return new ResolvedPackage(Scheme, Normalize(spec), commit, reference);
    }

    protected static string? PinOr(string? pin, RepositoryLocator l) => string.IsNullOrWhiteSpace(pin) ? l.Ref : pin.Trim();

    protected static IReadOnlyList<string> Newest(IEnumerable<string> tags) => [.. PackageVersion.NewestFirst(tags)];
}
