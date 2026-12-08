// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Prowl.Editor.Packages;

/// <summary>
/// Where a package lives in a git repository: the repository, optionally a ref (tag, branch or commit) and the folder
/// inside it that holds the package. A repository on github.com is reached through GitHub's API and named by owner and
/// repository; any other (GitLab, Bitbucket, a server of one's own, a folder on disk) by its <see cref="Url"/>, which
/// git itself fetches. Written to the manifest in the Unity form, <c>https://github.com/owner/repo.git?path=Packages/tool#v1.2.0</c>
/// or <c>https://gitlab.com/group/repo.git?path=Packages/tool#v1.2.0</c>.
/// </summary>
/// <param name="Owner">The GitHub owner; for another repository, the folder above it on its server, as a display name.</param>
/// <param name="Repository">The repository's name, without <c>.git</c>.</param>
/// <param name="Url">The address git fetches, for a repository not on github.com; null for one on github.com.</param>
public readonly partial record struct RepositoryLocator(string Owner, string Repository, string? Ref = null, string? SubPath = null, string? Url = null)
{
    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnerPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();

    // SHA-1, or SHA-256 for a repository made with --object-format=sha256.
    [GeneratedRegex("^(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    // git's short form for SSH, user@host:path. Both start with a letter or digit, so neither can pass for an option.
    [GeneratedRegex(@"^(?<user>[A-Za-z0-9][A-Za-z0-9._~-]*)@(?<host>[A-Za-z0-9][A-Za-z0-9.-]*):(?<path>[^:]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ScpPattern();

    // A path on this computer: C:\..., C:/..., \\server\share, or /... elsewhere.
    [GeneratedRegex(@"^(?:[A-Za-z]:[\\/]|\\\\|/)", RegexOptions.CultureInvariant)]
    private static partial Regex LocalPathPattern();

    /// <summary>The schemes git is let use: no <c>ext::</c> or other helper that runs a command.</summary>
    internal static readonly string[] s_allowedSchemes = ["https", "http", "ssh", "git", "file"];

    /// <summary>Whether the repository is on github.com, reached through its API; otherwise git fetches <see cref="Url"/>.</summary>
    public bool IsGitHub => Url == null;

    /// <summary>The <c>?path=</c> part of a spec for a folder in the repository, or empty for the root.</summary>
    internal static string PathQuery(string? subPath)
        => string.IsNullOrEmpty(subPath) ? "" : "?path=" + string.Join('/', subPath.Split('/').Select(Uri.EscapeDataString));

    /// <summary>The canonical spec stored in the manifest.</summary>
    public string ToSpec()
    {
        string spec = Url ?? $"https://github.com/{Owner}/{Repository}.git";
        spec += PathQuery(SubPath);
        if (!string.IsNullOrEmpty(Ref)) spec += "#" + Ref;
        return spec;
    }

    /// <summary>Short form for display: <c>owner/repo</c> on GitHub, the host and path elsewhere (<c>gitlab.com/group/repo</c>).</summary>
    public string Slug => Url == null ? $"{Owner}/{Repository}" : Describe(Url).Display;

    /// <summary>The server the repository is on (<c>github.com</c>, <c>gitlab.com</c>), or empty for one on this computer.</summary>
    public string Host => Url == null ? "github.com" : Describe(Url).Host;

    /// <summary>
    /// Who publishes the package, for telling a dependency from someone else apart: the GitHub owner, or the server and
    /// the folders above the repository.
    /// </summary>
    public string Publisher
    {
        get
        {
            if (Url == null) return "github.com/" + Owner.ToLowerInvariant();
            string slug = Slug.ToLowerInvariant();
            int slash = slug.LastIndexOf('/');
            return slash > 0 ? slug[..slash] : slug;
        }
    }

    /// <summary>The repository's page, at the ref and folder on GitHub; elsewhere its page when it has a web address, else null.</summary>
    public string? WebUrl
    {
        get
        {
            if (Url != null) return Describe(Url).Web;
            string url = $"https://github.com/{Owner}/{Repository}";
            if (!string.IsNullOrEmpty(Ref) || !string.IsNullOrEmpty(SubPath))
                url += $"/tree/{Ref ?? "HEAD"}";
            if (!string.IsNullOrEmpty(SubPath))
                url += "/" + SubPath;
            return url;
        }
    }

    /// <summary>Says which repository and folder this is, whatever the spelling, the ref or the source it came through.</summary>
    public string Identity
    {
        get
        {
            // The server's part ignores case, as GitHub does; the folder inside the repository doesn't. The folder is
            // set apart from the repository's path, as a repository in a subgroup (group/repo/tool) is another one.
            string repo = Url == null ? $"github.com/{Owner}/{Repository}".ToLowerInvariant() : Describe(Url).Display;
            if (Url != null) repo = Describe(Url).Host.Length > 0 || PackageFiles.PathComparison != StringComparison.Ordinal ? repo.ToLowerInvariant() : repo;
            return repo + (string.IsNullOrEmpty(SubPath) ? "" : "?path=" + SubPath);
        }
    }

    /// <summary>True when the two point at the same package, whatever ref each names.</summary>
    public bool SamePackageAs(RepositoryLocator other)
        => IsGitHub == other.IsGitHub
        && (IsGitHub
            ? string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase) && string.Equals(Repository, other.Repository, StringComparison.OrdinalIgnoreCase)
            : string.Equals(WithoutGitSuffix(Url!), WithoutGitSuffix(other.Url!), StringComparison.OrdinalIgnoreCase))
        && string.Equals(SubPath ?? "", other.SubPath ?? "", StringComparison.Ordinal);

    /// <summary>Whether <paramref name="reference"/> is a full commit hash.</summary>
    public static bool IsCommitHash(string? reference) => reference != null && CommitPattern().IsMatch(reference);

    /// <summary>
    /// Reads a package spec in any of the forms people paste:
    /// <list type="bullet">
    /// <item><c>https://github.com/owner/repo(.git)(?path=folder)(#ref)</c>, <c>https://github.com/owner/repo/tree/ref/folder</c></item>
    /// <item><c>git@github.com:owner/repo.git#ref</c>, <c>github:owner/repo#ref</c>, <c>owner/repo</c>, <c>owner/repo@ref</c></item>
    /// <item>any other git address: <c>https://gitlab.com/group/repo.git</c>, <c>ssh://git@host/repo.git</c>,
    /// <c>git@host:group/repo.git</c>, <c>file:///C:/repos/repo.git</c> or a path on this computer, each with
    /// <c>?path=</c> and <c>#ref</c> as above</item>
    /// </list>
    /// </summary>
    public static bool TryParse(string? text, out RepositoryLocator locator, out string error)
    {
        locator = default;
        error = "";
        string s = (text ?? "").Trim();
        if (s.Length == 0) { error = "Enter a git repository URL, or owner/repo for GitHub."; return false; }

        // A folder on this computer may have # or ? in its name.
        if (LocalPathPattern().IsMatch(s) && (s.Contains('#') || s.Contains('?')) && Directory.Exists(s))
            return TryParseGit(new Uri(Path.GetFullPath(s)).AbsoluteUri, null, null, out locator, out error);

        string? reference = null;
        int hash = s.IndexOf('#');
        if (hash >= 0)
        {
            reference = s[(hash + 1)..];
            s = s[..hash];
        }

        string? subPath = null;
        int query = s.IndexOf('?');
        if (query >= 0)
        {
            foreach (string pair in s[(query + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0 && pair[..eq].Equals("path", StringComparison.OrdinalIgnoreCase))
                    subPath = Uri.UnescapeDataString(pair[(eq + 1)..]);
            }
            s = s[..query];
        }

        if (reference != null)
        {
            reference = reference.Trim();
            if (reference.Length == 0 || reference == "HEAD") reference = null;
            else if (!IsValidRef(reference)) { error = $"'{reference}' is not a valid tag, branch or commit."; return false; }
        }

        if (subPath != null)
        {
            if (!TryNormalizeSubPath(subPath, out string normalized)) { error = SubPathError(subPath); return false; }
            subPath = normalized.Length == 0 ? null : normalized;
        }

        // A folder on this computer may have spaces in its path; a URL may not.
        if (LocalPathPattern().IsMatch(s))
        {
            if (!Uri.TryCreate(Path.GetFullPath(s), UriKind.Absolute, out Uri? local) || !local.IsFile)
            {
                error = $"'{s}' is not a folder path git can read.";
                return false;
            }
            return TryParseGit(local.AbsoluteUri, reference, subPath, out locator, out error);
        }
        if (s.Any(char.IsWhiteSpace)) { error = "A repository URL cannot contain spaces."; return false; }

        bool shorthand = false;
        if (s.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase)) s = s["git@github.com:".Length..];
        else if (s.StartsWith("github:", StringComparison.OrdinalIgnoreCase)) s = s["github:".Length..];
        else if (TryStripPrefix(ref s, "https://github.com/") || TryStripPrefix(ref s, "http://github.com/")
            || TryStripPrefix(ref s, "https://www.github.com/") || TryStripPrefix(ref s, "www.github.com/")
            || TryStripPrefix(ref s, "github.com/") || TryStripPrefix(ref s, "git+https://github.com/")
            || TryStripPrefix(ref s, "ssh://git@github.com/") || TryStripPrefix(ref s, "git://github.com/")) { }
        else if (s.Contains("://", StringComparison.Ordinal) || ScpPattern().IsMatch(s))
            return TryParseGit(s, reference, subPath, out locator, out error);
        // gitlab.com/group/repo: a host without its https://.
        else if (s.IndexOf('/') is > 0 and var slash && s[..slash].Contains('.'))
            return TryParseGit("https://" + s, reference, subPath, out locator, out error);
        else shorthand = true;

        // owner/repo@ref, the shorthand npm uses. The ref may hold slashes (feature/x).
        if (shorthand && reference == null && s.IndexOf('@') is > 0 and var at)
        {
            reference = s[(at + 1)..].Trim();
            s = s[..at];
            if (reference.Length == 0 || reference == "HEAD") reference = null;
            else if (!IsValidRef(reference)) { error = $"'{reference}' is not a valid tag, branch or commit."; return false; }
        }

        string[] parts = s.Trim('/').Split('/');
        if (parts.Length < 2) { error = "Expected a repository URL, or owner/repo for GitHub (for example prowlengine/prowl-tools)."; return false; }

        string owner = parts[0];
        string repo = parts[1];

        while (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];

        // A browser address: /tree/<ref>/<folder...> or /blob/<ref>/<file>.
        if (parts.Length > 2)
        {
            if (parts.Length >= 4 && (parts[2] == "tree" || parts[2] == "blob") && !shorthand)
            {
                if (reference == null)
                {
                    reference = parts[3];
                    if (!IsValidRef(reference)) { error = $"'{reference}' is not a valid tag, branch or commit."; return false; }
                }
                if (parts.Length > 4 && parts[2] == "tree" && subPath == null)
                {
                    if (!TryNormalizeSubPath(Uri.UnescapeDataString(string.Join('/', parts.Skip(4))), out string normalized)) { error = SubPathError(string.Join('/', parts.Skip(4))); return false; }
                    subPath = normalized.Length == 0 ? null : normalized;
                }
            }
            else
            {
                error = "Unrecognized GitHub address. Use https://github.com/owner/repo, optionally with ?path=folder and #ref.";
                return false;
            }
        }

        if (!OwnerPattern().IsMatch(owner)) { error = $"'{owner}' is not a valid GitHub user or organization name."; return false; }
        if (!RepositoryPattern().IsMatch(repo) || repo is "." or "..") { error = $"'{repo}' is not a valid repository name."; return false; }

        locator = new RepositoryLocator(owner, repo, reference, subPath);
        return true;
    }

    public static bool TryParse(string? text, out RepositoryLocator locator) => TryParse(text, out locator, out _);

    // Any repository but github.com's: the address is kept, written the one way, so the same repository always has
    // the same spec, and the owner and name are read off its path for display.
    private static bool TryParseGit(string address, string? reference, string? subPath, out RepositoryLocator locator, out string error)
    {
        locator = default;
        error = "";
        // npm's git+https:// and git+ssh:// are plain git addresses.
        if (address.StartsWith("git+", StringComparison.OrdinalIgnoreCase) && address.Contains("://", StringComparison.Ordinal)) address = address[4..];
        string url;
        string[] segments;
        if (ScpPattern().Match(address) is { Success: true } scp && !address.Contains("://", StringComparison.Ordinal))
        {
            string host = scp.Groups["host"].Value.ToLowerInvariant();
            if (host is "github.com" or "www.github.com") return OnGitHub(scp.Groups["path"].Value, reference, subPath, out locator, out error);
            string path = scp.Groups["path"].Value.TrimEnd('/');
            url = $"{scp.Groups["user"].Value}@{host}:{path}";
            segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        }
        else
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || !s_allowedSchemes.Contains(uri.Scheme, StringComparer.OrdinalIgnoreCase))
            {
                error = "Use an https://, ssh://, git:// or file:// address, or git@host:path.";
                return false;
            }
            // A password in the manifest would be committed for everyone to read: git asks for it, or its credential manager has it.
            // A plain user name is fine (https://user@bitbucket.org/...); git:// has no sign-in, so a name there is a token.
            if (uri.UserInfo.Contains(':') || LooksLikeToken(Uri.UnescapeDataString(uri.UserInfo))
                || (uri.UserInfo.Length > 0 && uri.Scheme.Equals("git", StringComparison.OrdinalIgnoreCase)))
            {
                error = "Leave passwords and tokens out of the address: git asks for them, or uses your credential manager or SSH key.";
                return false;
            }
            if (!uri.IsFile && uri.Host.Length == 0) { error = "The address has no server in it."; return false; }
            // github.com however it is written goes through GitHub's API, as owner/repo.
            if (!uri.IsFile && uri.Host is "github.com" or "www.github.com") return OnGitHub(uri.AbsolutePath, reference, subPath, out locator, out error);

            // GitLab's browser address: /group/repo/-/tree/<ref>/<folder...> or /-/blob/<ref>/<file>.
            string repoPath = uri.AbsolutePath;
            string[] browse = repoPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int dash = Array.IndexOf(browse, "-");
            if (!uri.IsFile && dash > 0 && browse.Length > dash + 2 && browse[dash + 1] is "tree" or "blob")
            {
                if (reference == null)
                {
                    reference = Uri.UnescapeDataString(browse[dash + 2]);
                    if (!IsValidRef(reference)) { error = $"'{reference}' is not a valid tag, branch or commit."; return false; }
                }
                if (browse[dash + 1] == "tree" && subPath == null)
                {
                    if (!TryNormalizeSubPath(Uri.UnescapeDataString(string.Join('/', browse.Skip(dash + 3))), out string normalized)) { error = SubPathError(string.Join('/', browse.Skip(dash + 3))); return false; }
                    subPath = normalized.Length == 0 ? null : normalized;
                }
                repoPath = "/" + string.Join('/', browse.Take(dash));
            }

            url = uri.IsFile
                ? uri.AbsoluteUri.TrimEnd('/')
                : uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.UserInfo, UriFormat.UriEscaped) + repoPath.TrimEnd('/');
            segments = repoPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        }

        if (segments.Length == 0) { error = "The address names no repository: it needs a path after the server."; return false; }
        string repo = segments[^1];
        while (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
        if (repo.Length == 0 || repo is "." or ".." || repo.Any(char.IsControl)) { error = $"'{segments[^1]}' is not a valid repository name."; return false; }
        string owner = segments.Length > 1 ? segments[^2] : Describe(url).Host;

        locator = new RepositoryLocator(owner, repo, reference, subPath, url);
        return true;
    }

    // GitHub's and GitLab's token prefixes, or anything as long as a token.
    private static bool LooksLikeToken(string user)
        => user.Length >= 30 || new[] { "ghp_", "gho_", "ghu_", "ghs_", "ghr_", "github_pat_", "glpat-" }.Any(p => user.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static bool OnGitHub(string path, string? reference, string? subPath, out RepositoryLocator locator, out string error)
    {
        locator = default;
        if (!TryParse("https://github.com/" + path.TrimStart('/'), out RepositoryLocator onGitHub, out error)) return false;
        locator = onGitHub with { Ref = reference ?? onGitHub.Ref, SubPath = subPath ?? onGitHub.SubPath };
        return true;
    }

    // What a git address shows: its server, how it reads on screen, and its web page when it has one.
    private static (string Host, string Display, string? Web) Describe(string url)
    {
        if (ScpPattern().Match(url) is { Success: true } scp && !url.Contains("://", StringComparison.Ordinal))
        {
            string host = scp.Groups["host"].Value;
            return (host, $"{host}/{WithoutGitSuffix(scp.Groups["path"].Value).TrimStart('/')}", null);
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return ("", url, null);
        if (uri.IsFile) return ("", WithoutGitSuffix(uri.LocalPath.Replace('\\', '/')), null);

        string path = WithoutGitSuffix(Uri.UnescapeDataString(uri.AbsolutePath)).TrimEnd('/');
        string server = uri.IsDefaultPort || uri.Port < 0 ? uri.Host : $"{uri.Host}:{uri.Port}";
        string? web = uri.Scheme is "https" or "http"
            ? $"{uri.Scheme}://{server}{WithoutGitSuffix(uri.AbsolutePath).TrimEnd('/')}"
            : null;
        return (uri.Host, server + path, web);
    }

    private static string WithoutGitSuffix(string path)
        => path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;

    /// <summary>
    /// Whether <paramref name="reference"/> can name a git ref, by git's own rules (<c>git check-ref-format</c>) less the
    /// ones that never come up in a pasted tag or branch.
    /// </summary>
    public static bool IsValidRef(string reference)
    {
        if (reference.Length is 0 or > 250 || reference == "@") return false;
        if (reference.Split('/').Any(part => part.StartsWith('.'))) return false;
        if (reference.StartsWith('/') || reference.EndsWith('/') || reference.EndsWith('.') || reference.StartsWith('-')) return false;
        if (reference.Contains("..", StringComparison.Ordinal) || reference.Contains("//", StringComparison.Ordinal) || reference.Contains("@{", StringComparison.Ordinal)) return false;
        if (reference.EndsWith(".lock", StringComparison.Ordinal)) return false;
        foreach (char c in reference)
            if (char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\') return false;
        return true;
    }

    /// <summary>A folder inside a repository, as forward slashed segments with no way out of the repository.</summary>
    public static bool TryNormalizeSubPath(string path, out string normalized)
    {
        normalized = "";
        string[] segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
            if (segment.StartsWith('.') || segment.Any(c => char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|'))
                return false;
        normalized = string.Join('/', segments);
        return true;
    }

    private static string SubPathError(string path)
        => path.Replace('\\', '/').Split('/').Any(s => s.StartsWith('.'))
            ? $"'{path}' has a folder starting with '.', which is hidden and never installed. Point ?path= at a visible folder."
            : $"'{path}' is not a valid folder inside the repository.";

    private static bool TryStripPrefix(ref string s, string prefix)
    {
        if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        s = s[prefix.Length..];
        return true;
    }

    public override string ToString() => ToSpec();
}
