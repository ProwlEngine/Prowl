// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Diagnostics;

using Prowl.Editor.Packages;

namespace Prowl.Editor.Test;

/// <summary>A git repository in a temporary folder, committed to with the git command line.</summary>
internal sealed class LocalGitRepository : IDisposable
{
    public string Folder { get; }

    /// <summary>Its address, as a package spec names it.</summary>
    public string Url => new Uri(Folder).AbsoluteUri;

    /// <param name="folder">Where to make it; a new temporary folder by default.</param>
    /// <param name="objectFormat">The hash its objects are named by, sha1 or sha256.</param>
    public LocalGitRepository(string? folder = null, string objectFormat = "sha1")
    {
        Folder = folder ?? Path.Combine(Path.GetTempPath(), "prowl-git-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Folder);
        Git("init", "--quiet", "--initial-branch=main", "--object-format=" + objectFormat);
    }

    /// <summary>Whether this git can make a repository named by SHA-256.</summary>
    public static bool GitSupportsSha256()
    {
        if (!GitIsInstalled()) return false;
        string folder = Path.Combine(Path.GetTempPath(), "prowl-git-sha256-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        try { return RunGit(folder, "init", "--quiet", "--object-format=sha256").Exit == 0; }
        finally { PackageFiles.DeleteDirectory(folder); }
    }

    /// <summary>Writes <paramref name="files"/> (relative path to content) and commits them. Returns the commit.</summary>
    public string Commit(Dictionary<string, string> files)
    {
        foreach ((string relative, string content) in files)
        {
            string path = Path.Combine(Folder, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        Git("add", "--all");
        Git("commit", "--quiet", "--message", "change");
        return Git("rev-parse", "HEAD").Trim();
    }

    /// <summary>Moves the branch back to <paramref name="commit"/>, leaving the commits after it on no branch.</summary>
    public void ResetTo(string commit) => Git("reset", "--quiet", "--hard", commit);

    /// <summary>Points <paramref name="name"/> (a full ref) at <paramref name="commit"/>.</summary>
    public void SetRef(string name, string commit) => Git("update-ref", name, commit);

    public string Head => Git("rev-parse", "HEAD").Trim();

    public void Tag(string name, bool annotated)
    {
        if (annotated) Git("tag", "--annotate", name, "--message", name);
        else Git("tag", name);
    }

    public static bool GitIsInstalled()
    {
        try { return RunGit(Path.GetTempPath(), "--version").Exit == 0; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }

    public static bool GitLfsIsInstalled() => GitIsInstalled() && RunGit(Path.GetTempPath(), "lfs", "version").Exit == 0;

    /// <summary>A stand-in for git in <paramref name="folder"/> that runs one line, of batch on Windows or sh elsewhere,
    /// then fails "git config" and succeeds at anything else.</summary>
    public static string FakeGit(string folder, string batch, string sh)
    {
        if (OperatingSystem.IsWindows())
        {
            string cmd = Path.Combine(folder, "git.cmd");
            File.WriteAllText(cmd, $"@echo off\r\n{batch}\r\nif \"%1\"==\"config\" exit /b 1\r\nexit /b 0\r\n");
            return cmd;
        }
        string script = Path.Combine(folder, "git");
        File.WriteAllText(script, $"#!/bin/sh\n{sh}\n[ \"$1\" = config ] && exit 1\nexit 0\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    /// <summary>A <see cref="FakeGit"/> that appends what <paramref name="variable"/> holds, in brackets, to <paramref name="seen"/>.</summary>
    public static string EchoingGit(string folder, string variable, string seen)
        => FakeGit(folder, $"echo [%{variable}%]>>\"{seen}\"", $"echo \"[${variable}]\" >> '{seen}'");

    private string Git(params string[] args)
    {
        (int exit, string output, string error) = RunGit(Folder, args);
        if (exit != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output;
    }

    // An identity and settings of its own, so the user's git config (signing, hooks, a default branch) plays no part.
    private static (int Exit, string Output, string Error) RunGit(string folder, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string setting in new[] { "user.name=Prowl Tests", "user.email=tests@prowl.invalid", "commit.gpgsign=false", "tag.gpgsign=false", "core.autocrlf=false" })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(setting);
        }
        foreach (string arg in args) start.ArgumentList.Add(arg);
        // A test may point GIT_DIR elsewhere while this runs.
        foreach (string inherited in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" }) start.Environment.Remove(inherited);
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }

    public void Dispose()
    {
        try { PackageFiles.DeleteDirectory(Folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
