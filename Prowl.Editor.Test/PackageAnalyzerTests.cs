// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Packages;

using Xunit;

namespace Prowl.Editor.Test;

public class PackageAnalyzerTests : EditorTestHarness
{
    private void Install(string name, string dependencies = "{}")
    {
        string folder = Path.Combine(Project.PackagesPath, name);
        Directory.CreateDirectory(Path.Combine(folder, "Analyzers"));
        File.WriteAllText(Path.Combine(folder, "Analyzers", name + ".dll"), "");
        File.WriteAllText(Path.Combine(folder, "package.json"), $$"""{ "name": "{{name}}", "version": "1.0.0", "dependencies": {{dependencies}} }""");
    }

    [Fact]
    public void AnalyzersOfLibrariesAnotherPackageBroughtInAreLeftOut()
    {
        Install("com.acme.checks");
        Install("microsoft.codeanalysis.analyzers");
        Install("com.acme.tool", """{ "microsoft.codeanalysis.analyzers": { "source": "nuget:microsoft.codeanalysis.analyzers" } }""");
        File.WriteAllText(Path.Combine(Project.PackagesPath, "manifest.json"), """{ "dependencies": { "com.acme.checks": { "source": "nuget:com.acme.checks" }, "com.acme.tool": { "source": "nuget:com.acme.tool" } } }""");

        string[] used = [.. PackageAnalyzers.For(Project, EditorOnlyPackages.None, editorUnit: true).Select(Path.GetFileName)!];

        Assert.Contains("com.acme.checks.dll", used);
        Assert.Contains("com.acme.tool.dll", used);
        Assert.DoesNotContain("microsoft.codeanalysis.analyzers.dll", used);
    }
}
