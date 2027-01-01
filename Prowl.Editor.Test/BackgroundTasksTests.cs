// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Reflection;
using System.Reflection.Emit;

using Prowl.Editor.Core.Tasks;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Checks which tasks <see cref="BackgroundTasks"/> gives the status bar, and in what order.</summary>
public sealed class BackgroundTasksTests : IDisposable
{
    private readonly FakeTask _a = new("A"), _b = new("B"), _c = new("C");

    /// <summary>Finishes the tasks, so that no other test sees them.</summary>
    public void Dispose() => _a.IsDone = _b.IsDone = _c.IsDone = true;

    /// <summary>Checks that running tasks come before waiting ones, each in the order they were added.</summary>
    [Fact]
    public void RunningTasksComeFirst_InTheOrderTheyWereAdded()
    {
        _b.IsRunning = _c.IsRunning = true;
        foreach (FakeTask task in new[] { _a, _b, _c }) BackgroundTasks.Add(task);

        Assert.Equal([_b, _c, _a], Shown());
    }

    /// <summary>Checks that a task leaves the list once it is done, and is listed once however often it is added.</summary>
    [Fact]
    public void ATaskIsListedOnce_UntilItIsDone()
    {
        BackgroundTasks.Add(_a);
        BackgroundTasks.Add(_a);
        BackgroundTasks.Add(_b);
        Assert.Equal([_a, _b], Shown());

        _a.IsDone = true;
        Assert.Equal([_b], Shown());
    }

    /// <summary>Checks that a task's time starts when it is first seen running, not while it waits.</summary>
    [Fact]
    public void ElapsedTime_StartsWhenTheTaskRuns()
    {
        BackgroundTasks.Add(_a);
        Shown();
        Assert.Equal(TimeSpan.Zero, BackgroundTasks.GetElapsed(_a));

        _a.IsRunning = true;
        Shown();
        Assert.True(SpinWait.SpinUntil(() => BackgroundTasks.GetElapsed(_a) > TimeSpan.Zero, TimeSpan.FromSeconds(5)));
    }

    /// <summary>Checks that a script reload removes tasks that belong to scripts, and no others.</summary>
    [Fact]
    public void AScriptReload_RemovesTasksFromScripts()
    {
        // Built into an assembly that can be unloaded, as scripts are.
        Type script = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Scripts"), AssemblyBuilderAccess.RunAndCollect)
            .DefineDynamicModule("Scripts").DefineType("Script").CreateType();
        var fromScript = (IBackgroundTask)Activator.CreateInstance(typeof(ScriptTask<>).MakeGenericType(script))!;
        BackgroundTasks.Add(fromScript);
        BackgroundTasks.Add(_a);

        BackgroundTasks.RemoveFromScripts();

        Assert.Equal([_a], Shown());
    }

    /// <summary>The listed tasks that belong to this test.</summary>
    private static IBackgroundTask[] Shown()
    {
        var tasks = new List<IBackgroundTask>();
        BackgroundTasks.CopyTo(tasks);
        return [.. tasks.Where(t => t is FakeTask)];
    }

    private sealed class ScriptTask<T>() : FakeTask(typeof(T).Name);

    private class FakeTask(string title) : IBackgroundTask
    {
        public string Title => title;
        public string Status => "";
        public float Progress => -1f;
        public string Icon => "";
        public bool IsRunning { get; set; }
        public bool IsDone { get; set; }
    }
}
