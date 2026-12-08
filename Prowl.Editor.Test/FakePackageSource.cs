// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

using Prowl.Editor.Packages;

namespace Prowl.Editor.Test;

/// <summary>A source that serves zips made in memory, for tests of the core.</summary>
internal sealed class FakePackageSource : IPackageSource
{
    private readonly Dictionary<string, Dictionary<string, string>> _versions = new(StringComparer.OrdinalIgnoreCase);

    public FakePackageSource() => PackageSources.Providers.Enable("fake");

    public string Scheme => "fake";
    public int FetchCount { get; private set; }
    public bool Offline { get; set; }
    public bool CombinesToHighest { get; set; }
    /// <summary>A comment written into every archive, to change its bytes but not its files.</summary>
    public string? ArchiveComment { get; set; }

    public string? Reconcile(string? a, string? b)
    {
        if (!CombinesToHighest) return string.Equals(a, b, StringComparison.Ordinal) ? a : null;
        if (a == null) return b;
        if (b == null) return a;
        return PackageVersion.TryParse(a, out PackageVersion x) && PackageVersion.TryParse(b, out PackageVersion y) ? (x.CompareTo(y) >= 0 ? a : b) : null;
    }

    /// <summary>Publishes a version of a package: <paramref name="files"/> maps entry paths to text.</summary>
    public void Publish(string name, string version, Dictionary<string, string> files)
        => _versions[$"{name}@{version}"] = files;

    /// <summary>Addresses containing this are refused by <see cref="Normalize"/>.</summary>
    public string? RefusedAddress { get; set; }

    /// <summary>Makes Normalize throw an unexpected exception.</summary>
    public bool Broken { get; set; }

    public string Normalize(string spec)
    {
        if (Broken) throw new InvalidOperationException("broken");
        if (RefusedAddress != null && spec.Contains(RefusedAddress, StringComparison.Ordinal)) throw new PackageException("This address is refused.");
        return "fake:" + PackageSources.AddressOf(spec).Trim().ToLowerInvariant();
    }

    /// <summary>An exception thrown when listing the versions of a spec, or null.</summary>
    public Func<string, Exception?>? ListFailure { get; set; }

    /// <summary>A range is versions joined by '|'.</summary>
    public bool Satisfies(string resolved, string range) => range.Split('|').Any(v => resolved.EndsWith("@" + v, StringComparison.Ordinal));

    public TaskCompletionSource? ListGate { get; set; }

    public async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        if (ListGate != null) await ListGate.Task;
        if (ListFailure?.Invoke(spec) is { } failure) throw failure;
        string name = PackageSources.AddressOf(Normalize(spec));
        return [.. _versions.Keys.Where(k => k.StartsWith(name + "@")).Select(k => k[(name.Length + 1)..])];
    }

    public TaskCompletionSource? ResolveGate { get; set; }

    public async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        if (ResolveGate != null) await ResolveGate.Task.WaitAsync(cancel);
        if (Offline) throw new PackageException("offline");
        string name = PackageSources.AddressOf(Normalize(spec));
        string version = pin ?? throw new PackageException("fake packages need a version");
        if (!_versions.ContainsKey($"{name}@{version}")) throw new PackageException($"{name}@{version} does not exist");
        return new ResolvedPackage(Scheme, Normalize(spec), $"{name}@{version}", version);
    }

    public Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        if (Offline) throw new PackageException("offline");
        FetchCount++;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true);
        if (ArchiveComment != null) zip.Comment = ArchiveComment;
        foreach ((string path, string text) in _versions[package.Resolved])
        {
            using Stream entry = zip.CreateEntry(path).Open();
            entry.Write(Encoding.UTF8.GetBytes(text));
        }
        return Task.CompletedTask;
    }

    public PackageMetadata ReadManifest(string stagedFolder, ResolvedPackage package)
    {
        PackageDescriptor d = PackageDescriptor.TryRead(stagedFolder, out string? error) ?? throw new PackageException(error!);
        return new PackageMetadata(d.Name, d.Version, d.DisplayName, d.Description, d.Author, d.License, d.DocumentationUrl, d.Keywords, d.Dependencies);
    }

    public static string HashOf(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
