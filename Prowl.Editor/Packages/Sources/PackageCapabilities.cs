// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>Optional: a source that can list releases with notes and dates.</summary>
public interface IReleaseBrowser
{
    Task<IReadOnlyList<ReleaseInfo>> ListReleasesAsync(string spec, CancellationToken cancel);
}

/// <summary><c>Listed</c> is false for a version its author took off the list: shown dimmed and never the default.</summary>
public sealed record ReleaseInfo(string Version, string Title, string Notes, DateTimeOffset? Published, bool PreRelease, bool IsTag, bool Listed = true,
    IReadOnlyList<PackageVulnerability>? Vulnerabilities = null);

/// <summary>A known vulnerability of one version: where it is described, and how bad it is ("low", "moderate", "high", "critical", or empty).</summary>
public sealed record PackageVulnerability(string AdvisoryUrl, string Severity)
{
    /// <summary>NuGet's own wording for a package with a known vulnerability.</summary>
    public string Message(string id, string version)
        => $"Package '{id}' {version} has a known {(Severity.Length > 0 ? Severity + " severity " : "")}vulnerability, {AdvisoryUrl}".TrimEnd(' ', ',');
}

/// <summary>Optional: a source that can find the folders of a repository that hold a package.json.</summary>
public interface IRepositoryIndex
{
    Task<IReadOnlyList<string>> FindPackageFoldersAsync(string spec, string? pin, CancellationToken cancel);
}

/// <summary>Optional: a source with a searchable catalog of its own.</summary>
public interface IPackageCatalog
{
    Task<IReadOnlyList<CatalogEntry>> SearchAsync(string query, bool includePreRelease, int skip, int take, CancellationToken cancel);
}

public sealed record CatalogEntry(string Spec, string Title, string Description, string LatestVersion, string Author, long? Downloads, string? IconUrl, long? Stars = null);
