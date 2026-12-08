using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Mono.Cecil;

using Prowl.Ember.Weavers;

namespace Prowl.Ember.Tests.Weavers;

/// <summary>Weaver assemblies load in contexts of their own, sharing only the contract and Mono.Cecil with the host.</summary>
public class WeaverLoaderTests : WeaverTestBase
{
    private static string Weaver(string field) => $$"""
        using Prowl.Ember.Weavers;
        using Mono.Cecil;
        [Weaver]
        public class AddField : IWeaver
        {
            public void Execute(WeaveContext context)
            {
                var module = context.Module;
                module.GetType("Thing").Fields.Add(new FieldDefinition("{{field}}", FieldAttributes.Public, module.TypeSystem.Int32));
            }
        }
        """;

    private static string[] Fields(byte[] image)
    {
        using var module = ModuleDefinition.ReadModule(new MemoryStream(image));
        return [.. module.GetType("Thing").Fields.Select(f => f.Name)];
    }

    private string[] WeaveWith(string dll)
    {
        var diagnostics = new List<WeaveDiagnostic>();
        IReadOnlyList<IWeaver> weavers = WeaverLoader.Load(dll, diagnostics);
        Assert.Empty(diagnostics);
        WeaveResult result = WeavePipeline.Run(Emit("Target", "public class Thing { }"), Target(), weavers);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Fields(result.Image);
    }

    [Fact]
    public void AWeaverShippingItsOwnContractAndCecilUsesTheHosts()
    {
        string dir = Path.Combine(Root, "Weavers");
        string dll = EmitFile(Path.Combine(dir, "Acme.Weave.dll"), Weaver("Woven"), WeaverReferences);
        foreach (string copy in WeaverReferences) File.Copy(copy, Path.Combine(dir, Path.GetFileName(copy)));

        Assert.Equal(["Woven"], WeaveWith(dll));
    }

    [Fact]
    public void HelpersAreSkippedButABrokenWeaverIsAnError()
    {
        string dir = Path.Combine(Root, "Weavers");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "native.dll"), [0x7F, 0x45, 0x4C, 0x46, 1, 2, 3]);
        byte[] helper = Emit("Acme.Helpers", "public class WeaverBase { }");
        string weaver = EmitFile(Path.Combine(dir, "Acme.Weave.dll"), Weaver("Woven").Replace("public class AddField : IWeaver", "public class AddField : WeaverBase, IWeaver"),
            [.. WeaverReferences, WriteTemp("Acme.Helpers.dll", helper)]);
        var diagnostics = new List<WeaveDiagnostic>();

        Assert.Empty(WeaverLoader.Load(Path.Combine(dir, "native.dll"), diagnostics));
        Assert.Empty(diagnostics);
        Assert.Empty(WeaverLoader.Load(weaver, diagnostics));
        Assert.Contains(diagnostics, d => d.IsError && d.Message.Contains("Acme.Weave.dll"));
    }

    [Fact]
    public void AWeaverLoadsTheHelperBesideIt()
    {
        string dir = Path.Combine(Root, "Weavers");
        string helper = EmitFile(Path.Combine(dir, "Acme.Names.dll"), "public static class Names { public const string Field = \"FromHelper\"; public static string Get() => Field; }");
        string dll = EmitFile(Path.Combine(dir, "Acme.Weave.dll"), Weaver("x").Replace("\"x\"", "Names.Get()"), [.. WeaverReferences, helper]);

        Assert.Equal(["FromHelper"], WeaveWith(dll));
    }

    [Fact]
    public void AWeaverReplacedInPlaceLoadsTheNewBuild()
    {
        string dll = EmitFile(Path.Combine(Root, "Weavers", "Acme.Weave.dll"), Weaver("First"), WeaverReferences);
        Assert.Equal(["First"], WeaveWith(dll));

        EmitFile(dll, Weaver("Second"), WeaverReferences);
        File.SetLastWriteTimeUtc(dll, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(["Second"], WeaveWith(dll));
    }

    private string WriteTemp(string name, byte[] bytes)
    {
        string dir = Path.Combine(Root, "elsewhere");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
