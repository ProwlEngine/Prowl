using System.IO;

using Prowl.Ember.Weavers;
using Prowl.Ember.Weavers.MSBuild;

namespace Prowl.Ember.Tests.Weavers;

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

        WriteTargets("""<Message Text="hi" />""");
        Assert.Contains(Weave(noSdk).Diagnostics, d => d.IsError && d.Message.Contains("com.acme.tool") && d.Message.Contains(".NET SDK"));
    }
}
