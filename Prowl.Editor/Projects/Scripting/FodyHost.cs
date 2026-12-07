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

using Prowl.Editor.Packages;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Runs Fody's own MSBuild task, from the project's Fody package, without MSBuild: the task gets its inputs set directly and
/// a build engine that only logs. Fody reads FodyWeavers.xml, orders and configures the weavers, and rewrites the assembly.
/// </summary>
internal static class FodyHost
{
    public static void Weave(WeavePlan plan, string assembly, IReadOnlyList<string> references, string work, List<string> errors)
    {
        try
        {
            var task = (ITask)Activator.CreateInstance(TaskType(plan.FodyTask!))!;
            void Set(string name, object? value) => task.GetType().GetProperty(name)!.SetValue(task, value);

            // Fody wants a project file to exist, though it reads nothing from it.
            string projectFile = Path.Combine(work, "Prowl.csproj");
            File.WriteAllText(projectFile, "<Project />");

            task.BuildEngine = new Engine(errors);
            Set("AssemblyFile", assembly);
            Set("IntermediateDirectory", work);
            Set("ProjectFile", projectFile);
            Set("ProjectDirectory", plan.ProjectRoot);
            Set("SolutionDirectory", plan.ProjectRoot);
            Set("References", string.Join(';', references));
            Set("ReferenceCopyLocalFiles", Array.Empty<ITaskItem>());
            Set("RuntimeCopyLocalFiles", Array.Empty<ITaskItem>());
            Set("WeaverFiles", plan.FodyWeavers.Select(w => (ITaskItem)new TaskItem(w)).ToArray());
            Set("DefineConstants", string.Join(';', plan.Defines));
            Set("IntermediateCopyLocalFilesCache", Path.Combine(work, "copylocal.cache"));
            Set("RuntimeCopyLocalFilesCache", Path.Combine(work, "runtimecopylocal.cache"));
            Set("GenerateXsd", false);
            // An assembly definition's own FodyWeavers.xml goes in as the project's configuration, which Fody merges over the project folder's.
            string unitConfig = Path.Combine(plan.UnitFolder, PackageWeavers.FodyConfig);
            if (!Path.GetFullPath(plan.UnitFolder).Equals(Path.GetFullPath(plan.ProjectRoot), StringComparison.Ordinal) && File.Exists(unitConfig))
                Set("WeaverConfiguration", XDocument.Load(unitConfig).Root?.ToString() ?? "");

            if (!task.Execute() && errors.Count == 0) errors.Add("Fody failed without saying why.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            errors.Add($"Fody could not run: {(ex is TargetInvocationException { InnerException: { } inner } ? inner.Message : ex.Message)}");
        }
    }

    private static readonly Dictionary<string, Type> s_tasks = new(StringComparer.Ordinal);

    // Each Fody version loads once and stays, as in MSBuild's reused nodes: Fody unloads the weavers itself, and its own
    // context can't hang off one that unloads.
    private static Type TaskType(string path)
    {
        lock (s_tasks)
        {
            if (!s_tasks.TryGetValue(path, out Type? type))
                s_tasks[path] = type = new TaskContext(Path.GetDirectoryName(path)!).LoadFromAssemblyPath(path).GetType("Fody.WeavingTask", throwOnError: true)!;
            return type;
        }
    }

    // Fody's task and what it ships load beside the editor's own Mono.Cecil; MSBuild's interfaces are shared.
    private sealed class TaskContext(string directory) : AssemblyLoadContext("Fody")
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == null || name.Name.StartsWith("Microsoft.Build", StringComparison.Ordinal)) return null;
            string beside = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(beside) ? LoadFromAssemblyPath(beside) : null;
        }
    }

    private sealed class Engine(List<string> errors) : IBuildEngine
    {
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => "";
        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => false;
        public void LogCustomEvent(CustomBuildEventArgs e) { }
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogWarningEvent(BuildWarningEventArgs e) => Runtime.Debug.LogWarning($"[Fody] {At(e.File, e.LineNumber)}{e.Message}");
        public void LogErrorEvent(BuildErrorEventArgs e) => errors.Add($"{At(e.File, e.LineNumber)}{e.Message}");

        private static string At(string? file, int line) => string.IsNullOrEmpty(file) ? "" : $"{file}({line}): ";
    }
}
