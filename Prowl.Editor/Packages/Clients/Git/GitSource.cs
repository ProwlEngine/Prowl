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

/// <summary>Any git repository, reached with the git program. Never calls the GitHub API, even for a github.com address.</summary>
public sealed class GitSource(GitClient? git = null) : GitFamilySource
{
    private GitClient _git = git ?? new GitClient();

    /// <summary>Runs git from another program path or name.</summary>
    internal void UseGit(GitClient client) => _git = client;

    public override string Scheme => "git";

    // A github.com address keeps the form it was written in, https or ssh, and git reaches it like any server.
    protected override RepositoryLocator Parse(string spec)
    {
        string address = PackageSources.AddressOf(spec).Trim();
        if (!RepositoryLocator.TryParse(address, out RepositoryLocator l, out string error)) throw new PackageException(error);
        bool ssh = address.StartsWith("git@", StringComparison.OrdinalIgnoreCase) || address.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            || address.StartsWith("git+ssh://", StringComparison.OrdinalIgnoreCase);
        return l with { Url = l.Url ?? (ssh ? $"git@github.com:{l.Owner}/{l.Repository}.git" : $"https://github.com/{l.Owner}/{l.Repository}.git") };
    }

    public override string Normalize(string spec)
    {
        RepositoryLocator l = Parse(spec);
        return "git:" + l.Url + RepositoryLocator.PathQuery(l.SubPath);
    }

    public override async Task<IReadOnlyList<string>> ListVersionsAsync(string spec, CancellationToken cancel)
        => Newest(await _git.ListTagsAsync(Parse(spec).Url!, cancel));

    protected override Task<string> ResolveCommitAsync(RepositoryLocator l, string? reference, CancellationToken cancel)
        => _git.ResolveCommitAsync(l.Url!, reference, cancel);

    public override async Task FetchAsync(ResolvedPackage package, Stream archive, IProgress<(string Status, double? Fraction)>? progress, CancellationToken cancel)
    {
        var status = progress == null ? null : new Progress<string>(s => progress.Report((s, null)));
        await _git.DownloadArchiveAsync(Parse(package.Spec).Url!, package.Resolved, archive, status, null, cancel, package.Version);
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
