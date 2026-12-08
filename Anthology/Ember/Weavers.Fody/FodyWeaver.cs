// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Prowl.Ember.Weavers.Fody;

/// <summary>
/// Runs the Fody weavers packages ship, through the Fody package's own MSBuild task without MSBuild: the task gets its inputs
/// set directly and a build engine that only reports. Fody reads FodyWeavers.xml, orders and configures the weavers.
/// </summary>
[Weaver(Order = 1000)]
public sealed class FodyWeaver : IWeaver
{
    /// <summary>Where a package keeps its Fody weavers, whatever folder its nupkg had them in.</summary>
    public const string WeaverFolder = ".tools/fody";

    /// <summary>Fody's configuration: in the project folder for every assembly, or beside an assembly definition for that one.</summary>
    public const string ConfigFile = "FodyWeavers.xml";

    /// <summary>Where a NuGet package keeps the folders only MSBuild reads, as the package has them.</summary>
    public const string MsBuildFolder = ".nuget";

    /// <summary>Where the Fody package keeps its task, newest layout first (Fody 6.9, then earlier).</summary>
    public static readonly string[] TaskPaths = ["tasks/netstandard2.0/FodyTasks.dll", "netstandardtask/Fody.dll"];

    /// <summary>The Fody weaver files of the target's packages, one per file name.</summary>
    public static IReadOnlyList<string> Weavers(WeaveTarget target)
    {
        var weavers = new List<string>();
        foreach (string folder in target.PackageFolders)
        {
            string dir = Path.Combine(folder, WeaverFolder);
            if (!Directory.Exists(dir)) continue;
            foreach (string dll in Directory.EnumerateFiles(dir, "*.Fody.dll").Order(StringComparer.Ordinal))
                if (!weavers.Any(w => Path.GetFileName(w).Equals(Path.GetFileName(dll), StringComparison.OrdinalIgnoreCase)))
                    weavers.Add(dll);
        }
        return weavers;
    }

    /// <summary>The Fody task of whichever package ships one, or null without the Fody package.</summary>
    public static string? Task(WeaveTarget target)
        => target.PackageFolders.SelectMany(f => TaskPaths.Select(p => Path.Combine(f, MsBuildFolder, p))).FirstOrDefault(File.Exists);

    public IEnumerable<string> Inputs(WeaveTarget target)
    {
        IReadOnlyList<string> weavers = Weavers(target);
        if (weavers.Count == 0) return [];
        return [.. weavers, Task(target) ?? "no fody task", Path.Combine(target.ProjectRoot, ConfigFile), Path.Combine(target.UnitFolder, ConfigFile)];
    }

    public void Execute(WeaveContext context)
    {
        WeaveTarget target = context.Target;
        IReadOnlyList<string> weavers = Weavers(target);
        if (weavers.Count == 0) return;
        string? taskPath = Task(target);
        if (taskPath == null)
        {
            context.ReportError($"{string.Join(", ", weavers.Select(Path.GetFileNameWithoutExtension))} needs the Fody package. Add nuget:Fody to the project.");
            return;
        }

        var task = (ITask)Activator.CreateInstance(TaskType(taskPath))!;
        void Set(string name, object? value) => task.GetType().GetProperty(name)!.SetValue(task, value);

        // Fody wants a project file to exist, though it reads nothing from it.
        string projectFile = Path.Combine(context.WorkFolder, "Prowl.csproj");
        File.WriteAllText(projectFile, "<Project />");

        var engine = new Engine(context);
        task.BuildEngine = engine;
        Set("AssemblyFile", context.AssemblyPath);
        Set("IntermediateDirectory", context.WorkFolder);
        Set("ProjectFile", projectFile);
        // Fody writes a FodyWeavers.xml where there is none, so it reads a copy of the project's in the work folder.
        string projectConfig = Path.Combine(target.ProjectRoot, ConfigFile);
        if (File.Exists(projectConfig)) File.Copy(projectConfig, Path.Combine(context.WorkFolder, ConfigFile), overwrite: true);
        Set("ProjectDirectory", context.WorkFolder);
        Set("SolutionDirectory", context.WorkFolder);
        Set("References", string.Join(';', target.References.Distinct(StringComparer.OrdinalIgnoreCase)));
        Set("ReferenceCopyLocalFiles", Array.Empty<ITaskItem>());
        Set("RuntimeCopyLocalFiles", Array.Empty<ITaskItem>());
        Set("WeaverFiles", weavers.Select(w => (ITaskItem)new TaskItem(w)).ToArray());
        Set("DefineConstants", string.Join(';', target.Defines));
        Set("IntermediateCopyLocalFilesCache", Path.Combine(context.WorkFolder, "copylocal.cache"));
        Set("RuntimeCopyLocalFilesCache", Path.Combine(context.WorkFolder, "runtimecopylocal.cache"));
        Set("GenerateXsd", false);
        // An assembly definition's own FodyWeavers.xml goes in as the project's configuration, which Fody merges over the project folder's.
        string unitConfig = Path.Combine(target.UnitFolder, ConfigFile);
        if (!Path.GetFullPath(target.UnitFolder).Equals(Path.GetFullPath(target.ProjectRoot), StringComparison.Ordinal) && File.Exists(unitConfig))
            Set("WeaverConfiguration", XDocument.Load(unitConfig).Root?.ToString() ?? "");

        if (!task.Execute() && !engine.ReportedError) context.ReportError("Fody failed without saying why.");
    }

    private static readonly Dictionary<string, (Type Type, string Shadow)> s_tasks = new(StringComparer.Ordinal);

    // Each Fody version loads once and stays, as in MSBuild's reused nodes: Fody unloads the weavers itself, and its own
    // context can't hang off one that unloads. It runs from a copy of its folder, keyed by the task file's time and size,
    // so an update in place loads anew and the package's files can still be replaced or removed. A copy that lost files is
    // restored where it is, and one gone whole is loaded again from a fresh one.
    private static Type TaskType(string path)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string key = FolderKey(folder);
        lock (s_tasks)
        {
            if (s_tasks.TryGetValue(key, out (Type Type, string Shadow) loaded) && Restore(folder, loaded.Shadow) && KeepAlive(loaded.Shadow))
                return loaded.Type;
            string root = ShadowRoot();
            if (s_tasks.Count == 0) Prune(root, [Path.Combine(root, key)]);
            string shadow = ShadowCopy(folder, key, root);
            Type type = new TaskContext(shadow, folder).LoadFromAssemblyPath(Path.Combine(shadow, Path.GetFileName(path)))
                .GetType("Fody.WeavingTask", throwOnError: true)!;
            s_tasks[key] = (type, shadow);
            return type;
        }
    }

    // Marks a copy as used now, so no prune takes it while it is loaded. False when it is no longer whole.
    internal static bool KeepAlive(string shadow)
    {
        if (!Directory.Exists(shadow) || !IsComplete(shadow)) return false;
        try { Directory.SetLastWriteTimeUtc(shadow, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;
    }

    // The task folder by path and each file's size and time, so a Fody updated in place is a new version.
    private static string FolderKey(string folder)
    {
        var text = new StringBuilder(folder);
        foreach (string file in Directory.EnumerateFiles(folder).Order(StringComparer.Ordinal))
        {
            var info = new FileInfo(file);
            text.Append('|').Append(info.Name).Append(':').Append(info.Length).Append(':').Append(info.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..32];
    }

    // Under the user's own folder, so no other account can place files where the task loads from.
    internal static string ShadowRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (string.IsNullOrEmpty(local))
            throw new InvalidOperationException("This user has no local application data folder to copy Fody's task into.");
        return Path.Combine(local, "Prowl", "Fody");
    }

    // Fody's task finds its siblings by its own location, so it loads from a copy rather than a stream, leaving the package's files free.
    internal static string ShadowCopy(string folder, string key, string root)
    {
        string shadow = Path.Combine(root, key);
        if (KeepAlive(shadow)) return shadow;
        return Place(CopyBeside(folder, shadow), shadow);
    }

    // A copy written beside the shadow under a name of its own, so nothing loads it half written.
    internal static string CopyBeside(string folder, string shadow)
    {
        string partial = shadow + "." + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(partial);
        var copied = new StringBuilder();
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(folder, file);
            string dest = Path.Combine(partial, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
            copied.Append(relative).Append('\t').Append(new FileInfo(dest).Length).Append('\n');
        }
        File.WriteAllText(Path.Combine(partial, CopiedList), copied.ToString());
        return partial;
    }

    // Moves the copy into the shadow's place. A complete shadow placed first wins, and a broken one still in use is left
    // whole, with the copy used privately until a later prune.
    internal static string Place(string partial, string shadow)
    {
        if (Directory.Exists(shadow))
        {
            if (IsComplete(shadow)) return Discard(partial, shadow);
            if (!MoveAway(shadow)) return partial;
        }
        try { Directory.Move(partial, shadow); }
        catch (IOException) when (Directory.Exists(shadow)) { return IsComplete(shadow) ? Discard(partial, shadow) : partial; }
        return shadow;
    }

    private static string Discard(string partial, string shadow)
    {
        TryDelete(partial);
        return shadow;
    }

    // Renamed before deleting, so a folder another process has open fails whole rather than losing some of its files.
    private static bool MoveAway(string folder)
    {
        string away = folder + "." + Guid.NewGuid().ToString("N");
        try { Directory.Move(folder, away); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        TryDelete(away);
        return true;
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static readonly TimeSpan s_unusedFor = TimeSpan.FromDays(1);

    // Deletes copies not used for a day, other than those in use here. Ones another process has open stay.
    internal static void Prune(string root, IEnumerable<string> inUse)
    {
        if (!Directory.Exists(root)) return;
        var keep = new HashSet<string>(inUse.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string folder in Directory.GetDirectories(root))
                if (!keep.Contains(Path.GetFullPath(folder)) && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(folder) > s_unusedFor)
                    MoveAway(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // Copies back from the task folder each file the copy listed that is gone or cut short. True when the copy is whole.
    internal static bool Restore(string folder, string copy)
    {
        string list = Path.Combine(copy, CopiedList);
        try
        {
            if (!File.Exists(list)) return false;
            foreach (string line in File.ReadAllLines(list))
            {
                int tab = line.LastIndexOf('\t');
                if (tab < 0 || !long.TryParse(line.AsSpan(tab + 1), out long length)) return false;
                string relative = line[..tab];
                var target = new FileInfo(Path.Combine(copy, relative));
                if (target.Exists && target.Length == length) continue;
                Directory.CreateDirectory(target.DirectoryName!);
                File.Copy(Path.Combine(folder, relative), target.FullName, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return IsComplete(copy);
    }

    private const string CopiedList = ".copied";

    // Every file the copy listed once it was written is still there at the same size.
    private static bool IsComplete(string shadow)
    {
        string list = Path.Combine(shadow, CopiedList);
        if (!File.Exists(list)) return false;
        foreach (string line in File.ReadAllLines(list))
        {
            int tab = line.LastIndexOf('\t');
            if (tab < 0 || !long.TryParse(line.AsSpan(tab + 1), out long length)) return false;
            var info = new FileInfo(Path.Combine(shadow, line[..tab]));
            if (!info.Exists || info.Length != length) return false;
        }
        return true;
    }

    // Fody's task and what it ships load beside the host's own Mono.Cecil; MSBuild's interfaces are shared. A file the copy
    // lost is copied again from the task folder, and never taken from the host instead.
    internal sealed class TaskContext(string directory, string source) : AssemblyLoadContext("Fody")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == null || name.Name.StartsWith("Microsoft.Build", StringComparison.Ordinal)) return null;
            string beside = Path.Combine(directory, name.Name + ".dll");
            if (!File.Exists(beside) && File.Exists(Path.Combine(source, name.Name + ".dll")) && !Restore(source, directory) && !File.Exists(beside))
                throw new FileNotFoundException($"Fody's copy in {directory} lost {name.Name}.dll and it could not be copied again. Compile again.", beside);
            return File.Exists(beside) ? LoadFromAssemblyPath(beside) : null;
        }
    }

    private sealed class Engine(WeaveContext context) : IBuildEngine
    {
        public bool ReportedError { get; private set; }
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => "";
        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => false;
        public void LogCustomEvent(CustomBuildEventArgs e) { }
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogWarningEvent(BuildWarningEventArgs e) => Log(false, e.Message, e.File, e.LineNumber, e.ColumnNumber);

        public void LogErrorEvent(BuildErrorEventArgs e)
        {
            ReportedError = true;
            Log(true, e.Message, e.File, e.LineNumber, e.ColumnNumber);
        }

        private void Log(bool error, string? message, string? file, int line, int column)
            => context.Report(new WeaveDiagnostic(error, "Fody: " + message, string.IsNullOrEmpty(file) ? null : file, line, column));
    }
}
