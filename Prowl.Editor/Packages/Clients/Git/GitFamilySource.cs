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

/// <summary>What git and GitHub sources share: packages in a repository folder, delivered as a zip with one wrapper folder.</summary>
public abstract class GitFamilySource : IPackageSource
{
    public abstract string Scheme { get; }
    public abstract string Normalize(string spec);
    public abstract string Identity(string spec);
    public virtual string? VersionIn(string spec) => null;
    public abstract Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel);
    public abstract Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel);
    public abstract Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel);

    public PackageDescriptor ReadManifest(string stagedFolder, ResolvedPackage package)
        => File.Exists(Path.Combine(stagedFolder, PackageDescriptor.FileName))
            ? StagedDescriptor.Read(stagedFolder, "This repo")
            : throw new PackageException($"This repo is not a Prowl package: it has no {PackageDescriptor.FileName}.");

    /// <summary>Drops the wrapper folder, and everything outside the spec's <c>?path=</c> folder.</summary>
    public Func<string, string?> MapEntries(ResolvedPackage package, IReadOnlyList<string> entryPaths, Func<string, string?> readText)
    {
        string? sub = SubPathOf(package.Spec);
        return entryPath =>
        {
            int slash = entryPath.IndexOf('/');
            if (slash < 0) return null;
            string inside = entryPath[(slash + 1)..];
            if (string.IsNullOrEmpty(sub)) return inside;
            return inside.StartsWith(sub + "/", StringComparison.Ordinal) ? inside[(sub.Length + 1)..] : null;
        };
    }

    protected abstract string? SubPathOf(string spec);

    protected static string? PinOrDefault(string? pin) => string.IsNullOrWhiteSpace(pin) ? null : pin.Trim();

    protected static IReadOnlyList<string> Newest(IEnumerable<string> tags) => [.. PackageVersion.NewestFirst(tags)];
}
