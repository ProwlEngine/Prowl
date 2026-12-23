using System;
using System.IO;
using System.Linq;

using Mono.Cecil;
using Mono.Cecil.Cil;

using Prowl.Ember.Weavers;

namespace Prowl.Ember.Tests.Weavers;

/// <summary>The pipeline hands one assembly between weavers that use it in memory and ones that use it as a file.</summary>
public class WeavePipelineTests : WeaverTestBase
{
    private const string Thing = """
        public class Thing
        {
            public int Run() => 1;
        }
        """;

    // Each adds a field named after itself and how many fields it found, so the names record the order and what each saw.
    private static void AddField(ModuleDefinition module, string name)
    {
        TypeDefinition thing = module.GetType("Thing");
        thing.Fields.Add(new FieldDefinition(name + thing.Fields.Count, FieldAttributes.Public, module.TypeSystem.Int32));
    }

    [Weaver(Order = 1)]
    private sealed class InMemoryFirst : IWeaver
    {
        public void Execute(WeaveContext context) => AddField(context.Module, "A");
    }

    [Weaver(Order = 2)]
    private sealed class OnTheFile : IWeaver
    {
        public void Execute(WeaveContext context)
        {
            using var module = ModuleDefinition.ReadModule(context.AssemblyPath, new ReaderParameters { ReadWrite = true });
            AddField(module, "B");
            module.Write();
        }
    }

    [Weaver(Order = 3)]
    private sealed class InMemoryLast : IWeaver
    {
        public void Execute(WeaveContext context) => AddField(context.Module, "C");
    }

    [Fact]
    public void WeaversSeeEachOthersChangesAcrossMemoryAndFile()
    {
        WeaveResult result = WeavePipeline.Run(Emit("Target", Thing), Target(), [new InMemoryLast(), new OnTheFile(), new InMemoryFirst()]);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        using var woven = ModuleDefinition.ReadModule(new MemoryStream(result.Image));
        Assert.Equal(["A0", "B1", "C2"], woven.GetType("Thing").Fields.Select(f => f.Name));
    }

    [Weaver]
    private sealed class ResolvesItsOwnAssembly : IWeaver
    {
        public AssemblyDefinition? Resolved;

        public void Execute(WeaveContext context) => Resolved = context.Module.AssemblyResolver.Resolve(context.Module.Assembly.Name);
    }

    [Fact]
    public void TheWovenAssemblyResolvesToItself()
    {
        var weaver = new ResolvesItsOwnAssembly();
        WeaveResult result = WeavePipeline.Run(Emit("Target", Thing), Target(), [weaver]);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.NotNull(weaver.Resolved);
        Assert.NotNull(weaver.Resolved!.MainModule.GetType("Thing"));
    }

    [Fact]
    public void WovenAssemblyKeepsItsDebugInfo()
    {
        WeaveResult result = WeavePipeline.Run(Emit("Target", Thing), Target(), [new InMemoryFirst()]);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        using var woven = ModuleDefinition.ReadModule(new MemoryStream(result.Image), new ReaderParameters { ReadSymbols = true });
        Assert.Contains(woven.GetType("Thing").Fields, f => f.Name == "A0");
        MethodDefinition run = woven.GetType("Thing").Methods.Single(m => m.Name == "Run");
        SequencePoint point = Assert.Single(run.DebugInformation.SequencePoints);
        Assert.EndsWith("Target.cs", point.Document.Url);
        Assert.Equal(4, point.StartLine);
    }

    private sealed class Throws : IWeaver
    {
        public void Execute(WeaveContext context)
        {
            AddField(context.Module, "X");
            throw new InvalidOperationException("weaver bug");
        }
    }

    [Weaver(Order = 1)]
    private sealed class Records : IWeaver
    {
        public bool Ran;
        public void Execute(WeaveContext context) => Ran = true;
    }

    private sealed class Breaks : IWeaver
    {
        public void Execute(WeaveContext context) => throw new InvalidOperationException("weaver bug");
    }

    [Fact]
    public void AWeaverThatThrowsSaysWhatWasThrownAndWhere()
    {
        WeaveResult result = WeavePipeline.Run(Emit("Target", "public class Probe { }"), Target(), [new Breaks()]);

        WeaveDiagnostic error = Assert.Single(result.Diagnostics);
        Assert.Contains(nameof(InvalidOperationException), error.Message);
        Assert.Contains($"{nameof(Breaks)}.{nameof(IWeaver.Execute)}", error.Message);
        Assert.DoesNotContain("\n", error.Message);
    }

    [Fact]
    public void AWeaverThatThrowsFailsTheWeaveAndStopsTheRest()
    {
        byte[] image = Emit("Target", Thing);
        var after = new Records();

        WeaveResult result = WeavePipeline.Run(image, Target(), [after, new Throws()]);

        Assert.False(result.Success);
        Assert.Contains(result.Diagnostics, d => d.IsError && d.Message.Contains(nameof(Throws)) && d.Message.Contains("weaver bug"));
        Assert.False(after.Ran);
        Assert.Same(image, result.Image);
    }

    private sealed class Complains : IWeaver
    {
        public void Execute(WeaveContext context)
            => context.ReportError("Run can't be woven", context.Module.GetType("Thing").Methods.Single(m => m.Name == "Run"));
    }

    [Fact]
    public void AnErrorAtAMemberPointsAtItsSourceLine()
    {
        WeaveResult result = WeavePipeline.Run(Emit("Target", Thing), Target(), [new Complains()]);

        WeaveDiagnostic error = Assert.Single(result.Diagnostics);
        Assert.True(error.IsError);
        Assert.EndsWith("Target.cs", error.File);
        Assert.Equal(4, error.Line);
    }

    [Fact]
    public void WeaversThatTouchNothingLeaveTheImageAsItIs()
    {
        byte[] image = Emit("Target", Thing);

        WeaveResult result = WeavePipeline.Run(image, Target(), [new Records()]);

        Assert.Same(image, result.Image);
    }
}
