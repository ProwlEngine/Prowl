// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace Prowl.Editor.Core.Tasks;

/// <summary>
/// Work the editor does in the background, as the status bar shows it. Add it to <see cref="BackgroundTasks"/> to show
/// it. Read on the main thread while the work runs on another, so every member must be safe to read at any time,
/// and must not throw.
/// </summary>
public interface IBackgroundTask
{
    /// <summary>What the task does, such as "Add com.acme.trees".</summary>
    string Title { get; }

    /// <summary>
    /// What it is doing right now, such as "Downloading com.acme.trees", or empty when there is nothing to add to the
    /// title. The status bar shows it without the title, so it has to make sense alone. Leave out the elapsed time,
    /// which is shown for every task.
    /// </summary>
    string Status { get; }

    /// <summary>0 to 1, or below 0 when unknown.</summary>
    float Progress { get; }

    /// <summary>The glyph shown beside the task, from <see cref="Theming.EditorIcons"/>.</summary>
    string Icon { get; }

    /// <summary>Whether the work has started and not finished yet. False while it waits its turn.</summary>
    bool IsRunning { get; }

    /// <summary>Whether the work has ended, however it went. Never goes back to false.</summary>
    bool IsDone { get; }

    /// <summary>How the user can cancel the task, or null for one they can't, which shows no Cancel button.</summary>
    ITaskCancellation? Cancellation => null;
}

/// <summary>Lets the user cancel an <see cref="IBackgroundTask"/>.</summary>
public interface ITaskCancellation
{
    /// <summary>Whether cancelling would do anything right now. The Cancel button is greyed out while it is false.</summary>
    bool CanCancel { get; }

    /// <summary>Tells the user what cancelling does, or why they can't at the moment.</summary>
    string CancelTooltip { get; }

    /// <summary>Asks the task to stop. It may take a while to do so.</summary>
    void Cancel();
}

/// <summary>
/// The background work the status bar shows. A script reload removes tasks whose type is in a script or package, so add
/// them again if they are still going.
/// </summary>
public static class BackgroundTasks
{
    private static readonly Lock s_lock = new();
    // Started is the timestamp at which the task was first seen running, or 0 before that.
    private static readonly List<(IBackgroundTask Task, long Started)> s_tasks = [];

    /// <summary>Shows a task until it is done. Any thread.</summary>
    /// <param name="task">The task to show.</param>
    /// <param name="started">The <see cref="Stopwatch"/> timestamp at which the task started, if that was before now.</param>
    public static void Add(IBackgroundTask task, long? started = null)
    {
        // Forgets the tasks that are done, as without a status bar nothing else does.
        CopyTo([]);
        if (task.IsDone) return;

        long start = started ?? (task.IsRunning ? Stopwatch.GetTimestamp() : 0);
        lock (s_lock)
            if (IndexOf(task) < 0) s_tasks.Add((task, start));
    }

    /// <summary>
    /// Replaces the contents of <paramref name="tasks"/> with the tasks that are not done: those running, then those
    /// waiting, each in the order they were added. Any thread.
    /// </summary>
    /// <param name="tasks">The list to fill.</param>
    public static void CopyTo(List<IBackgroundTask> tasks)
    {
        tasks.Clear();
        lock (s_lock)
            foreach ((IBackgroundTask task, _) in s_tasks) tasks.Add(task);

        // The tasks are asked outside the lock, as their code may take locks of its own. One can start between two
        // looks at it, so each is looked at once.
        int running = 0;
        for (int i = 0; i < tasks.Count; i++)
        {
            IBackgroundTask task = tasks[i];
            if (task.IsDone)
            {
                tasks.RemoveAt(i--);
                Remove(task);
            }
            else if (task.IsRunning)
            {
                tasks.RemoveAt(i);
                tasks.Insert(running++, task);
                MarkStarted(task);
            }
        }
    }

    /// <summary>How long a listed task has been running, or zero if it is still waiting or isn't listed. Any thread.</summary>
    /// <param name="task">The task to look up.</param>
    public static TimeSpan GetElapsed(IBackgroundTask task)
    {
        lock (s_lock)
        {
            int index = IndexOf(task);
            return index >= 0 && s_tasks[index].Started != 0 ? Stopwatch.GetElapsedTime(s_tasks[index].Started) : TimeSpan.Zero;
        }
    }

    /// <summary>Forgets the tasks whose type belongs to a script or package, before a script reload replaces them.</summary>
    internal static void RemoveFromScripts()
    {
        lock (s_lock) s_tasks.RemoveAll(t => t.Task.GetType().IsCollectible);
    }

    /// <summary>Starts a task's elapsed time, unless it has started already.</summary>
    private static void MarkStarted(IBackgroundTask task)
    {
        lock (s_lock)
        {
            int index = IndexOf(task);
            if (index >= 0 && s_tasks[index].Started == 0) s_tasks[index] = (task, Stopwatch.GetTimestamp());
        }
    }

    /// <summary>Stops showing a task.</summary>
    private static void Remove(IBackgroundTask task)
    {
        lock (s_lock)
        {
            int index = IndexOf(task);
            if (index >= 0) s_tasks.RemoveAt(index);
        }
    }

    /// <summary>Where a task is in the list, or -1. Call while holding the lock.</summary>
    private static int IndexOf(IBackgroundTask task)
    {
        for (int i = 0; i < s_tasks.Count; i++)
            if (ReferenceEquals(s_tasks[i].Task, task)) return i;
        return -1;
    }
}
