// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.GUI;
using Prowl.Editor.Utils;
using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Checks that the launcher survives, and reports, projects it can't use.</summary>
public class ProjectLauncherTests : EditorTestHarness
{
    /// <summary>A project whose .prowl file is in use elsewhere has an unknown version, rather than breaking the launcher.</summary>
    [Fact]
    public void VersionOf_LockedProwlFile_IsUnknown()
    {
        string prowlFile = Assert.Single(Directory.GetFiles(Project.RootPath, "*.prowl"));
        using var locked = new FileStream(prowlFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.Equal("", ProjectLauncher.VersionOf(Project.RootPath));
    }

    [Fact]
    public void TryOpenProject_MissingFolder_ReportsError()
        => AssertLogsError("missing-project", path => ProjectLauncher.TryOpenProject(path));

    [Fact]
    public void OpenFileSystemPath_MissingPath_ReportsError()
        => AssertLogsError("missing-folder", EditorUtils.OpenFileSystemPath);

    private void AssertLogsError(string missingName, Action<string> action)
    {
        var errors = new List<string>();
        void Capture(LogEvent e) { if (e.Severity == LogSeverity.Error) errors.Add(e.Message); }

        Debug.OnLog += Capture;
        try { action(Path.Combine(Project.RootPath, missingName)); }
        finally { Debug.OnLog -= Capture; }

        Assert.Contains(missingName, Assert.Single(errors), StringComparison.Ordinal);
    }
}
