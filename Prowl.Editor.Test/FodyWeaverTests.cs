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
    private void InstallFody()
    {
        string fody = Package("fody");
        foreach (string folder in new[] { "build", "tasks" })
            Copy(Path.Combine(Restored("PkgFody"), folder), Path.Combine(fody, PackageBuildFiles.Folder, folder));
    }

    private void InstallWeaver(string package, string file, byte[] weaver)
    {
        string dir = Path.Combine(Package(package), FodyWeaver.WeaverFolder);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, file), weaver);
    }

    private static void Copy(string from, string to)
    {
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private string PropertyChanged()
    {
        InstallFody();
        string restored = Restored("PkgPropertyChanged_Fody");
        InstallWeaver("propertychanged.fody", "PropertyChanged.Fody.dll", File.ReadAllBytes(Path.Combine(restored, "weaver", "PropertyChanged.Fody.dll")));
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
    public void ACopyOfTheTaskFolderMissingAFileIsCopiedAgain()
    {
        string folder = Path.Combine(Root, "task");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "Fody.dll"), "task");
        File.WriteAllText(Path.Combine(folder, "sub", "Helper.dll"), "helper");
        string root = Path.Combine(Root, "shadow");

        string first = FodyWeaver.ShadowCopy(folder, "key", root);
        File.Delete(Path.Combine(first, "sub", "Helper.dll"));
        File.WriteAllText(Path.Combine(first, "Fody.dll"), "cut");
        string second = FodyWeaver.ShadowCopy(folder, "key", root);

        Assert.Equal("helper", File.ReadAllText(Path.Combine(second, "sub", "Helper.dll")));
        Assert.Equal("task", File.ReadAllText(Path.Combine(second, "Fody.dll")));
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
        InstallWeaver("com.acme.weave", "Acme.Fody.dll", [0]);

        WeaveResult result = WeavePipeline.Run(Emit("Target", "public class Thing { }"), Target(), [new FodyWeaver()]);

        Assert.Contains(result.Diagnostics, d => d.IsError && d.Message.Contains("nuget:Fody"));
    }

    [Fact]
    public void SameFodyWeaverInTwoPackagesRunsOnce()
    {
        InstallWeaver("com.acme.a", "Acme.Fody.dll", [0]);
        InstallWeaver("com.acme.b", "Acme.Fody.dll", [0]);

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
    public void ABrokenShadowIsReplacedByAFreshCopy()
    {
        string folder = TaskFolder();
        string shadow = Path.Combine(ShadowRoot, "key");
        Directory.CreateDirectory(shadow);
        File.WriteAllText(Path.Combine(shadow, "a.dll"), "a");

        Assert.Equal(shadow, FodyWeaver.ShadowCopy(folder, "key", ShadowRoot));
        Assert.True(File.Exists(Path.Combine(shadow, "sub", "b.dll")));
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
    public void PruningDeletesOldCopiesButNotFreshOnesOrThoseInUse()
    {
        string folder = TaskFolder();
        string inUse = FodyWeaver.ShadowCopy(folder, "inuse", ShadowRoot);
        string old = FodyWeaver.ShadowCopy(folder, "old", ShadowRoot);
        string oldPartial = FodyWeaver.CopyBeside(folder, Path.Combine(ShadowRoot, "gone"));
        string fresh = FodyWeaver.ShadowCopy(folder, "fresh", ShadowRoot);
        foreach (string dir in new[] { inUse, old, oldPartial })
            Directory.SetLastWriteTimeUtc(dir, System.DateTime.UtcNow.AddDays(-30));

        FodyWeaver.Prune(ShadowRoot, [inUse]);

        Assert.Equal([fresh, inUse], Directory.GetDirectories(ShadowRoot).Order(System.StringComparer.Ordinal));
    }

    [Fact]
    public void ACopyKeptAliveOnEachUseIsNotPrunedByAnotherProcess()
    {
        string folder = TaskFolder();
        string shadow = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);
        string partial = FodyWeaver.CopyBeside(folder, Path.Combine(ShadowRoot, "private"));
        foreach (string dir in new[] { shadow, partial })
            Directory.SetLastWriteTimeUtc(dir, System.DateTime.UtcNow.AddDays(-30));

        Assert.True(FodyWeaver.KeepAlive(shadow));
        Assert.True(FodyWeaver.KeepAlive(partial));
        FodyWeaver.Prune(ShadowRoot, []);

        Assert.Equal([shadow, partial],Directory.GetDirectories(ShadowRoot).Order(System.StringComparer.Ordinal));
    }

    [Fact]
    public void ACopyDeletedUnderneathIsNotKeptAlive()
    {
        string shadow = FodyWeaver.ShadowCopy(TaskFolder(), "key", ShadowRoot);
        Directory.Delete(shadow, recursive: true);

        Assert.False(FodyWeaver.KeepAlive(shadow));
    }

    [Fact]
    public void ACopyLosingAFileIsRestoredInPlace()
    {
        string folder = TaskFolder();
        string shadow = FodyWeaver.ShadowCopy(folder, "key", ShadowRoot);
        File.Delete(Path.Combine(shadow, "sub", "b.dll"));

        Assert.True(FodyWeaver.Restore(folder, shadow));
        Assert.True(File.Exists(Path.Combine(shadow, "sub", "b.dll")));
        Assert.Single(Directory.GetDirectories(ShadowRoot));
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
