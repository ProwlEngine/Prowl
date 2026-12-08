// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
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
        Set("ProjectDirectory", target.ProjectRoot);
        Set("SolutionDirectory", target.ProjectRoot);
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

    private static readonly Dictionary<string, Type> s_tasks = new(StringComparer.Ordinal);

    // Each Fody version loads once and stays, as in MSBuild's reused nodes: Fody unloads the weavers itself, and its own
    // context can't hang off one that unloads. It runs from a copy of its folder, keyed by the task file's time and size,
    // so an update in place loads anew and the package's files can still be replaced or removed.
    private static Type TaskType(string path)
    {
        lock (s_tasks)
        {
            var info = new FileInfo(path);
            string key = $"{Path.GetFullPath(path)}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
            if (!s_tasks.TryGetValue(key, out Type? type))
            {
                string copy = Path.Combine(Path.GetTempPath(), "prowl-fody", Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..16]);
                CopyFolder(Path.GetDirectoryName(path)!, copy);
                string task = Path.Combine(copy, Path.GetFileName(path));
                s_tasks[key] = type = new TaskContext(copy).LoadFromAssemblyPath(task).GetType("Fody.WeavingTask", throwOnError: true)!;
            }
            return type;
        }
    }

    private static void CopyFolder(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string dest = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            if (!File.Exists(dest)) File.Copy(file, dest);
        }
    }

    // Fody's task and what it ships load beside the host's own Mono.Cecil; MSBuild's interfaces are shared.
    private sealed class TaskContext(string directory) : AssemblyLoadContext("Fody")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == null || name.Name.StartsWith("Microsoft.Build", StringComparison.Ordinal)) return null;
            string beside = Path.Combine(directory, name.Name + ".dll");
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
