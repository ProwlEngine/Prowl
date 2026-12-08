// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Prowl.Editor.Packages;

/// <summary>
/// The little of git the package manager needs, through the git command line: listing tags, turning a ref into a
/// commit, and fetching a commit's files as a zip laid out as GitHub's are, so the rest of an install is the same
/// whichever fetched it. Used for every repository when git is installed, github.com's too. Signing in is git's own
/// (an SSH key, a credential manager), so a private repository works here as it does for git itself.
/// </summary>
public sealed partial class GitClient
{
    /// <summary>What to do without git, for messages that need it.</summary>
    public const string InstallHint = "Install git from https://git-scm.com, then restart the editor";

    private static readonly TimeSpan s_listTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan s_fetchTimeout = TimeSpan.FromMinutes(15);

    private readonly string _git;

    /// <param name="git">The git program; by default the one on PATH.</param>
    public GitClient(string git = "git")
    {
        _git = git;
        _userSsh = new Lazy<bool>(UserSetsSsh, LazyThreadSafetyMode.PublicationOnly);
    }

    private GitClient(string git, Lazy<bool> userSsh)
    {
        _git = git;
        _userSsh = userSsh;
    }

    // Where git runs when it has no repository of its own: an empty folder git is kept from searching above, so no
    // repository's local settings apply.
    private static string OutsideAnyRepository => PackageCache.PrivateFolder("git", "outside");

    /// <summary>A new empty folder only the user can open, for a checkout the caller deletes after.</summary>
    internal static string NewWorkFolder()
    {
        if (Interlocked.Exchange(ref s_swept, 1) == 0) DeleteOldWorkFolders();
        return PackageCache.PrivateFolder("git", Guid.NewGuid().ToString("N"));
    }

    private static int s_swept;

    /// <summary>Deletes checkouts over a day old that an earlier run of the editor left behind.</summary>
    internal static void DeleteOldWorkFolders()
    {
        foreach (string folder in Directory.EnumerateDirectories(PackageCache.PrivateFolder("git")))
        {
            if (!Guid.TryParseExact(Path.GetFileName(folder), "N", out _)) continue;
            try { if (Directory.GetLastWriteTimeUtc(folder) < DateTime.UtcNow.AddDays(-1)) PackageFiles.DeleteDirectory(folder); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // A checkout in use is marked as new at each step, so a sweep never takes it for one left behind.
    private static void KeepFresh(string work)
    {
        try { Directory.SetLastWriteTimeUtc(work, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void StayOutsideAnyRepository(ProcessStartInfo start)
    {
        start.WorkingDirectory = OutsideAnyRepository;
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(start.WorkingDirectory);
    }

    // Whether the user chose how git runs ssh, which is then left alone.
    private readonly Lazy<bool> _userSsh;

    private bool UserSetsSsh()
    {
        if (Environment.GetEnvironmentVariable("GIT_SSH_COMMAND") != null || Environment.GetEnvironmentVariable("GIT_SSH") != null) return true;
        try
        {
            // The user's and the system's settings, read from outside any repository as the packages' own git runs.
            var start = new ProcessStartInfo(_git, ["config", "--get", "core.sshCommand"])
            {
                RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (string inherited in s_repositoryVariables) start.Environment.Remove(inherited);
            StayOutsideAnyRepository(start);
            using Process? config = Process.Start(start);
            if (config == null) return false;
            Task<string> output = config.StandardOutput.ReadToEndAsync();
            if (!config.WaitForExit(5000))
            {
                try { config.Kill(); }
                catch (InvalidOperationException) { }
                return false;
            }
            return config.ExitCode == 0 && output.Result.Trim().Length > 0;
        }
        catch (Win32Exception) { return false; }
    }

    /// <summary>
    /// Where repositories on github.com are fetched from with git, as <c>{GitHubBase}owner/repo.git</c>. Null leaves
    /// them to GitHub's API.
    /// </summary>
    public string? GitHubBase { get; init; } = "https://github.com/";

    /// <summary>
    /// A GitHub token, sent to <see cref="GitHubBase"/> and nowhere else, so a private repository the editor was given
    /// a token for needs no git sign-in as well.
    /// </summary>
    public string? GitHubToken { get; init; } = GitHubClient.TokenFromEnvironment();

    /// <summary>The same git, sending no GitHub token.</summary>
    internal GitClient WithoutGitHubToken()
        => GitHubToken == null ? this : _withoutToken ??= new(_git, _userSsh) { GitHubBase = GitHubBase, GitHubToken = null, FetchSingleCommits = FetchSingleCommits };

    private GitClient? _withoutToken;

    /// <summary>The address git fetches a github.com repository from.</summary>
    public string GitHubUrl(string owner, string repository)
        => $"{GitHubBase ?? throw new InvalidOperationException("github.com repositories aren't fetched with git.")}{owner}/{repository}.git";

    /// <summary>
    /// Whether a download first asks for its one commit alone. Off, it goes straight to fetching branches and tags, as
    /// it does with a server that refuses: for tests, since a repository on disk hands out any commit.
    /// </summary>
    internal bool FetchSingleCommits { get; init; } = true;

    /// <summary>The commit <paramref name="reference"/> (a tag, branch or full commit hash; null for the default branch) points at.</summary>
    public async Task<string> ResolveCommitAsync(string url, string? reference, CancellationToken cancel, bool interactive = true)
    {
        if (RepositoryLocator.IsCommitHash(reference)) return reference!.ToLowerInvariant();
        string what = Display(url);
        if (reference == "HEAD") reference = null;

        if (reference == null)
        {
            string output = await RunOrThrowAsync(null, url, s_listTimeout, $"read {what}", cancel, interactive, "ls-remote", "--", url, "HEAD").ConfigureAwait(false);
            return ParseRefs(output).FirstOrDefault(r => r.Name == "HEAD").Commit
                ?? throw new PackageException($"{what} has no default branch to install from. Add #branch or #tag to the address.");
        }

        // As git itself reads a name: a tag first, then a branch. An annotated tag is followed to its commit.
        bool full = reference.StartsWith("refs/", StringComparison.Ordinal);
        string[] list = full ? ["ls-remote", "--", url, reference, reference + "^{}"] : ["ls-remote", "--tags", "--heads", "--", url];
        IReadOnlyList<(string Name, string Commit)> refs = ParseRefs(
            await RunOrThrowAsync(null, url, s_listTimeout, $"read {what}", cancel, interactive, list).ConfigureAwait(false));
        string? Find(string name) => refs.FirstOrDefault(r => r.Name == name).Commit;
        string? commit = Find($"refs/tags/{reference}^{{}}") ?? Find($"refs/tags/{reference}") ?? Find($"refs/heads/{reference}")
            ?? (full ? Find(reference + "^{}") ?? Find(reference) : null);
        if (commit != null) return commit;

        throw new PackageException(ShortHash().IsMatch(reference)
            ? $"'{reference}' looks like a shortened commit, which git can't look up in {what} without downloading it. Use the full commit hash."
            : $"{what} has no tag or branch named '{reference}'.");
    }

    /// <summary>The repository's tags, each with the commit it points at.</summary>
    public async Task<IReadOnlyList<GitHubTag>> ListTagsAsync(string url, CancellationToken cancel, bool interactive = true)
    {
        string output = await RunOrThrowAsync(null, url, s_listTimeout, $"read {Display(url)}", cancel, interactive, "ls-remote", "--tags", "--", url).ConfigureAwait(false);
        // An annotated tag is listed twice: as itself, then as name^{} for the commit it points at, which is the one wanted.
        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, string commit) in ParseRefs(output))
        {
            if (!name.StartsWith("refs/tags/", StringComparison.Ordinal)) continue;
            string tag = name["refs/tags/".Length..];
            if (tag.EndsWith("^{}", StringComparison.Ordinal)) tags[tag[..^3]] = commit;
            else tags.TryAdd(tag, commit);
        }
        return [.. tags.Select(t => new GitHubTag(t.Key, t.Value))];
    }

    /// <summary>
    /// Fetches <paramref name="commit"/> into a repository made in <paramref name="work"/> (an empty folder the caller
    /// deletes after) and writes its files to <paramref name="destination"/> as a zip, everything under one folder and
    /// the commit as its comment, as a GitHub archive has. Only that commit is fetched where the server allows it; a
    /// server that doesn't has its branches and tags fetched instead, and <paramref name="reference"/> when it is a full ref.
    /// </summary>
    public async Task DownloadArchiveAsync(string url, string commit, string work, Stream destination,
        IProgress<string>? status, IProgress<(long Received, long? Total)>? progress, CancellationToken cancel, string? reference = null)
    {
        if (!RepositoryLocator.IsCommitHash(commit)) throw new ArgumentException("A full commit hash is needed.", nameof(commit));
        string what = Display(url);
        string repo = Path.Combine(work, "repo");
        Directory.CreateDirectory(repo);
        KeepFresh(work);
        await RunOrThrowAsync(repo, null, s_listTimeout, $"set up a repository for {what}", cancel, true, InitFor(commit)).ConfigureAwait(false);
        // git-lfs downloads from the remote, so it needs one, even for a file:// address.
        await RunOrThrowAsync(repo, null, s_listTimeout, $"set up a repository for {what}", cancel, true, "remote", "add", "origin", url).ConfigureAwait(false);

        status?.Report($"Fetching {what}…");
        Action<string> fetching = line =>
        {
            if (FetchProgress().Match(line) is { Success: true } m && int.TryParse(m.Groups["pct"].Value, out int pct))
                status?.Report($"Fetching {what}… {m.Groups["stage"].Value.ToLowerInvariant()} {pct}%");
        };
        (int exit, string error) = (1, "");
        if (FetchSingleCommits)
            (exit, _, error) = await RunAsync(repo, url, s_fetchTimeout, cancel, fetching, true,
                "fetch", "--depth", "1", "--no-tags", "--progress", "--", url, commit).ConfigureAwait(false);
        if (exit != 0)
        {
            // A server that won't hand out a single commit may still have it on a branch or tag: fetched whole, then
            // looked for. One that can't be reached at all fails the same way twice, and says why the second time.
            List<string> fetch = ["fetch", "--no-tags", "--progress", "--", url, "+refs/heads/*:refs/remotes/origin/*", "+refs/tags/*:refs/tags/*"];
            if (reference != null && reference.StartsWith("refs/", StringComparison.Ordinal) && RepositoryLocator.IsValidRef(reference))
                fetch.Add($"+{reference}:refs/prowl/wanted");
            KeepFresh(work);
            (exit, _, error) = await RunAsync(repo, url, s_fetchTimeout, cancel, fetching, true, [.. fetch]).ConfigureAwait(false);
            if (exit != 0) throw Failure($"fetch {what}", error);
            (int found, _, _) = await RunAsync(repo, null, s_listTimeout, cancel, null, true, "cat-file", "-e", commit + "^{commit}").ConfigureAwait(false);
            if (found != 0) throw new PackageException($"{what} has no commit {commit[..7]}: it may have been rewritten or removed from the repository.");
        }

        // A checkout rather than git archive, so files kept in Git LFS come out whole when git-lfs is installed. Line
        // endings and symlinks are fixed so the archive has the same bytes on every machine.
        KeepFresh(work);
        status?.Report($"Checking out {what}…");
        await RunOrThrowAsync(repo, url, s_fetchTimeout, $"check out {what}", cancel, true,
            "-c", "core.longpaths=true", "-c", "advice.detachedHead=false", "-c", "core.autocrlf=false", "-c", "core.eol=lf",
            "-c", "core.symlinks=false", "checkout", "--quiet", "--detach", commit).ConfigureAwait(false);
        await ThrowIfLfsMissingAsync(repo, what, cancel).ConfigureAwait(false);

        // git archive is what a GitHub download is made from: its list of files leaves out those marked export-ignore.
        KeepFresh(work);
        string listing = Path.Combine(work, "listing.zip");
        await RunOrThrowAsync(repo, null, s_fetchTimeout, $"list the files of {what}", cancel, true,
            "archive", "--format=zip", "-0", "-o", listing, commit).ConfigureAwait(false);
        HashSet<string> exported;
        using (ZipArchive archive = ZipFile.OpenRead(listing))
            exported = [.. archive.Entries.Where(e => !e.FullName.EndsWith('/')).Select(e => e.FullName)];
        File.Delete(listing);

        KeepFresh(work);
        WriteZip(repo, commit, destination, what, progress, cancel, exported);
    }

    /// <summary>The folders at <paramref name="reference"/> (null for the default branch) that hold a package.json, read without downloading the files.</summary>
    public async Task<IReadOnlyList<string>> ListPackageFoldersAsync(string url, string? reference, CancellationToken cancel)
    {
        string commit = await ResolveCommitAsync(url, reference, cancel).ConfigureAwait(false);
        string what = Display(url);
        string repo = NewWorkFolder();
        try
        {
            await RunOrThrowAsync(repo, null, s_listTimeout, $"set up a repository for {what}", cancel, true, InitFor(commit)).ConfigureAwait(false);
            (int exit, _, string error) = await RunAsync(repo, url, s_fetchTimeout, cancel, null, true,
                "fetch", "--depth", "1", "--filter=blob:none", "--no-tags", "--", url, commit).ConfigureAwait(false);
            if (exit != 0) throw Failure($"read {what}", error);
            KeepFresh(repo);
            string listed = await RunOrThrowAsync(repo, null, s_listTimeout, $"read {what}", cancel, true, "ls-tree", "-r", "-z", "--name-only", commit).ConfigureAwait(false);
            return PackageFoldersIn(listed.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            try { PackageFiles.DeleteDirectory(repo); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // A repository named by SHA-256 has 64 character commits, and only a repository of the same kind can fetch from it.
    private static string[] InitFor(string commit) => commit.Length == 64 ? ["init", "--quiet", "--object-format=sha256"] : ["init", "--quiet"];

    /// <summary>The folders among <paramref name="paths"/> that hold a package.json, leaving out hidden ones and node_modules.</summary>
    internal static List<string> PackageFoldersIn(IEnumerable<string> paths)
    {
        var folders = new List<string>();
        foreach (string path in paths)
        {
            if (path != "package.json" && !path.EndsWith("/package.json", StringComparison.Ordinal)) continue;
            string folder = path.Length == "package.json".Length ? "" : path[..^"/package.json".Length];
            if (folder.Split('/').Any(seg => seg.StartsWith('.') || seg == "node_modules")) continue;
            folders.Add(folder);
        }
        return [.. folders.Order(StringComparer.Ordinal)];
    }

    /// <summary>Whether git can be run at all.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken cancel = default)
    {
        try { return (await RunAsync(null, null, TimeSpan.FromSeconds(20), cancel, null, false, "--version").ConfigureAwait(false)).Exit == 0; }
        catch (PackageException) { return false; }
    }

    // ================================================================
    //  The files, as a zip
    // ================================================================

    private static readonly DateTimeOffset s_archiveTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Stored, not compressed: it is unpacked again at once, on the same disk.
    internal static void WriteZip(string repo, string commit, Stream destination, string what,
        IProgress<(long Received, long? Total)>? progress, CancellationToken cancel, IReadOnlySet<string>? only = null)
    {
        // A checkout can hold symlinks, and following one would copy a file from outside it. Hidden files are kept, as
        // .NET marks every dotfile hidden on Unix but not on Windows, and the archive must be the same on both.
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        List<string> files = [.. Directory.EnumerateFiles(repo, "*", options)
            .Where(f => !Path.GetRelativePath(repo, f).Replace('\\', '/').Split('/').Any(PackageFiles.IsGit))
            .Where(f => only == null || only.Contains(Path.GetRelativePath(repo, f).Replace('\\', '/')))
            .Order(StringComparer.Ordinal)];
        long total = files.Sum(f => new FileInfo(f).Length);
        if (total > GitHubClient.MaxArchiveBytes)
            throw new PackageException($"{what} is {total / (1024 * 1024):N0} MB, over the {GitHubClient.MaxArchiveBytes / (1024 * 1024):N0} MB download limit.");

        using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        zip.Comment = commit;
        long written = 0;
        foreach (string file in files)
        {
            cancel.ThrowIfCancellationRequested();
            string name = "package/" + Path.GetRelativePath(repo, file).Replace('\\', '/');
            // A fixed time and order keep the archive hash the same on every fetch of the commit.
            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
            entry.LastWriteTime = s_archiveTime;
            using (Stream output = entry.Open())
            using (FileStream input = File.OpenRead(file))
                input.CopyTo(output);
            written += new FileInfo(file).Length;
            progress?.Report((written, total));
        }
    }

    // A repository keeping files in Git LFS has small pointer files in their place until git-lfs fetches them.
    private async Task ThrowIfLfsMissingAsync(string repo, string what, CancellationToken cancel)
    {
        bool usesLfs = Directory.EnumerateFiles(repo, ".gitattributes", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(repo, f).Replace('\\', '/').StartsWith(".git/", StringComparison.Ordinal))
            .Any(f => File.ReadAllText(f).Contains("filter=lfs", StringComparison.Ordinal));
        if (!usesLfs) return;
        // Only files still holding a pointer matter: LFS lines in .gitattributes alone, with the files committed as they are, need nothing.
        string[] pointers = [.. Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(repo, f).Replace('\\', '/'))
            .Where(f => !f.StartsWith(".git/", StringComparison.Ordinal) && IsLfsPointer(Path.Combine(repo, f)))];
        if (pointers.Length == 0) return;

        string message = $"{what} keeps some files in Git LFS, which needs git-lfs installed to download: install it from https://git-lfs.com, then try again.";
        (int exit, _, _) = await RunAsync(repo, null, s_listTimeout, cancel, null, false, "lfs", "version").ConfigureAwait(false);
        if (exit != 0) throw new PackageException(message);

        // git-lfs installed but not set up (no git lfs install) leaves the pointers in place without a word.
        // In batches, so a repository with many pointers stays under the command line limit (32K on Windows).
        foreach (string[] batch in Batches(pointers, 16_000))
        {
            string attributes = await RunOrThrowAsync(repo, null, s_listTimeout, $"read the attributes of {what}", cancel, false,
                ["check-attr", "filter", "--", .. batch]).ConfigureAwait(false);
            if (attributes.Split('\n').Any(l => l.TrimEnd().EndsWith(": filter: lfs", StringComparison.Ordinal)))
                throw new PackageException(message + " If it is installed, run git lfs install once.");
        }
    }

    internal static IEnumerable<string[]> Batches(IReadOnlyList<string> args, int maxChars)
    {
        var batch = new List<string>();
        int length = 0;
        foreach (string arg in args)
        {
            if (batch.Count > 0 && length + arg.Length + 3 > maxChars)
            {
                yield return [.. batch];
                batch.Clear();
                length = 0;
            }
            batch.Add(arg);
            length += arg.Length + 3;
        }
        if (batch.Count > 0) yield return [.. batch];
    }

    private static bool IsLfsPointer(string file)
    {
        const string Header = "version https://git-lfs.github.com/spec/v1";
        long length = new FileInfo(file).Length;
        if (length < Header.Length || length > 1024) return false;
        using FileStream stream = File.OpenRead(file);
        byte[] start = new byte[Header.Length];
        return stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false) == start.Length && Encoding.ASCII.GetString(start) == Header;
    }

    // ================================================================
    //  Running git
    // ================================================================

    private async Task<string> RunOrThrowAsync(string? directory, string? url, TimeSpan timeout, string doing, CancellationToken cancel, bool interactive, params string[] args)
    {
        (int exit, string output, string error) = await RunAsync(directory, url, timeout, cancel, null, interactive, args).ConfigureAwait(false);
        if (exit != 0) throw Failure(doing, error);
        return output;
    }

    /// <summary>
    /// Runs git with <paramref name="args"/>, never waiting on a prompt: one that needs a password it has no way to get
    /// fails instead, and a credential manager may still ask in a window of its own. Only plain transports are allowed,
    /// so an address in a shared manifest can't make git run a command. <paramref name="url"/> is the remote it talks to, if any.
    /// </summary>
    private async Task<(int Exit, string Output, string Error)> RunAsync(string? directory, string? url, TimeSpan timeout, CancellationToken cancel,
        Action<string>? onErrorLine, bool interactive, params string[] args)
    {
        var start = new ProcessStartInfo(_git)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        // Left over from a hook or a terminal inside another repository, these would point git at that one instead.
        foreach (string inherited in s_repositoryVariables) start.Environment.Remove(inherited);
        if (directory != null) start.WorkingDirectory = directory;
        else StayOutsideAnyRepository(start);
        // Files kept in Git LFS are always downloaded whole.
        start.Environment.Remove("GIT_LFS_SKIP_SMUDGE");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ALLOW_PROTOCOL"] = string.Join(':', RepositoryLocator.s_allowedSchemes);
        start.Environment["LC_ALL"] = "C";
        // ssh asks for a host key or a passphrase on a terminal nobody sees, and would wait until the timeout.
        if (!_userSsh.Value) start.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
        // A look nobody asked for just now must not open a sign-in window: Git Credential Manager is told not to.
        if (!interactive || PackageSources.IsUnattended)
        {
            start.Environment["GCM_INTERACTIVE"] = "never";
            // ssh asks no askpass program, and git, without a helper of the user's own, doesn't fall back to ssh's window.
            start.Environment["SSH_ASKPASS_REQUIRE"] = "never";
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GIT_ASKPASS"))) start.Environment.Remove("SSH_ASKPASS");
        }
        // As GitHub's own checkout action does: the token as a header for GitHub's address alone. In the environment,
        // not the command line, where other programs could read it.
        if (GitHubToken is { Length: > 0 } token && GitHubBase != null && url != null && url.StartsWith(GitHubBase, StringComparison.OrdinalIgnoreCase))
            AddConfig(start.Environment, $"http.{GitHubBase}.extraheader",
                "AUTHORIZATION: basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token)));

        Process process;
        try { process = Process.Start(start) ?? throw new PackageException($"git could not be started. {InstallHint}."); }
        // Only "file not found" means git is missing; a command line too long, say, is something else.
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2) { throw new PackageException($"Packages from repositories not on GitHub are fetched with git, which isn't installed or isn't on PATH. {InstallHint}."); }
        catch (Win32Exception ex) { throw new PackageException($"git could not be started: {ex.Message}"); }

        using (process)
        {
            process.StandardInput.Close();
            var output = new StringBuilder();
            var error = new StringBuilder();
            Task outputDone = ReadAllAsync(process.StandardOutput, output);
            Task errorDone = ReadLinesAsync(process.StandardError, error, onErrorLine);

            using CancellationTokenSource limit = GitHubClient.Timeout(timeout, cancel);
            try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                cancel.ThrowIfCancellationRequested();
                string took = timeout.TotalMinutes >= 1 ? $"{timeout.TotalMinutes:0} minutes" : $"{timeout.TotalSeconds:0} seconds";
                throw new PackageException($"git took longer than {took} and was stopped. Check the connection and try again.");
            }

            // A helper git started (an ssh master connection, a credential cache) can keep the pipes open after git exits.
            try { await Task.WhenAll(outputDone, errorDone).WaitAsync(s_pipeGrace, cancel).ConfigureAwait(false); }
            catch (TimeoutException) { }
            lock (output) lock (error) return (process.ExitCode, output.ToString(), error.ToString());
        }
    }

    private static readonly TimeSpan s_pipeGrace = TimeSpan.FromSeconds(5);

    private static readonly string[] s_repositoryVariables = ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY",
        "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_COMMON_DIR", "GIT_NAMESPACE", "GIT_PREFIX"];

    private static async Task ReadAllAsync(StreamReader reader, StringBuilder all)
    {
        char[] buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
            lock (all) all.Append(buffer, 0, read);
    }

    /// <summary>Adds a setting for git to read from the environment (git 2.31 on), after any the environment already has.</summary>
    internal static void AddConfig(IDictionary<string, string?> environment, string key, string value)
    {
        int count = environment.TryGetValue("GIT_CONFIG_COUNT", out string? had) && int.TryParse(had, out int n) && n > 0 ? n : 0;
        environment[$"GIT_CONFIG_KEY_{count}"] = key;
        environment[$"GIT_CONFIG_VALUE_{count}"] = value;
        environment["GIT_CONFIG_COUNT"] = (count + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // git's progress rewrites one line with carriage returns: each piece is passed on as it comes.
    private static async Task ReadLinesAsync(StreamReader reader, StringBuilder all, Action<string>? onLine)
    {
        var line = new StringBuilder();
        char[] buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (c is '\r' or '\n')
                {
                    if (line.Length > 0)
                    {
                        onLine?.Invoke(line.ToString());
                        lock (all) all.Append(line).Append('\n');
                        line.Clear();
                    }
                }
                else line.Append(c);
            }
        }
        if (line.Length > 0)
        {
            onLine?.Invoke(line.ToString());
            lock (all) all.Append(line);
        }
    }

    internal const string SignInHint = " If the repository is private, sign in to it with git first (cloning it once in a terminal does), or check your SSH key.";

    // What git said went wrong, kept to its own words, with what to do for the usual ones.
    private static PackageException Failure(string doing, string error)
    {
        string[] lines = [.. error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !FetchProgress().IsMatch(l))];
        string said = lines.FirstOrDefault(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal))
            ?? lines.LastOrDefault() ?? "it gave no reason";
        said = Regex.Replace(said, "^(fatal|error): ", "");
        string hint = error.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) || error.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
                || error.Contains("could not read Username", StringComparison.OrdinalIgnoreCase) || error.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
            ? SignInHint
            : "";
        string message = $"git couldn't {doing}: {said.TrimEnd('.')}.{hint}";
        // "unable to access" is git's HTTP failing (no connection, a proxy, a certificate), not the repository.
        return said.StartsWith("unable to access", StringComparison.Ordinal) ? new GitUnreachableException(message) : new PackageException(message);
    }

    private static List<(string Name, string Commit)> ParseRefs(string output)
    {
        var refs = new List<(string, string)>();
        foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int tab = line.IndexOf('\t');
            if (tab <= 0) continue;
            string commit = line[..tab].ToLowerInvariant();
            if (RepositoryLocator.IsCommitHash(commit)) refs.Add((line[(tab + 1)..], commit));
        }
        return refs;
    }

    private static string Display(string url) => RepositoryLocator.TryParse(url, out RepositoryLocator locator) ? locator.Slug : url;

    [GeneratedRegex("^[0-9a-fA-F]{7,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ShortHash();

    [GeneratedRegex(@"^(?<stage>Receiving objects|Resolving deltas|Counting objects|Compressing objects):\s+(?<pct>\d+)%", RegexOptions.CultureInvariant)]
    private static partial Regex FetchProgress();
}
