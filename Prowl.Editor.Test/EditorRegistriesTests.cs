// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Runtime.Loader;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

using Prowl.Runtime;

using Xunit;

namespace Prowl.Editor.Test;

public class EditorRegistriesTests : EditorTestHarness
{
    // A reload replays the scan of any assembly build it scanned before, rather than reflecting over it again.
    [Fact]
    public void Reinitialize_KeepsEngineRegistrations()
    {
        EditorRegistries.Reinitialize();
        EditorRegistries.Reinitialize();

        Assert.Equal("TextureImporter", EditorRegistries.GetImporterTypeName(".png"));
        Assert.True(EditorRegistries.ScriptTemplates.Count >= 14, $"Expected the built-in script templates, found {EditorRegistries.ScriptTemplates.Count}.");
        Assert.NotEmpty(EditorRegistries.SettingsEntries);
        Assert.NotEmpty(EditorRegistries.AssetMenuEntries);
    }

    // Mirrors startup when ScriptCompiler.EditorDefines initializes registries before project script assemblies load.
    [Fact]
    public void Reinitialize_PicksUpScriptAssemblyLoadedAfterInitialize()
    {
        const string CommandName = "test-startup-rescan-cmd";
        using MemoryStream pe = CompileCommandAssembly(CommandName);
        var context = new AssemblyLoadContext("EditorRegistriesTest", isCollectible: true);
        Func<IEnumerable<System.Reflection.Assembly>> previousSource = RuntimeUtils.AssemblySource;

        try
        {
            EditorRegistries.Initialize();
            Assert.DoesNotContain(CliCommands.Describe(), c => c.Name == CommandName);

            System.Reflection.Assembly assembly = context.LoadFromStream(pe);
            RuntimeUtils.AssemblySource = () => previousSource().Append(assembly);

            // Calling Initialize again is a no-op once s_initialized is set; Reinitialize must pick up the new assembly.
            EditorRegistries.Initialize();
            Assert.DoesNotContain(CliCommands.Describe(), c => c.Name == CommandName);

            EditorRegistries.Reinitialize();
            Assert.Contains(CliCommands.Describe(), c => c.Name == CommandName);
            Assert.Equal("TextureImporter", EditorRegistries.GetImporterTypeName(".png"));
        }
        finally
        {
            RuntimeUtils.AssemblySource = previousSource;
            context.Unload();
            EditorRegistries.Reinitialize();
        }
    }

    private static MemoryStream CompileCommandAssembly(string commandName)
    {
        string source = $$"""
            using Prowl.Editor;
            public static class StartupRescanCmd
            {
                [CliCommand("{{commandName}}", "test")]
                public static int Run() => 1;
            }
            """;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(CliCommandAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(System.Reflection.Assembly.Load("System.Runtime").Location),
        ];
        CSharpCompilation compilation = CSharpCompilation.Create(
            $"StartupRescan_{Guid.NewGuid():N}",
            [tree],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var pe = new MemoryStream();
        EmitResult result = compilation.Emit(pe);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        pe.Position = 0;
        return pe;
    }
}
