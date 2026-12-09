// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects.Scripting;

using CompilationUnit = Prowl.Editor.Projects.Scripting.ScriptCompiler.CompilationUnit;

using Xunit;

namespace Prowl.Editor.Test;

public class NuGetAssetsFileTests
{
    [Fact]
    public void MixedCasePrereleaseVersionFindsTheLowercaseFolderNuGetMade()
    {
        string root = Path.Combine(Path.GetTempPath(), "prowl-assets-" + Guid.NewGuid().ToString("N"));
        try
        {
            string dll = Path.Combine(root, "packages", "foo", "1.0.0-beta.1", "lib", "net11.0", "Foo.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
            File.WriteAllText(dll, "x");
            string assets = Path.Combine(root, "project.assets.json");
            File.WriteAllText(assets, $$"""
                { "packageFolders": { "{{Path.Combine(root, "packages").Replace("\\", "\\\\")}}": {} },
                  "targets": { "net11.0": { "Foo/1.0.0-Beta.1": { "compile": { "lib/net11.0/Foo.dll": {} } } } } }
                """);

            Assert.Single(NuGetReferenceResolver.ParseAssetsFile(assets));
        }
        finally { Directory.Delete(root, true); }
    }

    public class FailedRestore : EditorTestHarness
    {
        [Fact]
        public void IsRemembered_SoASecondCompileDoesNotRestoreAgain()
        {
            File.WriteAllText(Path.Combine(Project.RootPath, "Directory.Build.props"),
                "<Project><ItemGroup><PackageReference Include=\"Foo\" Version=\"1.0.0\" /></ItemGroup></Project>");
            var units = new List<CompilationUnit> { new() { Name = "Game", CsprojPath = "Game.csproj" } };

            int calls = 0;
            var real = NuGetReferenceResolver.s_runDotnet;
            NuGetReferenceResolver.s_runDotnet = (_, _) => { calls++; return (1, "", "boom"); };
            try
            {
                NuGetReferenceResolver.Resolve(Project, units);
                NuGetReferenceResolver.Resolve(Project, units);
            }
            finally { NuGetReferenceResolver.s_runDotnet = real; }

            Assert.Equal(1, calls);
        }
    }
}
