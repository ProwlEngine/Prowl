// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects.Scripting;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>
/// Tests for the Directory.Build.props based NuGet workflow: packages declared there flow into the
/// generated user assemblies (auto-imported by MSBuild), editor-only scoping keeps a package out of
/// game code, and packages can be restored before the first script exists.
/// </summary>
public class DirectoryBuildPropsTests : EditorTestHarness
{
    // ---- Package detection (fast, no dotnet) ----

    [Fact]
    public void ProjectDeclaresPackages_IgnoresCommentedTemplate()
    {
        // A freshly created project ships the template, whose PackageReference lines are all commented.
        Assert.False(ScriptCompiler.ProjectDeclaresPackages(Project));

        WriteBuildProps("""
            <Project>
              <ItemGroup>
                <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
              </ItemGroup>
            </Project>
            """);
        Assert.True(ScriptCompiler.ProjectDeclaresPackages(Project));
    }

    // ---- Generation / restore without scripts ----

    [Fact]
    [Trait("Category", "Build")]
    public void NoScriptsNoPackages_GeneratesDefaultCsprojs_WithoutBuilding()
    {
        ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);

        Assert.True(result.Success);
        Assert.False(result.RequiresReload);
        Assert.True(File.Exists(Project.GameCsprojPath));     // generated so an IDE has something to open
        Assert.True(File.Exists(Project.EditorCsprojPath));
        Assert.True(File.Exists(Project.ProjectSolutionPath));
        Assert.False(File.Exists(Project.GameAssemblyPath));  // nothing to compile
    }

    [Fact]
    [Trait("Category", "Build")]
    public void PackageAddedBeforeAnyScript_RestoresWithoutBuilding()
    {
        string feed = NewFeedDir();
        try
        {
            PackLib(feed, "GamePkgLib", "namespace GamePkgLib { public static class GameApi { public static int Value => 7; } }");
            WriteNugetConfig(feed);
            WriteBuildProps(PropsWithPackage("GamePkgLib", "1.0.0"));
            // No scripts written on purpose - this is the "add a package first" flow.

            ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);

            Assert.True(result.Success, $"Restore failed:\n{result.Errors}\n{result.Output}");
            Assert.False(result.RequiresReload);                 // restore only, no hot-reload
            Assert.False(File.Exists(Project.GameAssemblyPath)); // nothing was compiled
        }
        finally { TryDeleteDir(feed); }
    }

    // ---- Real restore + compile against a local-feed package ----

    [Fact]
    [Trait("Category", "Build")]
    public void DefaultGroupPackage_IsAvailableToGameAndEditorCode()
    {
        string feed = NewFeedDir();
        try
        {
            PackLib(feed, "GamePkgLib", "namespace GamePkgLib { public static class GameApi { public static int Value => 7; } }");
            WriteNugetConfig(feed);
            WriteBuildProps(PropsWithPackage("GamePkgLib", "1.0.0"));

            WriteScript("UsesGamePackage.cs", "using GamePkgLib; public class UsesGamePackage { public static int X => GameApi.Value; }");
            WriteScript(Path.Combine("Editor", "UsesFromEditor.cs"),
                "using GamePkgLib; public class UsesFromEditor { public static int X => GameApi.Value; }");

            ScriptCompiler.CompileResult result = ScriptCompiler.CompileAll(Project);
            Assert.True(result.Success, $"Compile failed:\n{result.Errors}\n{result.Output}");
            Assert.True(result.RequiresReload);
            Assert.True(File.Exists(Project.GameAssemblyPath));
            Assert.True(File.Exists(Project.EditorAssemblyPath));
        }
        finally { TryDeleteDir(feed); }
    }

    [Fact]
    [Trait("Category", "Build")]
    public void EditorOnlyPackage_IsAvailableToEditorCode_ButNotGameCode()
    {
        string feed = NewFeedDir();
        try
        {
            PackLib(feed, "EditorPkgLib", "namespace EditorPkgLib { public static class EditorApi { public static int Value => 9; } }");
            WriteNugetConfig(feed);

            // Package scoped to the editor assembly only (never shipped, never seen by game code).
            WriteBuildProps("""
                <Project>
                  <ItemGroup Condition="$(MSBuildProjectName.EndsWith('.Editor'))">
                    <PackageReference Include="EditorPkgLib" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            WriteScript(Path.Combine("Editor", "UsesEditorPackage.cs"),
                "using EditorPkgLib; public class UsesEditorPackage { public static int X => EditorApi.Value; }");

            ScriptCompiler.CompileResult ok = ScriptCompiler.CompileAll(Project);
            Assert.True(ok.Success, $"Editor code should see editor-only packages:\n{ok.Errors}\n{ok.Output}");
            Assert.True(File.Exists(Project.EditorAssemblyPath));

            // Now let game code try to use it - the game assembly must not resolve the editor-only package.
            WriteScript("GameUsesEditorPackage.cs", "using EditorPkgLib; public class GameUsesEditorPackage { public static int X => EditorApi.Value; }");
            ScriptCompiler.CompileResult fail = ScriptCompiler.CompileAll(Project);
            Assert.False(fail.Success, "Game code must not see editor-only packages.");
        }
        finally { TryDeleteDir(feed); }
    }

    [Fact]
    [Trait("Category", "Build")]
    public void DefaultGroupPackage_ShipsIntoPlayerBuild()
    {
        string feed = NewFeedDir();
        string outDir = Path.Combine(Path.GetTempPath(), "ProwlPlayerOut", Guid.NewGuid().ToString("N"));
        try
        {
            PackLib(feed, "GamePkgLib", "namespace GamePkgLib { public static class GameApi { public static int Value => 7; } }");
            WriteNugetConfig(feed);
            WriteBuildProps(PropsWithPackage("GamePkgLib", "1.0.0"));

            // Mirror the real pipeline layout: the player csproj lives under Temp/ inside the project
            // root, so MSBuild auto-imports the project-root Directory.Build.props into it.
            string playerDir = Path.Combine(Project.RootPath, "Temp", "PlayerBuild");
            Directory.CreateDirectory(playerDir);
            File.WriteAllText(Path.Combine(playerDir, "Program.cs"),
                "using GamePkgLib; class Program { static void Main() { System.Console.WriteLine(GameApi.Value); } }");
            File.WriteAllText(Path.Combine(playerDir, "TestPlayer.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
                    <Nullable>enable</Nullable>
                  </PropertyGroup>
                  <ItemGroup>
                    <Compile Include="Program.cs" />
                  </ItemGroup>
                </Project>
                """);

            (int exit, string? stdout, string? stderr) = RunDotnet(
                $"publish \"{Path.Combine(playerDir, "TestPlayer.csproj")}\" -c Release -o \"{outDir}\"", playerDir);
            Assert.True(exit == 0, $"Player publish failed:\n{stdout}\n{stderr}");
            Assert.True(File.Exists(Path.Combine(outDir, "GamePkgLib.dll")),
                "A package declared in Directory.Build.props must ship next to the player.");
        }
        finally { TryDeleteDir(feed); TryDeleteDir(outDir); }
    }

    [Fact]
    [Trait("Category", "Build")]
    public void APlayerBuildRestoresUnderCentralPackageManagement()
    {
        string feed = NewFeedDir();
        try
        {
            PackLib(feed, "GamePkgLib", "namespace GamePkgLib { public static class GameApi { public static int Value => 7; } }");
            // A name of its own, so no copy in the NuGet cache from another run stands in for it.
            string runtimeLib = $"CpmRuntimeLib{Guid.NewGuid():N}"[..21];
            PackLib(feed, runtimeLib, $"namespace {runtimeLib} {{ public static class RuntimeApi {{ public static int Value => 5; }} }}");
            WriteNugetConfig(feed);
            // The project's own package without a version, which its Directory.Packages.props sets.
            WriteBuildProps("""
                <Project>
                  <ItemGroup>
                    <PackageReference Include="GamePkgLib" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(Project.RootPath, "Directory.Packages.props"), """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="GamePkgLib" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);

            // The player project as the pipeline writes it, with a package of its own the central file doesn't list.
            string playerDir = Path.Combine(Project.RootPath, "Temp", "PlayerBuild");
            Directory.CreateDirectory(playerDir);
            File.WriteAllText(Path.Combine(playerDir, "Program.cs"),
                $"class Program {{ static void Main() {{ System.Console.WriteLine(GamePkgLib.GameApi.Value + {runtimeLib}.RuntimeApi.Value); }} }}");
            var spec = new Prowl.Editor.Build.MSBuildProjectSpec
            {
                TargetFramework = "net11.0",
                Properties = new Dictionary<string, string> { ["OutputType"] = "Exe", ["EnableDefaultCompileItems"] = "false" },
                Packages = [new Prowl.Editor.Build.PackageRef(runtimeLib, "1.0.0")],
                Compile = ["Program.cs"],
            };
            File.WriteAllText(Path.Combine(playerDir, "TestPlayer.csproj"), spec.ToXml());

            (int exit, string? stdout, string? stderr) = RunDotnet($"build \"{Path.Combine(playerDir, "TestPlayer.csproj")}\" -c Release", playerDir);
            Assert.True(exit == 0, $"Player build failed under central package management:\n{stdout}\n{stderr}");
        }
        finally { TryDeleteDir(feed); }
    }

    [Fact]
    [Trait("Category", "Build")]
    public void AUnitTheCacheWasNotMadeForGetsItsPackages_AndAFailedRestoreIsNotKept()
    {
        string feed = NewFeedDir();
        try
        {
            // A name of its own, so no copy in the NuGet cache from another run stands in for it.
            string lib = $"CacheLib{Guid.NewGuid():N}"[..16];
            // The feed alone, so the restore that fails, fails here rather than asking nuget.org.
            File.WriteAllText(Path.Combine(Project.RootPath, "nuget.config"), $"""
                <?xml version="1.0" encoding="utf-8"?>
                <configuration>
                  <packageSources>
                    <clear />
                    <add key="ProwlLocalTestFeed" value="{feed}" />
                  </packageSources>
                </configuration>
                """);
            WriteBuildProps(PropsWithPackage(lib, "1.0.0"));
            ScriptCompiler.CompilationUnit Unit(string name)
            {
                var unit = new ScriptCompiler.CompilationUnit { Name = name, CsprojPath = Path.Combine(Project.RootPath, $"{name}.csproj") };
                File.WriteAllText(unit.CsprojPath, """
                    <Project Sdk="Microsoft.NET.Sdk">
                      <PropertyGroup>
                        <TargetFramework>net11.0</TargetFramework>
                        <EnableDefaultItems>false</EnableDefaultItems>
                      </PropertyGroup>
                    </Project>
                    """);
                return unit;
            }
            bool HasLib(PackageAssets assets) => assets.References.Any(r => Path.GetFileName(r).Equals($"{lib}.dll", StringComparison.OrdinalIgnoreCase));
            ScriptCompiler.CompilationUnit game = Unit("Game");

            // The package isn't on the feed yet: the restore fails, and that isn't what the next compile gets.
            Assert.False(HasLib(NuGetReferenceResolver.Resolve(Project, [game])["Game"]));
            PackLib(feed, lib, $"namespace {lib} {{ public static class Api {{ }} }}");
            Assert.True(HasLib(NuGetReferenceResolver.Resolve(Project, [game])["Game"]));

            // With the props as they were, a unit the cache wasn't made for (a package's new assembly) is restored too.
            ScriptCompiler.CompilationUnit extra = Unit("Extra");
            Dictionary<string, PackageAssets> both = NuGetReferenceResolver.Resolve(Project, [game, extra]);
            Assert.True(HasLib(both["Game"]));
            Assert.True(HasLib(both["Extra"]));
        }
        finally { TryDeleteDir(feed); }
    }

    // ---- Source generators shipped in packages ----

    [Fact]
    public void PackageAnalyzers_TakeTheCSharpAndNeutralOnes_AndTheNewestRoslynFolderThatFits()
    {
        Assert.Equal(
            ["analyzers/dotnet/cs/Gen.dll", "analyzers/dotnet/Neutral.dll"],
            NuGetReferenceResolver.CSharpAnalyzers(["lib/net8.0/Lib.dll", "analyzers/dotnet/cs/Gen.dll", "analyzers/dotnet/vb/Gen.dll",
                "analyzers/dotnet/Neutral.dll", "analyzers/dotnet/cs/Gen.xml", "analyzers/dotnet/cs/de/Gen.resources.dll"]));

        // Versioned folders win over plain ones, newest first, but never one newer than the compiler running them.
        Assert.Equal(
            ["analyzers/dotnet/roslyn4.8/cs/Gen.dll"],
            NuGetReferenceResolver.CSharpAnalyzers(["analyzers/dotnet/cs/Gen.dll", "analyzers/dotnet/roslyn3.11/cs/Gen.dll",
                "analyzers/dotnet/roslyn4.8/cs/Gen.dll", "analyzers/dotnet/roslyn99.0/cs/Gen.dll"]));
    }

    [Fact]
    [Trait("Category", "Build")]
    public void PackageSourceGenerator_RunsOverTheScripts_AndAgainAfterAnEdit()
    {
        string feed = NewFeedDir();
        try
        {
            // An incremental generator that writes a member for every class carrying [Generated], the way Vortex and
            // Codex generate from attributes: what it writes depends on the user's code.
            PackGenerator(feed, "GenPkg", """
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.CSharp.Syntax;

                [Generator]
                public sealed class AnswerGenerator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                    {
                        context.RegisterPostInitializationOutput(c => c.AddSource("GeneratedAttribute.g.cs",
                            "[System.AttributeUsage(System.AttributeTargets.Class)] public sealed class GeneratedAttribute : System.Attribute { }"));

                        var classes = context.SyntaxProvider.ForAttributeWithMetadataName("GeneratedAttribute",
                            (node, _) => node is ClassDeclarationSyntax, (c, _) => c.TargetSymbol.Name);
                        context.RegisterSourceOutput(classes, (c, name) => c.AddSource(name + ".g.cs",
                            "public static partial class " + name + " { public static int Answer => 42; }"));
                    }
                }
                """);
            WriteNugetConfig(feed);
            WriteBuildProps(PropsWithPackage("GenPkg", "1.0.0"));

            WriteScript("Uses.cs", "[Generated] public static partial class Answers { } public static class Uses { public static int X => Answers.Answer; }");
            ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
            Assert.True(first.Success, $"The generated member was not there:\n{first.Errors}\n{first.Output}");

            // A second class, compiled incrementally with the driver from the first run.
            WriteScript("More.cs", "[Generated] public static partial class MoreAnswers { } public static class More { public static int X => MoreAnswers.Answer + Answers.Answer; }");
            ScriptCompiler.CompileResult second = ScriptCompiler.CompileAll(Project);
            Assert.True(second.Success, $"The generator did not run over the edit:\n{second.Errors}\n{second.Output}");
        }
        finally { TryDeleteDir(feed); }
    }

    [Fact]
    [Trait("Category", "Build")]
    public void PackageAnalyzers_RunOverTheScripts_AndTheyAndItsGeneratorsGetTheBuildProperties()
    {
        string feed = NewFeedDir();
        // A name of its own, so no copy in the NuGet cache from another run stands in for it.
        string id = $"OptPkg{Guid.NewGuid():N}"[..16];
        try
        {
            // A generator that writes what a property the package's props make visible holds, the way generators read
            // build_property values, and an analyzer that forbids a class name, as an error.
            PackGenerator(feed, id, """
                using System.Collections.Immutable;
                using Microsoft.CodeAnalysis;
                using Microsoft.CodeAnalysis.Diagnostics;

                [Generator]
                public sealed class AnswerGenerator : IIncrementalGenerator
                {
                    public void Initialize(IncrementalGeneratorInitializationContext context)
                    {
                        var answer = context.AnalyzerConfigOptionsProvider.Select((o, _) =>
                            o.GlobalOptions.TryGetValue("build_property.ProwlAnswer", out string v) && v.Length > 0 ? v : "missing");
                        context.RegisterSourceOutput(answer, (c, v) => c.AddSource("Answer.g.cs", "public static class PackageAnswer { public const int Value = " + v + "; }"));
                    }
                }

                [DiagnosticAnalyzer(LanguageNames.CSharp)]
                public sealed class ForbiddenAnalyzer : DiagnosticAnalyzer
                {
                    private static readonly DiagnosticDescriptor Rule = new DiagnosticDescriptor("PKG0001", "Forbidden", "'{0}' is forbidden", "Test", DiagnosticSeverity.Error, true);
                    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);
                    public override void Initialize(AnalysisContext context)
                    {
                        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
                        context.EnableConcurrentExecution();
                        context.RegisterSymbolAction(c =>
                        {
                            if (c.Symbol.Name == "Forbidden") c.ReportDiagnostic(Diagnostic.Create(Rule, c.Symbol.Locations[0], c.Symbol.Name));
                        }, SymbolKind.NamedType);
                    }
                }
                """, buildProps: """
                <Project>
                  <ItemGroup><CompilerVisibleProperty Include="ProwlAnswer" /></ItemGroup>
                  <PropertyGroup><ProwlAnswer Condition="'$(ProwlAnswer)' == ''">42</ProwlAnswer></PropertyGroup>
                </Project>
                """);
            WriteNugetConfig(feed);
            WriteBuildProps(PropsWithPackage(id, "1.0.0"));

            WriteScript("Uses.cs", "public static class Uses { public static int X => PackageAnswer.Value; }");
            ScriptCompiler.CompileResult first = ScriptCompiler.CompileAll(Project);
            Assert.True(first.Success, $"The generator didn't get the package's build property:\n{first.Errors}\n{first.Output}");

            WriteScript("Bad.cs", "public sealed class Forbidden { }");
            ScriptCompiler.CompileResult second = ScriptCompiler.CompileAll(Project);
            Assert.False(second.Success, "The package's analyzer didn't run.");
            Assert.Contains("PKG0001", second.Errors + second.Output);
        }
        finally { TryDeleteDir(feed); }
    }

    [Fact]
    public void AGlobalAnalyzerConfigIsReadAsMSBuildWritesIt()
    {
        Dictionary<string, string> options = NuGetReferenceResolver.ParseGlobalConfig("""
            is_global = true
            # a comment
            build_property.RootNamespace = Game
            build_property.ProjectDir = C:\Game\
            build_property.Empty =
            [C:/Game/Data.json]
            build_metadata.AdditionalFiles.Kind = data
            """.Replace("\n", "\r\n"));

        Assert.Equal("Game", options["build_property.rootnamespace"]);
        Assert.Equal(@"C:\Game\", options["build_property.ProjectDir"]);
        Assert.Equal("", options["build_property.Empty"]);
        Assert.False(options.ContainsKey("is_global"));
        Assert.False(options.ContainsKey("build_metadata.AdditionalFiles.Kind"));
    }

    // ---- Helpers ----

    private void WriteBuildProps(string content)
        => File.WriteAllText(Path.Combine(Project.RootPath, "Directory.Build.props"), content);

    private static string PropsWithPackage(string name, string version) => $$"""
        <Project>
          <ItemGroup>
            <PackageReference Include="{{name}}" Version="{{version}}" />
          </ItemGroup>
        </Project>
        """;

    private static string NewFeedDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ProwlPkgFeed", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private void WriteNugetConfig(string feedDir)
    {
        File.WriteAllText(Path.Combine(Project.RootPath, "nuget.config"), $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <add key="ProwlLocalTestFeed" value="{feedDir}" />
              </packageSources>
            </configuration>
            """);
    }

    private static void PackLib(string feedDir, string packageId, string code)
    {
        string src = Path.Combine(Path.GetTempPath(), "ProwlPkgSrc", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "Lib.cs"), code);
        File.WriteAllText(Path.Combine(src, $"{packageId}.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <PackageId>{{packageId}}</PackageId>
                <Version>1.0.0</Version>
                <Nullable>enable</Nullable>
              </PropertyGroup>
            </Project>
            """);

        (int exit, string? stdout, string? stderr) = RunDotnet($"pack \"{Path.Combine(src, packageId + ".csproj")}\" -c Release -o \"{feedDir}\"", src);
        Assert.True(exit == 0, $"Packing '{packageId}' failed:\n{stdout}\n{stderr}");
        TryDeleteDir(src);
    }

    /// <summary>
    /// Packs a source generator the way generator packages ship: the assembly under analyzers/dotnet/cs, no lib, and
    /// any <paramref name="buildProps"/> as build/&lt;id&gt;.props, which MSBuild imports into a project using it.
    /// </summary>
    private static void PackGenerator(string feedDir, string packageId, string code, string? buildProps = null)
    {
        string src = Path.Combine(Path.GetTempPath(), "ProwlPkgSrc", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(src);
        File.WriteAllText(Path.Combine(src, "Generator.cs"), code);
        string props = "";
        if (buildProps != null)
        {
            Directory.CreateDirectory(Path.Combine(src, "build"));
            File.WriteAllText(Path.Combine(src, "build", $"{packageId}.props"), buildProps);
            props = $"""<None Include="build/{packageId}.props" Pack="true" PackagePath="build" />""";
        }
        File.WriteAllText(Path.Combine(src, $"{packageId}.csproj"), $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.0</TargetFramework>
                <PackageId>{{packageId}}</PackageId>
                <Version>1.0.0</Version>
                <IncludeBuildOutput>false</IncludeBuildOutput>
                <EnforceExtendedAnalyzerRules>true</EnforceExtendedAnalyzerRules>
                <NoWarn>NU5128</NoWarn>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Microsoft.CodeAnalysis.CSharp" Version="4.8.0" PrivateAssets="all" />
                <None Include="$(OutputPath)$(AssemblyName).dll" Pack="true" PackagePath="analyzers/dotnet/cs" Visible="false" />
                {{props}}
              </ItemGroup>
            </Project>
            """);

        (int exit, string? stdout, string? stderr) = RunDotnet($"pack \"{Path.Combine(src, packageId + ".csproj")}\" -c Release -o \"{feedDir}\"", src);
        Assert.True(exit == 0, $"Packing '{packageId}' failed:\n{stdout}\n{stderr}");
        TryDeleteDir(src);
    }
}
