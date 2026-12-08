// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;

using Prowl.Editor.Packages;

namespace Prowl.Editor.Projects.Scripting;

/// <summary>
/// Runs the MSBuild targets packages ship around an assembly the editor already compiled. A stub project imports their props
/// and targets, stands in for the compile, and is built by the user's .NET SDK, which this needs.
/// </summary>
internal static class MsBuildBridge
{
    /// <summary>The dotnet host to run. For tests.</summary>
    internal static string Dotnet { get; set; } = "dotnet";

    private static readonly Dictionary<string, bool> s_hasSdk = new(StringComparer.Ordinal);

    public static void Run(WeavePlan plan, string assembly, IReadOnlyList<string> references, string work, List<string> errors)
    {
        string packages = string.Join(", ", plan.MsBuildPackages);
        if (!HasSdk())
        {
            errors.Add($"{packages} {(plan.MsBuildPackages.Count == 1 ? "has" : "have")} MSBuild targets, which need the .NET SDK. "
                + "Install it from https://dotnet.microsoft.com/download, then restart the editor.");
            return;
        }

        string project = Path.Combine(work, "Prowl.Weave.proj");
        File.WriteAllText(project, Stub(plan, assembly, references, work));
        (int code, string stdout, string stderr) = ScriptCompiler.RunCommand(Dotnet, ["msbuild", project, "-nologo", "-noAutoResponse", "-v:minimal", "-t:Build"], work);
        if (code == 0) return;
        string output = string.Join('\n', (stdout + "\n" + stderr).Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)));
        errors.Add($"The MSBuild targets of {packages} failed: {(output.Length > 0 ? output : (stdout + stderr).Trim())}");
    }

    private static bool HasSdk()
    {
        lock (s_hasSdk)
        {
            if (!s_hasSdk.TryGetValue(Dotnet, out bool has))
            {
                (int code, string stdout, _) = ScriptCompiler.RunCommand(Dotnet, ["--list-sdks"], Path.GetTempPath());
                s_hasSdk[Dotnet] = has = code == 0 && stdout.Trim().Length > 0;
            }
            return has;
        }
    }

    // The properties and items an SDK project would have after its compile, then the targets that hang off it.
    private static string Stub(WeavePlan plan, string assembly, IReadOnlyList<string> references, string work)
    {
        static string X(string text) => SecurityElement.Escape(text);
        string root = X(Path.TrimEndingDirectorySeparator(plan.ProjectRoot) + Path.DirectorySeparatorChar);
        string dir = X(work + Path.DirectorySeparatorChar);
        string name = X(Path.GetFileNameWithoutExtension(assembly));

        var stub = new StringBuilder("<Project>\n  <PropertyGroup>\n");
        stub.Append($"    <AssemblyName>{name}</AssemblyName><TargetName>{name}</TargetName><TargetExt>.dll</TargetExt><TargetFileName>{name}.dll</TargetFileName>\n");
        stub.Append($"    <TargetFramework>{NuGetFrameworks.ScriptFramework}</TargetFramework><TargetFrameworkIdentifier>.NETCoreApp</TargetFrameworkIdentifier>\n");
        stub.Append("    <Configuration>Debug</Configuration><Platform>AnyCPU</Platform><Language>C#</Language>\n");
        stub.Append($"    <ProjectDir>{root}</ProjectDir><SolutionDir>{root}</SolutionDir>\n");
        stub.Append($"    <IntermediateOutputPath>{dir}obj{Path.DirectorySeparatorChar}</IntermediateOutputPath><OutputPath>{dir}</OutputPath><OutDir>{dir}</OutDir>\n");
        stub.Append($"    <TargetDir>{dir}</TargetDir><TargetPath>{X(assembly)}</TargetPath><DefineConstants>{X(string.Join(';', plan.Defines))}</DefineConstants>\n");
        stub.Append("  </PropertyGroup>\n  <ItemGroup>\n");
        stub.Append($"    <IntermediateAssembly Include=\"{X(assembly)}\" />\n");
        foreach (string reference in references) stub.Append($"    <ReferencePath Include=\"{X(reference)}\" />\n");
        stub.Append("  </ItemGroup>\n");
        foreach (string props in plan.MsBuildImports.Where(f => !f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append($"  <Import Project=\"{X(props)}\" />\n");
        stub.Append("""
              <Target Name="BeforeBuild" />
              <Target Name="BeforeCompile" />
              <Target Name="CoreCompile" DependsOnTargets="BeforeCompile" />
              <Target Name="AfterCompile" DependsOnTargets="CoreCompile" />
              <Target Name="AfterBuild" />
              <Target Name="Build" DependsOnTargets="BeforeBuild;AfterCompile;AfterBuild" />

            """);
        foreach (string targets in plan.MsBuildImports.Where(f => f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append($"  <Import Project=\"{X(targets)}\" />\n");
        return stub.Append("</Project>\n").ToString();
    }
}
