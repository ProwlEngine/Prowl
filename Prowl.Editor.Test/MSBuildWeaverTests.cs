using System.IO;
using System.Linq;

using Prowl.Ember.Weavers;
using Prowl.Editor.Packages;
using Prowl.Editor.Packages.Weaving;
using Prowl.Ember.Tests.Weavers;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Package MSBuild targets run around the compiled assembly through the .NET SDK, which only they need.</summary>
public class MSBuildWeaverTests : WeaverTestBase
{
    private void Write(string file, string content)
    {
        string build = Path.Combine(Package("com.acme.tool"), PackageBuildFiles.Folder, "build");
        Directory.CreateDirectory(build);
        File.WriteAllText(Path.Combine(build, file), content);
    }

    private void WriteTargets(string body)
        => Write("com.acme.tool.targets", $"<Project><Target Name=\"Tool\" AfterTargets=\"AfterCompile\">{body}</Target></Project>");

    private WeaveResult Weave(MSBuildWeaver weaver)
        => WeavePipeline.Run(Emit("Target", "public class Thing { }"), Target(), [weaver]);

    [Fact]
    public void PackageTargetsRunAfterTheCompile()
    {
        WriteTargets("""<WriteLinesToFile File="$(SolutionDir)stamp.txt" Lines="@(IntermediateAssembly->'%(Filename)')" />""");

        WeaveResult result = Weave(new MSBuildWeaver());

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal("Target", File.ReadAllText(Path.Combine(Root, "stamp.txt")).Trim());
    }

    [Fact]
    public void AFailingPackageTargetFailsTheWeave()
    {
        WriteTargets("""<Error Text="the tool broke" />""");

        Assert.Contains(Weave(new MSBuildWeaver()).Diagnostics, d => d.IsError && d.Message.Contains("the tool broke"));
    }

    [Fact]
    public void OnlyPackagesWithTargetsNeedTheSdk()
    {
        var noSdk = new MSBuildWeaver(Path.Combine(Root, "no-dotnet-here"));
        Write("com.acme.tool.props", "<Project><PropertyGroup><AcmeMode>fast</AcmeMode></PropertyGroup></Project>");
        Assert.True(Weave(noSdk).Success);

        WriteTargets("""<Exec Command="acme-tool" />""");
        Assert.Contains(Weave(noSdk).Diagnostics, d => d.IsError && d.Message.Contains("com.acme.tool") && d.Message.Contains(".NET SDK"));
    }

    [Fact]
    public void FodyAndRestoreOnlyTargetsNeedNoSdk()
    {
        string fodyBuild = Path.Combine(Package("fody"), PackageBuildFiles.Folder, "build");
        Directory.CreateDirectory(fodyBuild);
        File.Copy(Path.Combine(Restored("PkgFody"), "build", "Fody.targets"), Path.Combine(fodyBuild, "Fody.targets"));
        // As System.Text.Json ships: targets that only trim the analyzers restore found.
        Write("com.acme.tool.targets", """
            <Project>
              <Target Name="_AcmeGather"><ItemGroup><_AcmeAnalyzer Include="@(Analyzer)" /></ItemGroup></Target>
              <Target Name="_AcmeRemove" AfterTargets="ResolvePackageDependenciesForBuild;ResolveNuGetPackageAssets" DependsOnTargets="_AcmeGather">
                <ItemGroup><Analyzer Remove="@(_AcmeAnalyzer)" /></ItemGroup>
              </Target>
            </Project>
            """);

        WeaveResult result = Weave(new MSBuildWeaver(Path.Combine(Root, "no-dotnet-here")));

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void TargetsTriggeredByCompilationRun()
    {
        Write("com.acme.tool.targets", """
            <Project>
              <PropertyGroup><TargetsTriggeredByCompilation>$(TargetsTriggeredByCompilation);AcmeWeave</TargetsTriggeredByCompilation></PropertyGroup>
              <Target Name="AcmeWeave"><WriteLinesToFile File="$(SolutionDir)stamp.txt" Lines="woven" /></Target>
            </Project>
            """);

        WeaveResult result = Weave(new MSBuildWeaver());

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.True(File.Exists(Path.Combine(Root, "stamp.txt")));
    }

    [Fact]
    public void IntermediateFolderUnderProjectDirIsTheWorkFolder()
    {
        WriteTargets("""
            <WriteLinesToFile File="$(ProjectDir)$(IntermediateOutputPath)acme.cache" Lines="x" />
            <Error Condition="!Exists('$(ProjectDir)$(IntermediateOutputPath)acme.cache')" Text="no cache" />
            """);

        WeaveResult result = Weave(new MSBuildWeaver());

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(["Packages"], Directory.EnumerateFileSystemEntries(Root).Select(Path.GetFileName));
    }
}
