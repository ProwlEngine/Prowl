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

    public FakePackageSource() => PackageSources.Providers.Enabled.Add("fake");

    public string Scheme => "fake";
    public int FetchCount { get; private set; }
    public bool Offline { get; set; }

    /// <summary>Publishes a version of a package: <paramref name="files"/> maps entry paths to text.</summary>
    public void Publish(string name, string version, Dictionary<string, string> files)
        => _versions[$"{name}@{version}"] = files;

    public string Normalize(string spec) => "fake:" + PackageSources.AddressOf(spec).Trim().ToLowerInvariant();

    public Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
    {
        string name = PackageSources.AddressOf(Normalize(spec));
        IReadOnlyList<string> versions = [.. _versions.Keys.Where(k => k.StartsWith(name + "@")).Select(k => k[(name.Length + 1)..])];
        return Task.FromResult(versions);
    }

    public Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        if (Offline) throw new PackageException("offline");
        string name = PackageSources.AddressOf(Normalize(spec));
        string version = pin ?? throw new PackageException("fake packages need a version");
        if (!_versions.ContainsKey($"{name}@{version}")) throw new PackageException($"{name}@{version} does not exist");
        return Task.FromResult(new ResolvedPackage(Scheme, Normalize(spec), $"{name}@{version}", version));
    }

    public Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        if (Offline) throw new PackageException("offline");
        FetchCount++;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true);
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
