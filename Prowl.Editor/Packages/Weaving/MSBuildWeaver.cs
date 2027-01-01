// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

using Prowl.Editor.Projects.Scripting;
using Prowl.Ember.Weavers;

namespace Prowl.Editor.Packages.Weaving;

/// <summary>Runs package MSBuild targets that hook after the compile, through a stub project built by the user's .NET SDK.
/// Packages whose build files hook nothing after the compile are left alone.</summary>
[Weaver(Order = 2000)]
public sealed class MSBuildWeaver(string dotnet) : IWeaver
{
    public MSBuildWeaver() : this("dotnet") { }

    private static readonly Dictionary<string, bool> s_hasSdk = new(StringComparer.Ordinal);

    private static string Framework(WeaveTarget target) => target.Properties.GetValueOrDefault("TargetFramework") ?? $"net{Environment.Version.Major}.0";

    public IEnumerable<string> Inputs(WeaveTarget target) => PackageBuildFiles.All(target.PackageFolders, Framework(target));

    public void Execute(WeaveContext context)
    {
        IReadOnlyList<string> imports = PackageBuildFiles.All(context.Target.PackageFolders, Framework(context.Target));
        var packages = new List<string>();
        foreach (string file in imports)
        {
            string package = Path.GetFileNameWithoutExtension(file);
            try
            {
                if (!s_claimed.Contains(package) && ActsAfterCompile(XDocument.Load(file)) && !packages.Contains(package, StringComparer.OrdinalIgnoreCase))
                    packages.Add(package);
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                context.ReportError($"{package}/{Path.GetFileName(file)} could not be read: {ex.Message}");
            }
        }
        if (packages.Count == 0 || context.HasErrors) return;

        string names = string.Join(", ", packages);
        if (!HasSdk())
        {
            context.ReportError($"{names} {(packages.Count == 1 ? "has" : "have")} MSBuild targets, which need the .NET SDK. "
                + "Install it from https://dotnet.microsoft.com/download, then restart the editor.");
            return;
        }

        string project = Path.Combine(context.WorkFolder, "Prowl.Weave.proj");
        // A claimed package's files are left out too: its own weaver runs it, and its targets would run again here.
        File.WriteAllText(project, Stub(context, [.. imports.Where(f => !s_claimed.Contains(Path.GetFileNameWithoutExtension(f)))]));
        (int code, string output) = Run(["msbuild", project, "-nologo", "-noAutoResponse", "-v:minimal", "-t:Build"], context.WorkFolder);
        if (code == 0) return;
        string errors = string.Join('\n', output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)));
        context.ReportError($"The MSBuild targets of {names} failed: {(errors.Length > 0 ? errors : output.Trim())}");
    }

    // Packages another weaver runs without MSBuild.
    private static readonly HashSet<string> s_claimed = new(StringComparer.OrdinalIgnoreCase) { "Fody" };

    // Targets the stub runs once the assembly exists, and the properties that queue targets onto them.
    private static readonly HashSet<string> s_afterHooks = new(StringComparer.OrdinalIgnoreCase)
    {
        "CoreCompile", "Compile", "AfterCompile", "CopyFilesToOutputDirectory", "PrepareForRun", "CoreBuild", "AfterBuild", "Build",
    };

    private static readonly HashSet<string> s_beforeHooks = new(StringComparer.OrdinalIgnoreCase)
    {
        "AfterCompile", "CopyFilesToOutputDirectory", "PrepareForRun", "AfterBuild",
    };

    private static readonly HashSet<string> s_hookLists = new(StringComparer.OrdinalIgnoreCase)
    {
        "TargetsTriggeredByCompilation", "CompileDependsOn", "PrepareForRunDependsOn", "CoreBuildDependsOn", "BuildDependsOn",
    };

    /// <summary>Whether a build file runs a target on the compiled assembly, rather than only restore or analyzer bookkeeping.</summary>
    public static bool ActsAfterCompile(XDocument file)
    {
        var targets = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
        foreach (XElement target in file.Descendants().Where(e => e.Name.LocalName == "Target"))
            targets[(string?)target.Attribute("Name") ?? ""] = target;

        foreach (XElement element in file.Descendants())
        {
            if (element.Name.LocalName == "Target")
            {
                bool hooked = s_beforeHooks.Contains((string?)element.Attribute("Name") ?? "")
                    || Hooks((string?)element.Attribute("AfterTargets"), s_afterHooks) || Hooks((string?)element.Attribute("BeforeTargets"), s_beforeHooks);
                if (hooked && !OnlyMovesFiles(element, targets, new HashSet<string>(StringComparer.OrdinalIgnoreCase))) return true;
            }
            else if (element.Parent?.Name.LocalName == "PropertyGroup" && s_hookLists.Contains(element.Name.LocalName)) return true;
        }
        return false;
    }

    private static readonly HashSet<string> s_inertTasks = new(StringComparer.Ordinal)
    {
        "ItemGroup", "PropertyGroup", "Message", "Copy", "MakeDir", "Delete", "RemoveDir",
    };

    // Copying and logging can't change the compiled assembly, as a package copying its native libraries after a build does.
    private static bool OnlyMovesFiles(XElement target, Dictionary<string, XElement> targets, HashSet<string> seen)
    {
        if (!string.IsNullOrWhiteSpace((string?)target.Attribute("DependsOnTargets"))) return false;
        foreach (XElement task in target.Elements())
        {
            if (task.Name.LocalName != "CallTarget")
            {
                if (!s_inertTasks.Contains(task.Name.LocalName)) return false;
                continue;
            }
            foreach (string called in ((string?)task.Attribute("Targets") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!targets.TryGetValue(called, out XElement? next)) return false;
                if (seen.Add(called) && !OnlyMovesFiles(next, targets, seen)) return false;
            }
        }
        return true;
    }

    // A hook named through a property can't be read without MSBuild, so it counts.
    private static bool Hooks(string? targets, HashSet<string> hooks)
        => targets != null && targets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(t => t.Contains("$(", StringComparison.Ordinal) || hooks.Contains(t));

    private bool HasSdk()
    {
        lock (s_hasSdk)
        {
            if (!s_hasSdk.TryGetValue(dotnet, out bool has))
            {
                (int code, string output) = Run(["--list-sdks"], Path.GetTempPath());
                s_hasSdk[dotnet] = has = code == 0 && output.Trim().Length > 0;
            }
            return has;
        }
    }

    // The properties and items an SDK project would have after its compile, then the targets that hang off it. The stub
    // is in the work folder, its ProjectDir, so what a target writes beside "the project" stays out of the real one.
    private static string Stub(WeaveContext context, IReadOnlyList<string> imports)
    {
        WeaveTarget target = context.Target;
        string assembly = context.AssemblyPath;
        string root = X(Path.TrimEndingDirectorySeparator(target.ProjectRoot) + Path.DirectorySeparatorChar);
        string dir = X(context.WorkFolder + Path.DirectorySeparatorChar);
        string name = X(target.AssemblyName);
        char sep = Path.DirectorySeparatorChar;

        var stub = new StringBuilder("<Project>\n  <PropertyGroup>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <AssemblyName>{name}</AssemblyName><TargetName>{name}</TargetName><TargetExt>.dll</TargetExt><TargetFileName>{name}.dll</TargetFileName>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <TargetFramework>{X(Framework(target))}</TargetFramework><TargetFrameworkIdentifier>.NETCoreApp</TargetFrameworkIdentifier>\n");
        stub.Append("    <Configuration>Debug</Configuration><Platform>AnyCPU</Platform><Language>C#</Language>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <ProjectDir>{dir}</ProjectDir><SolutionDir>{root}</SolutionDir>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <BaseIntermediateOutputPath>obj{sep}</BaseIntermediateOutputPath><IntermediateOutputPath>obj{sep}</IntermediateOutputPath><OutputPath>{dir}</OutputPath><OutDir>{dir}</OutDir>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <TargetDir>{dir}</TargetDir><TargetPath>{X(assembly)}</TargetPath><DefineConstants>{string.Join(';', target.Defines.Select(X))}</DefineConstants>\n");
        stub.Append("    <CompileDependsOn>BeforeCompile;CoreCompile;AfterCompile</CompileDependsOn><PrepareForRunDependsOn>CopyFilesToOutputDirectory</PrepareForRunDependsOn>\n");
        stub.Append("    <CoreBuildDependsOn>Compile;PrepareForRun</CoreBuildDependsOn><BuildDependsOn>BeforeBuild;CoreBuild;AfterBuild</BuildDependsOn>\n");
        stub.Append("  </PropertyGroup>\n  <ItemGroup>\n");
        stub.Append(CultureInfo.InvariantCulture, $"    <IntermediateAssembly Include=\"{X(assembly)}\" />\n");
        foreach (string reference in target.References.Distinct(StringComparer.OrdinalIgnoreCase)) stub.Append(CultureInfo.InvariantCulture, $"    <ReferencePath Include=\"{X(reference)}\" />\n");
        stub.Append("  </ItemGroup>\n");
        foreach (string props in imports.Where(f => !f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append(CultureInfo.InvariantCulture, $"  <Import Project=\"{X(props)}\" />\n");
        stub.Append("""
              <Target Name="BeforeBuild" />
              <Target Name="BeforeCompile" />
              <Target Name="CoreCompile">
                <CallTarget Targets="$(TargetsTriggeredByCompilation)" Condition="'$(TargetsTriggeredByCompilation)' != ''" />
              </Target>
              <Target Name="AfterCompile" />
              <Target Name="Compile" DependsOnTargets="$(CompileDependsOn)" />
              <Target Name="CopyFilesToOutputDirectory" />
              <Target Name="PrepareForRun" DependsOnTargets="$(PrepareForRunDependsOn)" />
              <Target Name="CoreBuild" DependsOnTargets="$(CoreBuildDependsOn)" />
              <Target Name="AfterBuild" />
              <Target Name="Build" DependsOnTargets="$(BuildDependsOn)" />

            """);
        foreach (string targets in imports.Where(f => f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append(CultureInfo.InvariantCulture, $"  <Import Project=\"{X(targets)}\" />\n");
        return stub.Append("</Project>\n").ToString();
    }

    /// <summary>Text as an MSBuild value inside XML: MSBuild's special characters escaped first, then XML's.</summary>
    internal static string X(string text)
    {
        var escaped = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c is '%' or ';' or '$' or '@' or '\'' or '*' or '?') escaped.Append('%').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else escaped.Append(c);
        }
        return SecurityElement.Escape(escaped.ToString());
    }

    private (int Code, string Output) Run(IReadOnlyList<string> args, string workingDir)
    {
        (int code, string stdout, string stderr) = ScriptCompiler.RunCommand(dotnet, args, workingDir);
        return (code, stdout + "\n" + stderr);
    }
}
