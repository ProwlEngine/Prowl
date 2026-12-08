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

/// <summary>
/// Where a package lives in a git repository, for the generic git source: an address git fetches, a folder inside
/// it and an optional ref. A github.com address is turned into its https address, so git reaches it like any server.
/// </summary>
internal readonly record struct GitLocator(string Url, string? SubPath, string? Ref, string Identity)
{
    public static bool TryParse(string? text, out GitLocator locator, out string error)
    {
        locator = default;
        if (!RepositoryLocator.TryParse(text, out RepositoryLocator parsed, out error)) return false;
        string address = (text ?? "").Trim();
        bool ssh = address.StartsWith("git@", StringComparison.OrdinalIgnoreCase) || address.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("git+ssh://", StringComparison.OrdinalIgnoreCase);
        string url = parsed.Url ?? (ssh ? $"git@github.com:{parsed.Owner}/{parsed.Repository}.git" : $"https://github.com/{parsed.Owner}/{parsed.Repository}.git");
        locator = new GitLocator(url, parsed.SubPath, parsed.Ref, parsed.Identity);
        return true;
    }

    public string ToSpec()
        => Url + RepositoryLocator.PathQuery(SubPath);
}

/// <summary>Any git repository, reached with the git program. Never calls the GitHub API, even for a github.com address.</summary>
public sealed class GitSource(GitClient? git = null) : GitFamilySource
{
    private GitClient _git = git ?? new GitClient();

    /// <summary>Runs git from another program path or name.</summary>
    internal void UseGit(GitClient client) => _git = client;

    public override string Scheme => "git";

    private static GitLocator Parse(string spec)
        => GitLocator.TryParse(PackageSources.AddressOf(spec), out GitLocator locator, out string error)
            ? locator
            : throw new PackageException(error);

    public override string Normalize(string spec) => "git:" + Parse(spec).ToSpec();
    public override string Identity(string spec) => Parse(spec).Identity;
    public override string? VersionIn(string spec) => Parse(spec).Ref;
    protected override string? SubPathOf(string spec) => Parse(spec).SubPath;

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
        => Newest((await _git.ListTagsAsync(Parse(spec).Url, cancel)).Select(t => t.Name));

    public override async Task<ResolvedPackage> ResolveAsync(string spec, string? pin, CancellationToken cancel)
    {
        GitLocator locator = Parse(spec);
        string? reference = PinOrDefault(pin) ?? locator.Ref;
        string commit = await _git.ResolveCommitAsync(locator.Url, reference, cancel);
        return new ResolvedPackage(Scheme, Normalize(spec), commit, reference);
    }

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        string work = Path.Combine(Path.GetTempPath(), "prowl-git-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var status = progress == null ? null : new Progress<string>(s => progress.Report((s, null)));
            await _git.DownloadArchiveAsync(Parse(package.Spec).Url, package.Resolved, work, archive, status, null, cancel, package.Version);
        }
        finally
        {
            try { PackageFiles.DeleteDirectory(work); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Options of the generic git source.</summary>
[PackageSource("Git", Order = 10)]
public sealed class GitSourceSettings : PackageSourceSettings
{
    [Tooltip("The git program to run: its name when it is on the PATH, or the full path to it.")]
    public string Executable = "git";

    public override IPackageSource CreateSource() => new GitSource();

    public override void Apply(IPackageSource source)
    {
        var client = new GitClient(string.IsNullOrWhiteSpace(Executable) ? "git" : Executable.Trim());
        if (source is GitSource git) git.UseGit(client);
        if (PackageSources.Find("github") is GitHubSource github) github.UseGit(client);
    }
}
