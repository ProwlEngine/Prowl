// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace Prowl.Ember.Weavers.MSBuild;

/// <summary>
/// Runs the MSBuild targets packages ship around an assembly that is already compiled. A stub project imports their props and
/// targets, stands in for the compile, and is built by the user's .NET SDK, which this needs. Packages whose build files
/// only set properties are left alone.
/// </summary>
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
                if (XDocument.Load(file).Descendants().Any(e => e.Name.LocalName is "Target" or "UsingTask") && !packages.Contains(package, StringComparer.OrdinalIgnoreCase))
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
        File.WriteAllText(project, Stub(context, imports));
        (int code, string output) = Run(["msbuild", project, "-nologo", "-noAutoResponse", "-v:minimal", "-t:Build"], context.WorkFolder);
        if (code == 0) return;
        string errors = string.Join('\n', output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)));
        context.ReportError($"The MSBuild targets of {names} failed: {(errors.Length > 0 ? errors : output.Trim())}");
    }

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

    // The properties and items an SDK project would have after its compile, then the targets that hang off it.
    private static string Stub(WeaveContext context, IReadOnlyList<string> imports)
    {
        static string X(string text) => SecurityElement.Escape(text);
        WeaveTarget target = context.Target;
        string assembly = context.AssemblyPath;
        string root = X(Path.TrimEndingDirectorySeparator(target.ProjectRoot) + Path.DirectorySeparatorChar);
        string dir = X(context.WorkFolder + Path.DirectorySeparatorChar);
        string name = X(target.AssemblyName);

        var stub = new StringBuilder("<Project>\n  <PropertyGroup>\n");
        stub.Append($"    <AssemblyName>{name}</AssemblyName><TargetName>{name}</TargetName><TargetExt>.dll</TargetExt><TargetFileName>{name}.dll</TargetFileName>\n");
        stub.Append($"    <TargetFramework>{X(Framework(target))}</TargetFramework><TargetFrameworkIdentifier>.NETCoreApp</TargetFrameworkIdentifier>\n");
        stub.Append("    <Configuration>Debug</Configuration><Platform>AnyCPU</Platform><Language>C#</Language>\n");
        stub.Append($"    <ProjectDir>{root}</ProjectDir><SolutionDir>{root}</SolutionDir>\n");
        stub.Append($"    <IntermediateOutputPath>{dir}obj{Path.DirectorySeparatorChar}</IntermediateOutputPath><OutputPath>{dir}</OutputPath><OutDir>{dir}</OutDir>\n");
        stub.Append($"    <TargetDir>{dir}</TargetDir><TargetPath>{X(assembly)}</TargetPath><DefineConstants>{X(string.Join(';', target.Defines))}</DefineConstants>\n");
        stub.Append("  </PropertyGroup>\n  <ItemGroup>\n");
        stub.Append($"    <IntermediateAssembly Include=\"{X(assembly)}\" />\n");
        foreach (string reference in target.References.Distinct(StringComparer.OrdinalIgnoreCase)) stub.Append($"    <ReferencePath Include=\"{X(reference)}\" />\n");
        stub.Append("  </ItemGroup>\n");
        foreach (string props in imports.Where(f => !f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append($"  <Import Project=\"{X(props)}\" />\n");
        stub.Append("""
              <Target Name="BeforeBuild" />
              <Target Name="BeforeCompile" />
              <Target Name="CoreCompile" DependsOnTargets="BeforeCompile" />
              <Target Name="AfterCompile" DependsOnTargets="CoreCompile" />
              <Target Name="AfterBuild" />
              <Target Name="Build" DependsOnTargets="BeforeBuild;AfterCompile;AfterBuild" />

            """);
        foreach (string targets in imports.Where(f => f.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)))
            stub.Append($"  <Import Project=\"{X(targets)}\" />\n");
        return stub.Append("</Project>\n").ToString();
    }

    private (int Code, string Output) Run(IReadOnlyList<string> args, string workingDir)
    {
        var psi = new ProcessStartInfo(dotnet, args)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDir,
        };
        // A tool a target runs, built for an older runtime, should still start on the one installed.
        psi.Environment.TryAdd("DOTNET_ROLL_FORWARD", "Major");
        try
        {
            using Process? process = Process.Start(psi);
            if (process == null) return (-1, $"{dotnet} did not start.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(120)))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                return (-1, $"{dotnet} {args[0]} timed out after 120 seconds.");
            }
            Task.WaitAll([stdout, stderr], TimeSpan.FromSeconds(30));
            return (process.ExitCode, (stdout.IsCompletedSuccessfully ? stdout.Result : "") + "\n" + (stderr.IsCompletedSuccessfully ? stderr.Result : ""));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }
}
