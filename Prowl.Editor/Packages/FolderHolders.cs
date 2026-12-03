// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace Prowl.Editor.Packages;

/// <summary>
/// Says what keeps Windows from moving a folder: the programs that have a file in it open, found by the Restart
/// Manager, and File Explorer windows showing it or a folder in it. A terminal whose current folder is inside, or a
/// program holding a folder rather than a file, can't be seen, so the message falls back to naming the usual ones.
/// Best effort throughout: anything it can't find out it leaves out rather than fail.
/// </summary>
internal static class FolderHolders
{
    // Bounds on the looking, which runs only after a move failed: a package with more files is looked at in part.
    private const int MaxFilesAsked = 2000;
    private const int MaxFilesNamed = 300;
    private static readonly TimeSpan ExplorerWait = TimeSpan.FromSeconds(2);

    /// <summary>A sentence for the user on why <paramref name="folder"/> couldn't be moved, and what to close.</summary>
    public static string Explain(string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string label = Label(folder);
        List<string> holders = [];
        int count = 0;
        if (OperatingSystem.IsWindows())
        {
            try
            {
                List<string> programs = [.. Programs(folder)];
                holders.AddRange(programs);
                count += programs.Count;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
            try
            {
                (List<string> windows, int shown) = ExplorerWindows(folder);
                holders.AddRange(windows);
                count += shown;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        if (holders.Count == 0)
        {
            return $"Couldn't move '{label}': Windows refused, which usually means something has it, or a file or folder "
                + "inside it, open. Most often that's a File Explorer window, a terminal whose current folder is inside it, "
                + "or a code editor. Close it and try again.";
        }
        return $"Couldn't move '{label}': {Join(holders)}. Close {(count == 1 ? "it" : "them")} and try again.";
    }

    /// <summary>The folder as the user knows it: from Assets or Library on, where it is under one, else in full.</summary>
    internal static string Label(string folder)
    {
        for (DirectoryInfo? dir = new DirectoryInfo(folder); dir != null; dir = dir.Parent)
        {
            if ((dir.Name.Equals("Assets", StringComparison.OrdinalIgnoreCase) || dir.Name.Equals("Library", StringComparison.OrdinalIgnoreCase))
                && dir.Parent != null)
                return Path.GetRelativePath(dir.Parent.FullName, folder).Replace('\\', '/');
        }
        return folder;
    }

    private static string Join(List<string> parts) => parts.Count switch
    {
        1 => parts[0],
        2 => $"{parts[0]} and {parts[1]}",
        _ => $"{string.Join(", ", parts.Take(parts.Count - 1))} and {parts[^1]}",
    };

    // ================================================================
    //  Programs with a file open (the Restart Manager)
    // ================================================================

    /// <summary>
    /// The files of <paramref name="folder"/> asked about, at most <paramref name="max"/>: the visible ones first, which
    /// an IDE or a viewer has open, as a clone's .git alone can hold more files than are asked about and crowd them
    /// out. Hidden ones, as a .git's index.lock, fill what room is left.
    /// </summary>
    internal static string[] FilesAsked(string folder, int max = MaxFilesAsked)
        => [.. Projects.Project.EnumerateVisible(folder)
            .Concat(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(file => Projects.Project.IsHidden(Path.GetRelativePath(folder, file))))
            .Take(max)];

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> Programs(string folder)
    {
        string[] files = FilesAsked(folder);
        if (files.Length == 0) return [];
        List<Holder> all = Holding(files);
        if (all.Count == 0) return [];

        // Which file each program has open, asked one by one: only for a package small enough to ask quickly.
        var firstFile = new Dictionary<int, string>();
        if (files.Length <= MaxFilesNamed)
        {
            foreach (string file in files)
            {
                foreach (Holder holder in Holding([file]))
                    firstFile.TryAdd(holder.Id, Path.GetRelativePath(folder, file).Replace('\\', '/'));
                if (firstFile.Count == all.Count) break;
            }
        }

        return all.DistinctBy(h => h.Id).Select(h => firstFile.TryGetValue(h.Id, out string? file)
            ? $"{NameOf(h)} has {file} open"
            : $"{NameOf(h)} has a file in it open");
    }

    private readonly record struct Holder(int Id, string AppName);

    private static string NameOf(Holder holder)
    {
        if (holder.Id == Environment.ProcessId) return "this editor";
        if (holder.AppName.Length > 0) return holder.AppName;
        try
        {
            using Process process = Process.GetProcessById(holder.Id);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return $"a program (process {holder.Id})"; }
    }

    [SupportedOSPlatform("windows")]
    private static List<Holder> Holding(string[] files)
    {
        var result = new List<Holder>();
        if (RmStartSession(out uint session, 0, Guid.NewGuid().ToString("N")) != 0) return result;
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, IntPtr.Zero, 0, null) != 0) return result;
            uint count = 0, reasons = 0;
            RM_PROCESS_INFO[]? info = null;
            // Asked again if more programs turned up between the count and the list.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int rc = RmGetList(session, out uint needed, ref count, info, ref reasons);
                if (rc == 0) break;
                if (rc != ErrorMoreData) return result;
                info = new RM_PROCESS_INFO[needed];
                count = needed;
            }
            if (info == null) return result;
            for (int i = 0; i < Math.Min(count, (uint)info.Length); i++)
                result.Add(new Holder(info[i].Process.dwProcessId, info[i].strAppName?.Trim() ?? ""));
        }
        finally { RmEndSession(session); }
        return result;
    }

    private const int ErrorMoreData = 234;

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications,
        IntPtr rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, ref uint lpdwRebootReasons);

    // ================================================================
    //  File Explorer windows
    // ================================================================

    // The shell's window list, asked on a thread of its own (the shell wants a single threaded apartment) and given
    // up on after a moment, so an Explorer that doesn't answer can't hold up the failed operation.
    [SupportedOSPlatform("windows")]
    private static (List<string> Phrases, int Windows) ExplorerWindows(string folder)
    {
        var shown = new List<string>();
        var thread = new Thread(() =>
        {
            try
            {
                foreach (string path in ExplorerPaths())
                {
                    string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    if (full.Equals(folder, StringComparison.OrdinalIgnoreCase)
                        || full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        lock (shown) shown.Add(Path.GetRelativePath(folder, full).Replace('\\', '/'));
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }) { IsBackground = true, Name = "Explorer windows" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(ExplorerWait);

        string[] found;
        lock (shown) found = [.. shown.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];
        List<string> inside = [.. found.Where(p => p != ".")];
        bool itself = found.Contains(".");
        var phrases = new List<string>();
        if (inside.Count == 1) phrases.Add($"a File Explorer window is showing its {inside[0]} folder");
        else if (inside.Count > 1) phrases.Add($"File Explorer windows are showing its {Join(inside)} folders");
        // The folder's own window comes last: one inside it is the likelier cause.
        if (itself) phrases.Add(inside.Count > 0 ? "another is showing it" : "a File Explorer window is showing it");
        return (phrases, found.Length);
    }

    // The folders File Explorer windows show, through Shell.Application's late bound window list.
    [SupportedOSPlatform("windows")]
    private static List<string> ExplorerPaths()
    {
        var paths = new List<string>();
        if (Type.GetTypeFromProgID("Shell.Application") is not { } shellType || Activator.CreateInstance(shellType) is not { } shell)
            return paths;
        try
        {
            object? windows = Invoke(shell, "Windows", BindingFlags.InvokeMethod);
            if (windows == null) return paths;
            try
            {
                int count = Convert.ToInt32(Invoke(windows, "Count", BindingFlags.GetProperty));
                for (int i = 0; i < count; i++)
                {
                    object? window = null;
                    try
                    {
                        window = Invoke(windows, "Item", BindingFlags.InvokeMethod, i);
                        if (window != null && Invoke(window, "LocationURL", BindingFlags.GetProperty) is string { Length: > 0 } url
                            && Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.IsFile)
                            paths.Add(uri.LocalPath);
                    }
                    catch (Exception ex) when (ex is COMException or TargetInvocationException) { } // a window closing meanwhile
                    finally { if (window != null && Marshal.IsComObject(window)) Marshal.ReleaseComObject(window); }
                }
            }
            finally { if (Marshal.IsComObject(windows)) Marshal.ReleaseComObject(windows); }
        }
        finally { if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell); }
        return paths;

        static object? Invoke(object target, string name, BindingFlags kind, params object[] args)
            => target.GetType().InvokeMember(name, kind, null, target, args);
    }
}
