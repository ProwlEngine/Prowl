using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

using Prowl.Ember.Weavers;
using Prowl.Editor.Packages;
using Prowl.Editor.Packages.Weaving;
using Prowl.Ember.Tests.Weavers;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Fody weavers run through the real Fody package's task, configured by FodyWeavers.xml.</summary>
public class FodyWeaverTests : WeaverTestBase
{
    private string Packages => Path.Combine(Root, "Packages");

    private string PropertyChanged()
    {
        PackageWeaverTests.InstallFody(Packages);
        string restored = Restored("PkgPropertyChanged_Fody");
        PackageWeaverTests.InstallWeaver(Packages, "propertychanged.fody", "PropertyChanged.Fody.dll", File.ReadAllBytes(Path.Combine(restored, "weaver", "PropertyChanged.Fody.dll")));
        return Path.Combine(restored, "lib", "netstandard2.0", "PropertyChanged.dll");
    }

    private const string Person = "[PropertyChanged.AddINotifyPropertyChangedInterface] public class Person { public string Name { get; set; } }";

    private WeaveResult Weave(string library, string? unitFolder = null)
        => WeavePipeline.Run(Emit("Target", Person, [library]), Target(references: [library], unitFolder: unitFolder), [new FodyWeaver()]);

    private static List<string?> SetNameTwice(byte[] image)
    {
        var context = new AssemblyLoadContext("woven", isCollectible: true);
        object person = System.Activator.CreateInstance(context.LoadFromStream(new MemoryStream(image)).GetType("Person")!)!;
        var raised = new List<string?>();
        ((INotifyPropertyChanged)person).PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        person.GetType().GetProperty("Name")!.SetValue(person, "Ada");
        person.GetType().GetProperty("Name")!.SetValue(person, "Ada");
        context.Unload();
        return raised;
    }

    [Fact]
    public void RealFodyWeaverRewritesTheAssembly()
    {
        WeaveResult result = Weave(PropertyChanged());

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(["Name"], SetNameTwice(result.Image));
        // A config Fody makes up stays out of the project, or the next compile would see a new input.
        Assert.False(File.Exists(Path.Combine(Root, FodyWeaver.ConfigFile)));
    }

    [Fact]
    public void AnAssemblyDefinitionsFodyWeaversXmlConfiguresItsAssembly()
    {
        string library = PropertyChanged();
        string unit = Path.Combine(Root, "Assets", "Game");
        Directory.CreateDirectory(unit);
        File.WriteAllText(Path.Combine(Root, FodyWeaver.ConfigFile), "<Weavers><PropertyChanged /></Weavers>");
        File.WriteAllText(Path.Combine(unit, FodyWeaver.ConfigFile), """<Weavers><PropertyChanged CheckForEquality="false" /></Weavers>""");

        WeaveResult result = Weave(library, unit);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(["Name", "Name"], SetNameTwice(result.Image));
    }

    [Fact]
    public void AnAssemblyDefinitionsFodyWeaversXmlAloneWeavesOnce()
    {
        string library = PropertyChanged();
        string unit = Path.Combine(Root, "Assets", "Game");
        Directory.CreateDirectory(unit);
        File.WriteAllText(Path.Combine(unit, FodyWeaver.ConfigFile), """<Weavers><PropertyChanged CheckForEquality="false" /></Weavers>""");

        WeaveResult result = Weave(library, unit);

        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        Assert.Equal(["Name", "Name"], SetNameTwice(result.Image));
        Assert.False(File.Exists(Path.Combine(Root, FodyWeaver.ConfigFile)));
    }

    [Fact]
    public void TheTaskFolderIsCopiedUnderTheUsersOwnFolder()
    {
        string local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);

        string root = Path.GetFullPath(FodyWeaver.ShadowRoot());

        Assert.StartsWith(Path.GetFullPath(local), root);
        Assert.DoesNotContain(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), root);
    }

    [Fact]
    public void AFodyWeaverWithoutTheFodyPackageIsAnError()
    {
        PackageWeaverTests.InstallWeaver(Packages, "com.acme.weave", "Acme.Fody.dll", [0]);

        WeaveResult result = WeavePipeline.Run(Emit("Target", "public class Thing { }"), Target(), [new FodyWeaver()]);

        Assert.Contains(result.Diagnostics, d => d.IsError && d.Message.Contains("nuget:Fody"));
    }

    [Fact]
    public void SameFodyWeaverInTwoPackagesRunsOnce()
    {
        PackageWeaverTests.InstallWeaver(Packages, "com.acme.a", "Acme.Fody.dll", [0]);
        PackageWeaverTests.InstallWeaver(Packages, "com.acme.b", "Acme.Fody.dll", [0]);

        Assert.Single(FodyWeaver.Weavers(Target()));
    }

    private string TaskFolder()
    {
        string folder = Path.Combine(Root, "task");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "a.dll"), "a");
        File.WriteAllText(Path.Combine(folder, "sub", "b.dll"), "bb");
        return folder;
    }

    private string ShadowRoot => Path.Combine(Root, "shadows");

    [Fact]
    public void ACopyBeatenToTheShadowIsDeletedAndTheShadowUsed()
    {
        string folder = TaskFolder();
        string shadow = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);
        string partial = FodyWeaver.CopyBeside(folder, shadow);

        Assert.Equal(shadow, FodyWeaver.Place(partial, shadow));
        Assert.False(Directory.Exists(partial));
        Assert.Single(Directory.GetDirectories(ShadowRoot));
    }

    [Fact]
    public void ABrokenShadowInUseIsLeftWhole()
    {
        Assert.SkipUnless(System.OperatingSystem.IsWindows(), "Open files only block a rename on Windows.");
        string folder = TaskFolder();
        string shadow = Path.Combine(ShadowRoot, "key");
        Directory.CreateDirectory(shadow);
        File.WriteAllText(Path.Combine(shadow, "a.dll"), "a");
        File.WriteAllText(Path.Combine(shadow, "held.dll"), "held");

        string used;
        using (File.Open(Path.Combine(shadow, "held.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            used = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);

        Assert.NotEqual(shadow, used);
        Assert.True(File.Exists(Path.Combine(used, "sub", "b.dll")));
        Assert.True(File.Exists(Path.Combine(shadow, "a.dll")));
    }

    [Fact]
    public void ACopyLosingAFileIsRestoredInPlaceOrReplaced()
    {
        string folder = TaskFolder();
        string shadow = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);
        File.Delete(Path.Combine(shadow, "sub", "b.dll"));
        Assert.True(FodyWeaver.Restore(folder, shadow));
        Assert.Equal("bb", File.ReadAllText(Path.Combine(shadow, "sub", "b.dll")));

        File.Delete(Path.Combine(shadow, "sub", "b.dll"));
        File.WriteAllText(Path.Combine(shadow, "a.dll"), "");
        Assert.Equal(shadow, FodyWeaver.ShadowCopy(folder, "key", ShadowRoot));
        Assert.Equal("a", File.ReadAllText(Path.Combine(shadow, "a.dll")));
        Assert.Equal("bb", File.ReadAllText(Path.Combine(shadow, "sub", "b.dll")));
        Assert.Single(Directory.GetDirectories(ShadowRoot));
    }

    [Fact]
    public void PruningDeletesOnlyOldCopiesNotInUseOrKeptAlive()
    {
        string folder = TaskFolder();
        string inUse = FodyWeaver.ShadowCopy(folder, "inuse", ShadowRoot);
        string old = FodyWeaver.ShadowCopy(folder, "old", ShadowRoot);
        string oldPartial = FodyWeaver.CopyBeside(folder, Path.Combine(ShadowRoot, "gone"));
        string kept = FodyWeaver.CopyBeside(folder, Path.Combine(ShadowRoot, "private"));
        string fresh = FodyWeaver.ShadowCopy(folder, "fresh", ShadowRoot);
        foreach (string dir in new[] { inUse, old, oldPartial, kept })
            Directory.SetLastWriteTimeUtc(dir, System.DateTime.UtcNow.AddDays(-30));

        Assert.True(FodyWeaver.KeepAlive(kept));
        FodyWeaver.Prune(ShadowRoot, [inUse]);

        Assert.Equal(new[] { fresh, inUse, kept }.Order(System.StringComparer.Ordinal), Directory.GetDirectories(ShadowRoot).Order(System.StringComparer.Ordinal));
        Assert.False(FodyWeaver.KeepAlive(old));
    }

    [Fact]
    public void TheTaskLoadsAnAssemblyItsCopyLostFromTheCopyNotTheHost()
    {
        string folder = Path.Combine(Root, "task");
        Directory.CreateDirectory(folder);
        File.Copy(typeof(Mono.Cecil.AssemblyDefinition).Assembly.Location, Path.Combine(folder, "Mono.Cecil.dll"));
        string shadow = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);
        File.Delete(Path.Combine(shadow, "Mono.Cecil.dll"));

        Assembly cecil = new FodyWeaver.TaskContext(shadow, folder).LoadFromAssemblyName(new AssemblyName("Mono.Cecil"));

        Assert.StartsWith(Path.GetFullPath(shadow), Path.GetFullPath(cecil.Location), System.StringComparison.OrdinalIgnoreCase);
    }
}
