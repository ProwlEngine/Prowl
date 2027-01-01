// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

public interface IReleaseBrowser
{
    Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel);
}

public sealed record ReleaseInfo(string Version, string Title, string Notes, DateTimeOffset? Published, bool PreRelease, bool IsTag, bool Listed = true,
    IReadOnlyList<PackageVulnerability>? Vulnerabilities = null);

public sealed record PackageVulnerability(string AdvisoryUrl, string Severity)
{
    public string Message(string id, string version)
        => $"Package '{id}' {version} has a known {(Severity.Length > 0 ? Severity + " severity " : "")}vulnerability, {AdvisoryUrl}".TrimEnd(' ', ',');
}

public interface IRepositoryIndex
{
    Task<IReadOnlyList<string>> FindPackageFoldersAsync(string spec, string? pin, CancellationToken cancel);
}

public interface IPackageCatalog
{
    Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel);
}

public sealed record CatalogEntry(string Spec, string Title, string Description, string LatestVersion, string Author, long? Downloads, string? IconUrl, long? Stars = null);
