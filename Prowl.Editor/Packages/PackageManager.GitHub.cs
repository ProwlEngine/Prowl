// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

public sealed partial class PackageManager
{
    // ================================================================
    //  GitHub packages
    // ================================================================

    /// <summary>The text of the .gitignore in each GitHub package folder: the package is restored from the lock file, not committed.</summary>
    internal const string GitHubIgnoreText = "# Installed by the Prowl Package Manager and restored from Packages/packages-lock.json, so not committed.\n*\n";

    /// <summary>One package downloaded and checked, waiting to be put in place.</summary>
    /// <param name="Existed">Whether its folder was there when it was staged, so one that appears before the commit is told apart.</param>
    private sealed record StagedPackage(string Name, string Spec, string? Commit, string Folder, PackageDescriptor? Descriptor, List<string>? AddedFor, bool Existed);

    /// <summary>What one operation installs: dependencies before the packages that need them.</summary>
    private sealed class InstallPlan
    {
        public List<StagedPackage> Packages { get; } = [];
        public bool Contains(string name) => Packages.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Packages started and bytes downloaded so far, so a package.json cannot make one install fill the disk.</summary>
        public int Started { get; set; }
        public long DownloadedBytes { get; set; }
    }

    /// <summary>The most packages one install brings in, dependencies included.</summary>
    private const int MaxPackagesPerInstall = 64;

    /// <summary>The most one install downloads, dependencies included.</summary>
    private const long MaxBytesPerInstall = 2L * GitHubClient.MaxArchiveBytes;

    /// <summary>
    /// Installs the package at a GitHub spec (any form <see cref="GitHubLocator.TryParse"/> reads), with the packages
    /// and NuGet packages it depends on. Installing a package that is already installed from the same repository
    /// switches it to the new ref; when its files have changes of their own that is refused unless
    /// <paramref name="overwriteChanges"/> is set, and then the changed files are kept under <see cref="BackupRoot"/>.
    /// </summary>
    public PackageOperation AddFromGitHub(string spec, bool overwriteChanges = false)
    {
        if (!GitHubLocator.TryParse(spec, out GitHubLocator locator, out string error))
            return Failed($"Add {spec}", null, error);

        // Asked for again, a package the project has moves to the ref given: the title says so.
        string title = _packages.FirstOrDefault(p => p.Source == PackageSource.GitHub && p.GitHub is { } g && g.SamePackageAs(locator)) is { } present
            ? string.Equals(locator.Ref, present.GitHub!.Value.Ref, StringComparison.Ordinal)
                ? $"Update {present.Title}"
                : $"Switch {present.Title} to {locator.Ref ?? "its default branch"}"
            : $"Add {locator.Slug}";
        return Enqueue(title, null, async (op, cancel) =>
        {
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            StagedPackage installed = await InstallAsync(new StageRequest(locator, null, null, null, ExpectedName: null, WithDependencies: true), manifest, lockFile, op, overwriteChanges, cancel).ConfigureAwait(false);
            op.InstalledName = installed.Name;
        });
    }

    /// <summary>
    /// Moves a GitHub package to another tag, branch or commit; null follows the default branch. Refused when the
    /// package has changes of its own, unless <paramref name="overwriteChanges"/> is set (they are then kept under
    /// <see cref="BackupRoot"/>).
    /// </summary>
    public PackageOperation ChangeVersion(string name, string? reference, bool overwriteChanges = false)
    {
        if (Find(name) is not { Source: PackageSource.GitHub, GitHub: not null } found)
            return Failed($"Switch {name}", name, $"'{name}' is not a package installed from a repository.");
        name = found.Name; // from here on the package found, never one spelled alike in another case

        // Staying on its ref is an update; anything else is a switch, which moves a package back as well as forward.
        string title = string.Equals(reference, found.GitHub!.Value.Ref, StringComparison.Ordinal)
            ? $"Update {found.Title}"
            : $"Switch {found.Title} to {reference ?? "its default branch"}";
        return Enqueue(title, name, async (op, cancel) =>
        {
            InstalledPackage package = Current(name, p => p is { Source: PackageSource.GitHub, GitHub: not null }, $"'{name}' is no longer a package installed from a repository.");
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);

            GitHubLocator target = package.GitHub!.Value.WithRef(reference);
            await InstallAsync(new StageRequest(target, null, null, entry?.AddedFor, ExpectedName: name, WithDependencies: true), manifest, lockFile, op, overwriteChanges, cancel).ConfigureAwait(false);
        });
    }

    /// <summary>Puts a GitHub package's files back to the commit it was installed at. The changed files are kept under <see cref="BackupRoot"/>.</summary>
    public PackageOperation DiscardChanges(string name)
    {
        if (Find(name) is not { Source: PackageSource.GitHub, GitHub: not null } found)
            return Failed($"Discard changes to {name}", name, $"'{name}' is not a package installed from a repository.");
        name = found.Name;
        if (found.OutOfSync)
            return Failed($"Discard changes to {found.Title}", name, NothingToGoBackTo(found.Title));

        return Enqueue($"Discard changes to {found.Title}", name, async (op, cancel) =>
        {
            InstalledPackage package = Current(name, p => p is { Source: PackageSource.GitHub, GitHub: not null }, $"'{name}' is no longer a package installed from a repository.");
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);

            // After a pull the folder holds another commit or ref than the lock file pins: going back to it would write
            // that old commit into the shared lock file. Restoring is what brings such a package in line.
            if (package.OutOfSync) throw new PackageException(NothingToGoBackTo(package.Title));
            await InstallAsync(new StageRequest(package.GitHub!.Value, package.Commit, package.Spec, entry?.AddedFor, ExpectedName: name, WithDependencies: false), manifest, lockFile, op, overwriteChanges: true, cancel).ConfigureAwait(false);
        });
    }

    private static string NothingToGoBackTo(string title)
        => $"{title} doesn't match the project's lock file (as after a pull), so there's no installed version to go back to. Restore it instead: its files are kept in a backup.";

    /// <summary>
    /// Lists again a GitHub package the manifest dropped (removed elsewhere, then pulled) that this computer still has,
    /// as it is: its spec and commit come from its folder, so nothing is downloaded.
    /// </summary>
    public PackageOperation AddBack(string name)
    {
        if (Find(name) is not { Orphaned: true } found)
            return Failed($"Add back {name}", name, $"'{name}' is not a package the manifest dropped.");
        name = found.Name;
        if (AddBackRefusal(found, found.Spec, _packages.Where(p => p.Source == PackageSource.GitHub).Select(p => (p.Name, p.Spec))) is { } refused)
            return Failed($"Add back {found.Title}", name, refused);

        return Enqueue($"Add back {found.Title}", name, (op, _) =>
        {
            InstalledPackage package = Current(name, p => p is { Orphaned: true, Folder: not null }, $"'{name}' is no longer a package the manifest dropped.");
            InstalledRecords.Entry here = InstalledHere(name, package.Folder, InstalledRecords.Load(InstalledPath))
                ?? throw new PackageException($"This computer no longer says where '{name}' came from, so it can't be added back. Remove it and add it again.");
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();

            // Looked at again as it starts: a pull while it waited may have listed it, or the same package by another name.
            if (manifest.Dependencies.ContainsKey(name))
                throw new PackageException($"Packages/manifest.json lists {package.Title} again already, so nothing was changed.");
            if (AddBackRefusal(package, here.Spec, manifest.Dependencies.Select(d => (d.Key, d.Value))) is { } refusal)
                throw new PackageException(refusal);
            PackageDescriptor? descriptor = PackageDescriptor.TryRead(package.Folder!, out string? unreadable);
            if (descriptor != null && !string.IsNullOrEmpty(descriptor.Name) && !descriptor.Name.Equals(name, StringComparison.Ordinal))
                throw new PackageException($"Its package.json names it '{descriptor.Name}', but its folder is '{name}', so it can't be listed as it is. Remove it and add it again from its repository.");

            using (PackageTransaction change = BeginChange(op))
            {
                // The NuGet packages it needs went out of Directory.Build.props with it, so they come back with it.
                List<string> introduced = descriptor != null ? AddNuGetDependencies(name, descriptor, lockFile, op, editorOnly: false) : [];
                manifest.Dependencies[name] = here.Spec;
                lockFile.Packages[name] = new PackageLockEntry
                {
                    Spec = here.Spec,
                    Commit = here.Commit,
                    Version = package.Version.Length > 0 ? package.Version : null,
                    ContentHash = here.ContentHash,
                    InstalledAt = DateTime.UtcNow,
                    IntroducedNuGet = introduced.Count > 0 ? introduced : null,
                };
                WriteState(manifest, lockFile);
                // A GitHub package is locked unless the manifest says otherwise.
                PackageFiles.SetReadOnly(package.Folder!, !(manifest.Editable.TryGetValue(name, out bool editable) && editable));
                Finish(change, op);
            }
            // Packages it needs from GitHub that went with it are not downloaded here; say which, so they can be added.
            List<string> lacking = [.. package.Dependencies.Keys.Where(d => !manifest.Dependencies.ContainsKey(d))];
            if (lacking.Count > 0)
                op.Warn($"{package.Title} needs {string.Join(", ", lacking)}, which the project no longer lists. Add them back too, or add them from their repositories.");
            ForgetStatus(name);
            return Task.CompletedTask;
        }, touchesAssets: false);
    }

    // Why a package the manifest dropped can't be listed again from what this computer says of it, or null when it can.
    private static string? AddBackRefusal(InstalledPackage package, string spec, IEnumerable<(string Name, string Spec)> listed)
    {
        if (!PackageDescriptor.IsValidName(package.Name, out string invalid))
            return $"'{package.Name}' can't be listed in Packages/manifest.json: {invalid} Remove it and add it again from its repository.";
        if (!GitHubLocator.TryParse(spec, out GitHubLocator from))
            return $"This computer's record of where {package.Title} came from ('{spec}') can't be read. Remove it and add it again from its repository.";
        foreach ((string other, string otherSpec) in listed)
            if (!other.Equals(package.Name, StringComparison.OrdinalIgnoreCase) && GitHubLocator.TryParse(otherSpec, out GitHubLocator theirs) && theirs.SamePackageAs(from))
                return $"The project already has {from.Slug} as {other}, so it isn't added a second time. Remove this copy instead.";
        return null;
    }

    /// <summary>
    /// Brings every GitHub package to what the lock file pins: downloads the ones the manifest lists that are not on
    /// disk, and replaces the ones whose files are of another commit (after a pull, say; edited files are kept under
    /// <see cref="BackupRoot"/>). Exactly the locked commit, and nothing the manifest does not list. Each package is
    /// restored on its own, so one that fails leaves the others restored; the operation fails if any did.
    /// </summary>
    /// <param name="only">Restores just this package, rather than every one that needs it.</param>
    /// <param name="automatic">
    /// As when a project opens, with no one asking: an unlocked package that moved on elsewhere could hold edits, so it
    /// is left for the user, who is shown it, rather than replaced.
    /// </param>
    /// <param name="names">Restores just these, of those that need it, when given.</param>
    public PackageOperation RestoreMissing(string? only = null, bool automatic = false, IReadOnlyCollection<string>? names = null)
    {
        // Named now, on the caller's thread, so the rows of the packages it brings back show it while it waits. An
        // automatic restore narrows it once it knows which may hold edits, and those are left for the user.
        List<string> covers = [.. _packages.Where(p => p.NeedsRestore && (only == null || p.Name.Equals(only, StringComparison.OrdinalIgnoreCase))
            && (names == null || names.Contains(p.Name, StringComparer.OrdinalIgnoreCase))).Select(p => p.Name)];
        // Asked here too, on the caller's thread: an open script with unsaved edits is an edit like one on disk.
        var unsaved = new HashSet<string>(automatic ? _packages.Where(p => p.Folder != null && _host.HasUnsavedEdits(p.Folder)).Select(p => p.Name) : [],
            StringComparer.OrdinalIgnoreCase);
        return Enqueue(only != null ? $"Restore {Find(only)?.Title ?? only}" : "Restore packages", only, async (op, cancel) =>
        {
            op.Stepwise = true;
            (ProjectManifest manifest, PackageLock lockFile) = ReadState();
            InstalledRecords installed = InstalledRecords.Load(InstalledPath);

            // Opened with no one asking, nothing that may hold edits is replaced: one whose files changed here, as
            // while it was unlocked, or an unlocked one whose files can't be told. An unlocked package nobody touched
            // here comes back like any other, so unlocking one for everyone doesn't leave the others restoring by hand.
            // Told once each, whichever of the looks below finds them.
            var told = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool MayHoldEdits(string name)
            {
                if (unsaved.Contains(name))
                {
                    if (told.Add(name)) op.Note($"{TitleOf(name)} has unsaved changes in the Script Editor, so it was left for you to restore.");
                    return true;
                }
                string folder = FolderOf(name);
                if (PackageFiles.IsGitClone(folder))
                {
                    if (told.Add(name)) op.Note(CloneLeftAlone(name));
                    return true;
                }
                bool? changed;
                try { changed = HasLocalChanges(folder, InstalledHere(name, folder, installed)?.ContentHash, cancel); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A file held open, say: what can't be read can't be told unchanged, so that package is left, and
                    // the rest go ahead.
                    if (told.Add(name)) op.Note($"Some of {TitleOf(name)}'s files couldn't be read ({ex.Message}), so it was left for you to restore.");
                    return true;
                }
                return manifest.Editable.TryGetValue(name, out bool editable) && editable ? changed != false : changed == true;
            }

            List<string> missing = [.. manifest.Dependencies.Where(d =>
                (only == null || d.Key.Equals(only, StringComparison.OrdinalIgnoreCase))
                && (names == null || names.Contains(d.Key, StringComparer.OrdinalIgnoreCase))
                && (!PackageFolderExists(d.Key) || IsOutOfSync(d.Key, d.Value, lockFile, installed) && !(automatic && MayHoldEdits(d.Key))))
                .Select(d => d.Key)];
            op.Covers = missing;
            var failed = new List<string>();
            int done = 0;

            foreach (string name in missing)
            {
                cancel.ThrowIfCancellationRequested();

                // A step whose roll back failed leaves the packages untrusted: the rest wait for Try Again.
                if (NeedsRecovery || PackageTransaction.HasUnfinished(TransactionPath))
                {
                    failed.Add($"{string.Join(", ", missing.Skip(done))}: not tried, as a change could not be rolled back.");
                    break;
                }

                // Read again for each package, so one that failed part way leaves nothing of itself in the next.
                (manifest, lockFile) = ReadState();
                installed = InstalledRecords.Load(InstalledPath);
                op.Report($"Restoring {TitleOf(name)} ({++done} of {missing.Count})…", (done - 1) / (float)missing.Count);
                if (!manifest.Dependencies.TryGetValue(name, out string? spec)) continue; // no longer listed

                // Looked at again just before, as the editor is in use meanwhile: an edit made since the list was drawn
                // up is left alone too.
                if (automatic && PackageFolderExists(name) && MayHoldEdits(name))
                {
                    if (told.Add(name)) op.Note($"{TitleOf(name)} may hold edits made on this computer, so it was left for you to restore.");
                    op.Covers = [.. op.Covers.Where(c => !c.Equals(name, StringComparison.OrdinalIgnoreCase))];
                    continue;
                }
                try
                {
                    PackageFolder(name);
                    if (!GitHubLocator.TryParse(spec, out GitHubLocator locator, out string error))
                        throw new PackageException(error);

                    // The locked commit, as long as the lock is for the spec the manifest asks for now.
                    lockFile.Packages.TryGetValue(name, out PackageLockEntry? entry);
                    string? pinned = entry != null && SameSpec(entry.Spec, spec) ? entry.Commit : null;

                    // A package that is there but of another commit is replaced: the lock file is what the project asks
                    // for. With no one asking, never over changes of its own, even ones made during its download.
                    StagedPackage restored = await InstallAsync(new StageRequest(locator, pinned, spec, entry?.AddedFor, ExpectedName: name, WithDependencies: false), manifest, lockFile, op,
                        overwriteChanges: !automatic && PackageFolderExists(name), cancel).ConfigureAwait(false);

                    foreach (string dependency in restored.Descriptor?.Dependencies.Keys ?? Enumerable.Empty<string>())
                        if (!manifest.Dependencies.ContainsKey(dependency) && !PackageFolderExists(dependency))
                            op.Warn($"{name} needs {dependency}, which Packages/manifest.json does not list, so it was not restored. Add {dependency}, or add {name} again to bring it in.");
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (NotNowException ex) when (failed.Count > 0)
                {
                    // Turned away after others failed: those failures are what the restore is remembered for, not a "not now".
                    op.Refused = false;
                    throw new PackageException($"{ex.Message} Before that: {string.Join(" ", failed)}", ex);
                }
                catch (NotNowException)
                {
                    throw; // a build began: the rest wait too, rather than each download then being turned away
                }
                catch (LocalChangesException) when (automatic)
                {
                    // Edited during its own download: left, as one edited before it would have been.
                    op.Note($"{TitleOf(name)} was edited while it downloaded, so it was left for you to restore.");
                    op.Covers = [.. op.Covers.Where(c => !c.Equals(name, StringComparison.OrdinalIgnoreCase))];
                }
                catch (Exception ex)
                {
                    if (!IsExpected(ex)) Runtime.Debug.LogException($"[Packages] Restoring {name} failed unexpectedly", ex);
                    failed.Add($"{name}: {Describe(ex)}");
                }
                finally
                {
                    // That package is in place, or was left as it was; the next one can still be called off before it starts.
                    op.EndCommit();
                }
            }

            if (failed.Count > 0)
            {
                throw new PackageException(failed.Count == missing.Count
                    ? $"No package could be restored. {string.Join(" ", failed)}"
                    : $"{failed.Count} of {missing.Count} packages could not be restored; the others were. {string.Join(" ", failed)}");
            }
        });
    }

    /// <param name="Locator">Where to download from.</param>
    /// <param name="PinnedCommit">The commit to take instead of resolving the ref.</param>
    /// <param name="Spec">The spec to record; the locator's own when null.</param>
    /// <param name="AddedFor">The lock entry's <see cref="PackageLockEntry.AddedFor"/> to record.</param>
    /// <param name="ExpectedName">The name the package must have, when replacing or restoring a known one.</param>
    /// <param name="WithDependencies">Whether to install the packages it depends on that are not there yet.</param>
    private sealed record StageRequest(GitHubLocator Locator, string? PinnedCommit, string? Spec, List<string>? AddedFor, string? ExpectedName, bool WithDependencies);

    /// <summary>
    /// Installs a GitHub package and the dependencies it needs: <see cref="StageAsync"/> them all, then
    /// <see cref="CommitPlan"/>. Returns the package asked for. What was downloaded is tidied away whatever happens.
    /// </summary>
    private async Task<StagedPackage> InstallAsync(StageRequest request, ProjectManifest manifest, PackageLock lockFile, PackageOperation op,
        bool overwriteChanges, CancellationToken cancel, bool alwaysKeepOld = false)
    {
        var plan = new InstallPlan();
        try
        {
            await StageAsync(request, plan, manifest, lockFile, op, [], 0, cancel).ConfigureAwait(false);
            if (request.WithDependencies) await ConfirmOtherOwnersAsync(plan, manifest, op, cancel).ConfigureAwait(false);
            CommitPlan(plan, manifest, lockFile, op, overwriteChanges, alwaysKeepOld);
            return plan.Packages[^1];
        }
        finally
        {
            foreach (StagedPackage package in plan.Packages)
                TryDelete(Path.GetDirectoryName(package.Folder)!);
        }
    }

    // ================================================================
    //  Where a repository is read from
    // ================================================================

    // Every repository goes through git, github.com's too while git is installed: git isn't rate limited, and a private
    // repository signs in as it does for git. Without git, github.com goes through GitHub's API; and when git can't
    // reach github.com but the API can (a proxy or certificate git isn't set up for), through the API from then on.
    private readonly Lazy<Task<bool>> _gitInstalled;
    private volatile bool _gitMissesGitHub;

    /// <summary>Whether packages from github.com are fetched with git just now rather than through GitHub's API. False until git is known to be installed.</summary>
    public bool GitHubThroughGit => _git.GitHubBase != null && !_gitMissesGitHub && _gitInstalled.Value is { IsCompletedSuccessfully: true, Result: true };

    private async Task<bool> GitHubThroughGitAsync()
        => _git.GitHubBase != null && !_gitMissesGitHub && await _gitInstalled.Value.ConfigureAwait(false);

    // Asks git (given the address to use), or for a github.com repository maybe GitHub's API instead.
    private async Task<T> AskAsync<T>(GitHubLocator locator, Func<string, Task<T>> git, Func<Task<T>> api)
    {
        if (!locator.IsGitHub) return await git(locator.Url!).ConfigureAwait(false);
        if (!await GitHubThroughGitAsync().ConfigureAwait(false)) return await WithoutGitAsync(api).ConfigureAwait(false);
        try
        {
            return await git(_git.GitHubUrl(locator.Owner, locator.Repository)).ConfigureAwait(false);
        }
        catch (GitUnreachableException ex)
        {
            T answer = await api().ConfigureAwait(false); // when GitHub can't be reached this way either, that's what is said
            GitMissedGitHub(ex);
            return answer;
        }
    }

    // git can't reach github.com and the API can: the API from now on, rather than waiting for git to fail each time.
    private void GitMissedGitHub(GitUnreachableException ex)
    {
        if (_gitMissesGitHub) return;
        _gitMissesGitHub = true;
        Runtime.Debug.LogWarning($"[Packages] {ex.Message} GitHub's API is used for github.com packages instead until the editor restarts.");
    }

    // Without git, GitHub's rate limit is the one to watch, and installing git gets past it as a token does.
    private async Task<T> WithoutGitAsync<T>(Func<Task<T>> api)
    {
        try { return await api().ConfigureAwait(false); }
        catch (PackageRateLimitException ex) when (_git.GitHubBase != null && _gitInstalled.Value is { IsCompletedSuccessfully: true, Result: false })
        {
            throw new PackageRateLimitException($"{ex.Message} Or install git (https://git-scm.com) and restart the editor: packages from GitHub then don't count toward the limit.", ex.ResetsAt);
        }
    }

    // A look nobody asked for just now (an update check) never opens a sign-in window.
    private Task<string> ResolveCommitAsync(GitHubLocator locator, string? reference, bool interactive, CancellationToken cancel)
    {
        Task<string> FromApi() => _github.ResolveCommitAsync(locator.Owner, locator.Repository, reference, cancel);
        // git can only look up a full commit hash on a server; GitHub's API takes a shortened one too.
        if (locator.IsGitHub && GitClient.LooksLikeShortCommit(reference)) return WithoutGitAsync(FromApi);
        return AskAsync(locator, url => _git.ResolveCommitAsync(url, reference, cancel, interactive), FromApi);
    }

    private Task<IReadOnlyList<GitHubTag>> ListTagsAsync(GitHubLocator locator, CancellationToken cancel)
        => AskAsync(locator, url => _git.ListTagsAsync(url, cancel, interactive: false),
            () => _github.ListTagsAsync(locator.Owner, locator.Repository, cancel));

    // The package's files as a zip: fetched with git at the commit, or GitHub's archive of the commit (or of the ref,
    // when GitHub's rate limit kept the commit unknown).
    private async Task DownloadAsync(GitHubLocator locator, string? commit, FileStream file, PackageOperation op, CancellationToken cancel)
    {
        if (!locator.IsGitHub || commit != null && await GitHubThroughGitAsync().ConfigureAwait(false))
        {
            // git fetches into a repository of its own, which goes once its files are packed up.
            string work = NewWorkFolder("Git");
            try
            {
                var status = new Progress<string>(s => op.Report(s));
                var progress = new Progress<(long Received, long? Total)>(p => op.Report(
                    $"Copying {locator.Slug}… {p.Received / 1024.0 / 1024.0:0.0} MB",
                    p.Total is > 0 ? Math.Clamp(p.Received / (float)p.Total.Value, 0f, 1f) : -1f));
                string url = locator.IsGitHub ? _git.GitHubUrl(locator.Owner, locator.Repository) : locator.Url!;
                await _git.DownloadArchiveAsync(url, commit!, work, file, status, progress, cancel).ConfigureAwait(false);
                return;
            }
            catch (GitUnreachableException ex) when (locator.IsGitHub)
            {
                await DownloadFromGitHubAsync(locator, commit, file, op, cancel).ConfigureAwait(false);
                GitMissedGitHub(ex);
                return;
            }
            finally { TryDelete(work); }
        }
        await WithoutGitAsync(async () =>
        {
            await DownloadFromGitHubAsync(locator, commit, file, op, cancel).ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    private Task DownloadFromGitHubAsync(GitHubLocator locator, string? commit, FileStream file, PackageOperation op, CancellationToken cancel)
    {
        file.SetLength(0); // nothing git began is left in it
        var progress = new Progress<(long Received, long? Total)>(p => op.Report(
            $"Downloading {locator.Slug}… {p.Received / 1024.0 / 1024.0:0.0} MB",
            p.Total is > 0 ? Math.Clamp(p.Received / (float)p.Total.Value, 0f, 1f) : -1f));
        return _github.DownloadArchiveAsync(locator.Owner, locator.Repository, commit ?? locator.Ref ?? "HEAD", file, progress, cancel);
    }

    // For the name of a package with no package.json: com.github.owner.repo, com.gitlab.group.repo, com.local... for
    // one on this computer.
    private static string HostLabel(GitHubLocator locator)
    {
        if (locator.IsGitHub) return "github";
        string[] labels = locator.Host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0) return "local";
        IEnumerable<string> named = labels.Length > 1 ? labels[..^1] : labels; // the top level domain says nothing
        return named.FirstOrDefault(l => l is not ("www" or "git" or "ssh")) ?? labels[0];
    }

    /// <summary>
    /// A package's dependencies are code that runs in the editor. New ones from a publisher other than the package's
    /// own (another GitHub owner, another server or group) are shown to the user before anything is installed, and a
    /// no calls the install off.
    /// </summary>
    private async Task ConfirmOtherOwnersAsync(InstallPlan plan, ProjectManifest manifest, PackageOperation op, CancellationToken cancel)
    {
        StagedPackage root = plan.Packages[^1];
        string? publisher = GitHubLocator.TryParse(root.Spec, out GitHubLocator rootLocator, out _) ? rootLocator.Publisher : null;
        List<string> others = [.. plan.Packages
            .Where(p => !ReferenceEquals(p, root) && !manifest.Dependencies.ContainsKey(p.Name))
            .Where(p => !GitHubLocator.TryParse(p.Spec, out GitHubLocator locator, out _) || !locator.Publisher.Equals(publisher, StringComparison.OrdinalIgnoreCase))
            .Select(p => $"{p.Descriptor?.Title ?? p.Name} ({p.Spec})")];
        if (others.Count == 0) return;

        op.Report($"Waiting for you to confirm what {root.Descriptor?.Title ?? root.Name} brings in…");
        bool install = await _host.ConfirmDependenciesAsync(root.Descriptor?.Title ?? root.Name, others, cancel).WaitAsync(cancel).ConfigureAwait(false);
        if (!install)
        {
            op.Cancel();
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// The first half of an install, which changes nothing in the project: resolve, download, unpack and check a
    /// package, then the same for each dependency it needs, adding them to <paramref name="plan"/> dependencies first.
    /// Returns the package name.
    /// </summary>
    private async Task<string> StageAsync(StageRequest request, InstallPlan plan, ProjectManifest manifest, PackageLock lockFile,
        PackageOperation op, List<string> chain, int depth, CancellationToken cancel)
    {
        GitHubLocator locator = request.Locator;
        if (depth > MaxDependencyDepth)
            throw new PackageException($"Dependencies nest more than {MaxDependencyDepth} deep below {locator.Slug}, which is more than is supported.");
        if (++plan.Started > MaxPackagesPerInstall)
            throw new PackageException($"Installing this brings in more than {MaxPackagesPerInstall} packages, which is more than one install takes. Check the dependencies in its package.json.");
        if (request.ExpectedName != null) PackageFolder(request.ExpectedName);

        // 1. Resolve the ref to a commit, so the lock file pins exactly what was installed.
        op.Report($"Resolving {locator.Slug}{(locator.Ref != null ? "#" + locator.Ref : "")}…");
        string? commit = request.PinnedCommit;
        if (commit == null)
        {
            try
            {
                commit = await ResolveCommitAsync(locator, locator.Ref, interactive: true, cancel).ConfigureAwait(false);
            }
            catch (PackageRateLimitException ex)
            {
                // The archive download does not need the API, and the commit is in the archive itself.
                op.Warn(ex.Message);
            }
        }

        string downloads = NewWorkFolder("Downloads");
        string staged = Path.Combine(NewWorkFolder("Staging"), "package");
        try
        {
            // 2. Download.
            string download = Path.Combine(downloads, "package.zip");
            await using (FileStream file = File.Create(download))
                await DownloadAsync(locator, commit, file, op, cancel).ConfigureAwait(false);
            plan.DownloadedBytes += new FileInfo(download).Length;
            if (plan.DownloadedBytes > MaxBytesPerInstall)
                throw new PackageException($"Installing this downloads more than {MaxBytesPerInstall / 1024 / 1024 / 1024} GB with its dependencies, which is more than one install takes.");

            // 3. Unpack into a staging folder, outside Assets so nothing imports a half-written package.
            op.Report($"Unpacking {locator.Slug}…");
            using (ZipArchive archive = ZipFile.OpenRead(download))
            {
                if (commit == null && GitHubLocator.IsCommitHash(archive.Comment?.Trim()))
                    commit = archive.Comment.Trim().ToLowerInvariant(); // git archive writes the commit as the zip comment
                PackageFiles.ExtractPackage(archive, staged, locator.SubPath, cancel: cancel);
            }
            TryDelete(downloads);
            return await CheckStagedAsync(request, staged, commit, plan, manifest, lockFile, op, chain, depth, cancel).ConfigureAwait(false);
        }
        catch
        {
            // Not in the plan yet, so nothing else would tidy it away.
            TryDelete(downloads);
            if (!plan.Packages.Any(p => p.Folder == staged)) TryDelete(Path.GetDirectoryName(staged)!);
            throw;
        }
    }

    private async Task<string> CheckStagedAsync(StageRequest request, string staged, string? commit, InstallPlan plan, ProjectManifest manifest, PackageLock lockFile,
        PackageOperation op, List<string> chain, int depth, CancellationToken cancel)
    {
        GitHubLocator locator = request.Locator;

        // 4. Work out who the package is.
        PackageDescriptor? descriptor = PackageDescriptor.TryRead(staged, out _);
        string name;
        if (descriptor != null && descriptor.Name.Length > 0)
        {
            if (!PackageDescriptor.IsValidName(descriptor.Name, out string nameError))
                throw new PackageException($"{locator.Slug}'s package.json names it '{descriptor.Name}', which cannot be used: {nameError}");
            name = descriptor.Name;
        }
        else
        {
            name = request.ExpectedName ?? PackageDescriptor.ToValidName($"com.{HostLabel(locator)}.{locator.Owner}.{(locator.SubPath != null ? locator.SubPath.Split('/')[^1] : locator.Repository)}");
            if (depth == 0 && request.ExpectedName == null)
                op.Warn($"{locator.Slug} has no package.json, so it was named '{name}'. Add one to the repository to choose the name.");
        }

        if (request.ExpectedName != null && !name.Equals(request.ExpectedName, StringComparison.Ordinal))
            throw new PackageException($"That version of {locator.Slug} is named '{name}', not '{request.ExpectedName}'. Remove '{request.ExpectedName}' and add it again to switch.");

        // 5. Refuse to replace something that is not this package.
        if (manifest.Dependencies.TryGetValue(name, out string? existingSpec))
        {
            if (GitHubLocator.TryParse(existingSpec, out GitHubLocator existing) && !existing.SamePackageAs(locator))
                throw new PackageException($"'{name}' is already installed from {existing.Slug}. Remove it first to install it from {locator.Slug}.");
        }
        else if (PackageFolderExists(name))
        {
            // What the folder is says what to do: a copy of this very repository goes back with Revert, one left here
            // after the manifest dropped it comes back with Add Back, and anything else is another package of that name.
            lockFile.Packages.TryGetValue(name, out PackageLockEntry? local);
            if (GitHubLocator.TryParse(local?.Origin, out GitHubLocator copiedFrom) && copiedFrom.SamePackageAs(locator))
                throw new PackageException($"The project has a local copy of {locator.Slug} as '{name}'. To install it from its repository again, revert the copy (its files are kept in a backup).");
            if (local?.Origin == null && InstalledRecords.ReadMarker(FolderOf(name)) is { } marker
                && GitHubLocator.TryParse(marker.Spec, out GitHubLocator was) && was.SamePackageAs(locator))
                throw new PackageException($"This computer still has {locator.Slug} as '{name}', which the project no longer lists. Add it back rather than downloading it again.");
            throw new PackageException($"A local package named '{name}' is already in {ShownFolder(name)}, so {locator.Slug} can't be installed under that name. Rename the local package first.");
        }

        // The same repository under another name, as when its package.json was renamed: one package, not two.
        foreach ((string other, string otherSpec) in manifest.Dependencies)
            if (!other.Equals(name, StringComparison.OrdinalIgnoreCase) && GitHubLocator.TryParse(otherSpec, out GitHubLocator theirs) && theirs.SamePackageAs(locator))
                throw new PackageException($"{locator.Slug} is already installed as '{other}', and this version names it '{name}'. Remove '{other}' first to install it under the new name.");

        // 6. Dependencies, before the package that needs them.
        if (request.WithDependencies && descriptor != null)
        {
            chain.Add(name);
            foreach ((string dependency, string spec) in descriptor.Dependencies)
            {
                if (!PackageDescriptor.IsValidName(dependency, out string dependencyError))
                    throw new PackageException($"{name} depends on '{dependency}', which is not a valid package name: {dependencyError}");
                if (chain.Contains(dependency, StringComparer.OrdinalIgnoreCase))
                    throw new PackageException($"{name} depends on itself: {string.Join(" → ", chain.Append(dependency))}.");
                if (plan.Contains(dependency)) continue;

                if (PackageFolderExists(dependency))
                {
                    if (manifest.Dependencies.TryGetValue(dependency, out string? have) && have != spec
                        && GitHubLocator.TryParse(spec, out GitHubLocator wanted) && GitHubLocator.TryParse(have, out GitHubLocator installed)
                        && wanted.Ref != installed.Ref)
                    {
                        op.Warn($"{name} asks for {dependency} at {wanted.Ref ?? "the default branch"}; the installed {installed.Ref ?? "default branch"} was kept.");
                    }
                    continue;
                }

                // Listed in the manifest but not on disk yet: restore what the manifest and lock say, not what the dependent asks for.
                if (manifest.Dependencies.TryGetValue(dependency, out string? listed))
                {
                    if (!GitHubLocator.TryParse(listed, out GitHubLocator listedLocator, out string listedError))
                        throw new PackageException($"{name} needs {dependency}, but Packages/manifest.json lists that as '{listed}', which can't be read: {listedError}");
                    lockFile.Packages.TryGetValue(dependency, out PackageLockEntry? listedEntry);
                    string? pinned = listedEntry != null && SameSpec(listedEntry.Spec, listed) ? listedEntry.Commit : null;
                    op.Report($"Restoring {dependency}, needed by {name}…");
                    await StageAsync(new StageRequest(listedLocator, pinned, listed, listedEntry?.AddedFor, dependency, WithDependencies: true), plan, manifest, lockFile, op, chain, depth + 1, cancel).ConfigureAwait(false);
                    continue;
                }

                if (!GitHubLocator.TryParse(spec, out GitHubLocator locatorOfDependency, out string error))
                {
                    op.Warn($"{name} depends on {dependency} at '{spec}', which could not be read: {error}");
                    continue;
                }

                op.Report($"Downloading {dependency}, needed by {name}…");
                await StageAsync(new StageRequest(locatorOfDependency, null, null, [name], dependency, WithDependencies: true), plan, manifest, lockFile, op, chain, depth + 1, cancel).ConfigureAwait(false);
            }
            chain.RemoveAt(chain.Count - 1);
        }

        plan.Packages.Add(new StagedPackage(name, request.Spec ?? locator.ToSpec(), commit, staged, descriptor, request.AddedFor, Existed: PackageFolderExists(name)));
        return name;
    }

    private string CloneLeftAlone(string name)
        => $"{ShownFolder(name)} is a git clone, so the Package Manager left it as it is. To put {TitleOf(name)}'s files from its repository there, move the clone out of the project first.";

    /// <summary>
    /// The second half of an install: puts every staged package in place and records it, as one change. A package
    /// with changes of its own is only replaced with <paramref name="overwriteChanges"/>, and its old files are kept.
    /// </summary>
    private void CommitPlan(InstallPlan plan, ProjectManifest manifest, PackageLock lockFile, PackageOperation op, bool overwriteChanges, bool alwaysKeepOld = false)
    {
        // A git clone in a package's folder is a working copy someone made, never what an install left: it isn't
        // swapped for the repository's files, even when asked to, nor put aside in a backup where git loses track of it.
        foreach (StagedPackage package in plan.Packages)
            if (PackageFiles.IsGitClone(PackageFolder(package.Name, inAssets: manifest.InAssets.Contains(package.Name))))
                throw new PackageException(CloneLeftAlone(package.Name));

        var kept = new List<(string Name, string Folder)>();
        var placed = new List<(string Name, InstalledRecords.Entry Record)>();
        InstalledRecords here = InstalledRecords.Load(InstalledPath);
        using (PackageTransaction change = BeginChange(op))
        {
            foreach (StagedPackage package in plan.Packages)
            {
                op.Report($"Installing {package.Descriptor?.Title ?? package.Name}…");
                string target = PackageFolder(package.Name, inAssets: manifest.InAssets.Contains(package.Name));
                lockFile.Packages.TryGetValue(package.Name, out PackageLockEntry? previous);

                if (!package.Existed && Directory.Exists(target)) throw AppearedMeanwhile(package.Name);
                bool replacing = Directory.Exists(target);
                // Judged against what this computer installed, which after a pull can be another commit than the lock's.
                string? installedHash = replacing ? InstalledHere(package.Name, target, here)?.ContentHash ?? previous?.ContentHash : null;
                string shown = package.Descriptor?.Title ?? package.Name;

                bool editable = manifest.Editable.TryGetValue(package.Name, out bool e) && e;
                File.WriteAllText(Path.Combine(package.Folder, ".gitignore"), GitHubIgnoreText);
                string hash = PrepareStaged(change, package.Folder, target, replacing ? target : null);
                InstalledRecords.WriteMarker(package.Folder, new InstalledRecords.Entry { Spec = package.Spec, Commit = package.Commit, ContentHash = hash });

                // The old files are judged once they are put aside, where nothing writes to them any more, so an edit
                // saved while the new ones were prepared counts. A folder that appeared meanwhile is the user's, and
                // stops the change.
                string? keepOld = null;
                PlaceFolder(change, package.Folder, target, isNew: !replacing, keepIf: aside =>
                {
                    bool? changed = HasLocalChanges(aside, installedHash, CancellationToken.None);
                    if (changed == true && !overwriteChanges)
                        throw new LocalChangesException($"{shown} has changes of its own, so it was left as it is. Discard them first, or make it a local copy to keep them.");
                    return changed != false || alwaysKeepOld ? keepOld = NewBackupFolder(package.Name) : null;
                });
                PackageFiles.SetReadOnly(target, !editable);
                if (keepOld != null) kept.Add((package.Name, keepOld));

                List<string> introduced = package.Descriptor != null ? AddNuGetDependencies(package.Name, package.Descriptor, lockFile, op, editorOnly: false) : [];
                if (previous?.IntroducedNuGet != null)
                    introduced = [.. previous.IntroducedNuGet.Union(introduced, StringComparer.OrdinalIgnoreCase)];

                // The same commit restored again is the same install: the lock file is left as it was, so a fresh clone stays clean.
                bool sameInstall = previous != null && previous.Commit != null && previous.Commit == package.Commit && SameSpec(previous.Spec, package.Spec);
                manifest.Dependencies[package.Name] = package.Spec;
                lockFile.Packages[package.Name] = new PackageLockEntry
                {
                    Spec = package.Spec,
                    Commit = package.Commit,
                    Version = package.Descriptor?.Version,
                    ContentHash = hash,
                    InstalledAt = sameInstall ? previous!.InstalledAt : DateTime.UtcNow,
                    IntroducedNuGet = introduced.Count > 0 ? introduced : null,
                    AddedFor = package.AddedFor is { Count: > 0 } ? package.AddedFor : null,
                };
                placed.Add((package.Name, new InstalledRecords.Entry { Spec = package.Spec, Commit = package.Commit, ContentHash = hash }));

                if (package.Commit == null)
                {
                    string followed = GitHubLocator.TryParse(package.Spec, out GitHubLocator recorded) && recorded.Ref != null ? $"'{recorded.Ref}'" : "the default branch";
                    op.Warn($"The commit of {package.Name} could not be found, so a restore will take the newest commit of {followed}.");
                }
            }

            WriteState(manifest, lockFile, records =>
            {
                foreach ((string name, InstalledRecords.Entry record) in placed) records.Packages[name] = record;
            });
            Finish(change, op);
        }

        foreach (StagedPackage package in plan.Packages)
            ForgetStatus(package.Name);
        foreach ((string name, string folder) in kept)
            if (Directory.Exists(folder))
                op.Note($"The files {name} had before were kept in {ProjectRelative(folder)}.");
    }

    /// <summary>
    /// Gives a staged package folder, to go to <paramref name="target"/>, its .meta files (reusing those of
    /// <paramref name="previous"/>) and returns its content hash.
    /// </summary>
    private string PrepareStaged(PackageTransaction change, string staged, string target, string? previous)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(target));
        PackageFiles.SeedMetaFiles(staged, name, previous, _importers);

        // The package folder's own .meta sits beside it, and in Assets the Packages folder's beside that. Both are seeded
        // too, so folder references hold across machines as well. The project's own Packages folder is no asset.
        string root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)))!;
        change.EnsureFolder(root);
        if (IsInAssets(target)) SeedFolderMeta(change, root, PackageFiles.StableGuid("", InstallFolderName));
        SeedFolderMeta(change, target, PackageFiles.StableGuid(name, ""));
        return PackageFiles.ContentHash(staged);
    }

    private static void SeedFolderMeta(PackageTransaction change, string folder, Guid guid)
    {
        string meta = MetaFile.GetMetaPath(folder);
        if (File.Exists(meta)) return;
        change.Snapshot(meta);
        MetaFile.Write(meta, new MetaFileData { Guid = guid, ImporterType = "DefaultImporter", ImporterVersion = 1 });
    }

    // ================================================================
    //  Updates
    // ================================================================

    /// <summary>
    /// Looks for newer versions of every package (or just <paramref name="names"/>), in the background: GitHub tags
    /// newer than the installed tag, or new commits on a followed branch, and newer NuGet releases. Results land in
    /// <see cref="StatusOf"/>. Never blocks other operations. GitHub packages are skipped while GitHub's rate limit is
    /// known to be used up.
    /// </summary>
    public Task CheckForUpdatesAsync(IEnumerable<string>? names = null, CancellationToken cancel = default)
    {
        HashSet<string>? only = names?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        DateTimeOffset now = DateTimeOffset.Now;
        List<InstalledPackage> targets = [.. _packages.Where(p => !p.IsMissing && (only == null || only.Contains(p.Name)))
            .Where(p => p.Source == PackageSource.NuGet || p.Source == PackageSource.GitHub && p.GitHub != null && !(StatusOf(p.Name).RetryAfter > now))];

        Interlocked.Increment(ref _backgroundChecks);
        return Task.Run(async () =>
        {
            // Called off by the caller, or by the project closing, whose HTTP client goes with it.
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancel, _closing.Token);
            try
            {
                using var limiter = new SemaphoreSlim(4);
                await Task.WhenAll(targets.Select(async package =>
                {
                    await limiter.WaitAsync(stop.Token).ConfigureAwait(false);
                    try { await CheckOneAsync(package, stop.Token).ConfigureAwait(false); }
                    finally { limiter.Release(); }
                })).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _backgroundChecks);
                Interlocked.Increment(ref _revision);
            }
            // Always started, so a token cancelled before it runs still takes the count back down.
        }, CancellationToken.None);
    }

    /// <summary>True while an update check is running.</summary>
    public bool IsCheckingForUpdates => Volatile.Read(ref _backgroundChecks) > 0;

    private async Task CheckOneAsync(InstalledPackage package, CancellationToken cancel)
    {
        PackageStatus status = StatusFor(package.Name);
        try
        {
            if (package.Source == PackageSource.NuGet)
            {
                IReadOnlyList<string> versions = await _nuget.GetVersionsAsync(package.Name, cancel).ConfigureAwait(false);
                bool pre = PackageVersion.ParseOrNull(package.Version) is { IsPreRelease: true };
                string? latest = await _nuget.GetLatestListedAsync(package.Name, pre, cancel).ConfigureAwait(false)
                    ?? PackageVersion.Latest(versions, includePreRelease: pre);
                status.AvailableVersions = [.. versions.Reverse()];
                status.LatestVersion = latest;
                // A version set above the project is updated there, so none is offered here.
                status.UpdateAvailable = !package.VersionSetAbove && latest != null && PackageVersion.TryParse(package.Version, out PackageVersion have)
                    && PackageVersion.TryParse(latest, out PackageVersion newest) && newest > have;
            }
            else
            {
                GitHubLocator locator = package.GitHub!.Value;
                IReadOnlyList<GitHubTag> tags = await ListTagsAsync(locator, cancel).ConfigureAwait(false);
                status.AvailableVersions = [.. PackageVersion.NewestFirst(tags.Select(t => t.Name))];

                string? latestTag = PackageVersion.Latest(tags.Select(t => t.Name));
                if (locator.Ref != null && PackageVersion.TryParse(locator.Ref, out PackageVersion current))
                {
                    // Pinned to a release tag: offer a newer release.
                    status.LatestVersion = latestTag;
                    status.UpdateAvailable = latestTag != null && PackageVersion.TryParse(latestTag, out PackageVersion newest) && newest > current;
                }
                else if (locator.Ref == null || !GitHubLocator.IsCommitHash(locator.Ref) && !tags.Any(t => t.Name == locator.Ref))
                {
                    // Following a branch: offer its newest commit.
                    string head = await ResolveCommitAsync(locator, locator.Ref, interactive: false, cancel).ConfigureAwait(false);
                    status.LatestVersion = latestTag;
                    status.UpdateAvailable = package.Commit != null && !head.Equals(package.Commit, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    // Pinned to a commit or a tag that is not a version: nothing newer to say.
                    status.LatestVersion = latestTag;
                    status.UpdateAvailable = false;
                }
            }
            status.UpdateCheckError = null;
            status.RetryAfter = null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            return; // the project closed under it
        }
        catch (Exception ex)
        {
            // One package's trouble is its own row's message, never the end of the whole check.
            if (!IsExpected(ex)) Runtime.Debug.LogException($"[Packages] Checking {package.Name} for updates failed unexpectedly", ex);
            status.UpdateCheckError = Describe(ex);
            status.RetryAfter = (ex as PackageRateLimitException)?.ResetsAt;
        }
        status.LastChecked = DateTime.Now;
    }

    // ================================================================
    //  Local changes
    // ================================================================

    /// <summary>
    /// Works out, in the background, which source packages differ from what was installed. A package is only hashed
    /// again when its files have changed size, count or time, or it was reinstalled, since the last look, so this is
    /// cheap to call often. Calls while one is running share it; none runs while an operation is changing packages.
    /// </summary>
    public Task RefreshModifiedAsync(CancellationToken cancel = default)
    {
        lock (_refreshLock)
        {
            if (_refreshing is { IsCompleted: false } running) return running;
            // Paused, another editor or a build has the packages: this one's open files could stand in its way.
            if (IsBusy || _ownership == null) return Task.CompletedTask;

            List<InstalledPackage> targets = [.. _packages.Where(p => p.IsSourcePackage && !p.IsMissing && p.InstalledHash != null && p.Folder != null)];
            if (targets.Count == 0) return Task.CompletedTask;

            // An operation that starts stops the look and waits for it, so no file it moves is open for reading.
            _scanStop?.Dispose();
            _scanStop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            CancellationToken stop = _scanStop.Token;
            return _refreshing = Task.Run(() => RefreshModified(targets, stop), stop);
        }
    }

    private void RefreshModified(List<InstalledPackage> targets, CancellationToken cancel)
    {
        bool changed = false;
        foreach (InstalledPackage package in targets)
        {
            cancel.ThrowIfCancellationRequested();
            PackageStatus status = StatusFor(package.Name);
            try
            {
                string fingerprint = PackageFiles.QuickFingerprint(package.Folder!);
                if (status.Modified.HasValue && fingerprint == status.HashedFingerprint && package.InstalledHash == status.HashedAgainst) continue;

                bool modified = PackageFiles.ContentHash(package.Folder!, cancel) != package.InstalledHash;

                // An operation may have reinstalled the package meanwhile; the answer is then about files that are gone.
                if (Find(package.Name)?.InstalledHash != package.InstalledHash || !ReferenceEquals(StatusFor(package.Name), status)) continue;

                changed |= status.Modified != modified;
                status.Modified = modified;
                status.HashedFingerprint = fingerprint;
                status.HashedAgainst = package.InstalledHash;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Being written right now; the next look will see it settled.
            }
        }
        if (changed) Interlocked.Increment(ref _revision);
    }
}
