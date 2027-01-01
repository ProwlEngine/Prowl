// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Threading;

namespace Prowl.Editor.Core;

/// <summary>How serious an <see cref="EditorNotice"/> is.</summary>
public enum NoticeSeverity
{
    /// <summary>Something will go wrong if it's left alone.</summary>
    Warning,

    /// <summary>Something doesn't work until it's fixed.</summary>
    Error,
}

/// <summary>A problem that the user has to deal with, as the status bar shows it.</summary>
/// <param name="Severity">How serious it is.</param>
/// <param name="Text">A few words on what is wrong or what to do, such as "2 packages need restoring".</param>
/// <param name="Tooltip">The details.</param>
/// <param name="OnClick">Takes the user to where they can fix it. Called on the main thread.</param>
public sealed record EditorNotice(NoticeSeverity Severity, string Text, string Tooltip, Action OnClick);

/// <summary>
/// The problems that the status bar asks the user to deal with. They take the place of the latest console message, so
/// keep them for what matters, and clear each one as soon as its problem is gone. Something that merely happened belongs
/// in the console or a toast. A script reload removes notices that open something in a script or package, so set them
/// again if the problem is still there. Every method can be called from any thread.
/// </summary>
public static class EditorNotices
{
    private static readonly Lock s_lock = new();
    private static readonly List<(string Key, EditorNotice Notice)> s_notices = [];

    /// <summary>Shows a notice until it is cleared, in place of any other with the same key.</summary>
    /// <param name="key">Names the problem, such as "packages.restore". The CLI reports it, so keep it the same.</param>
    /// <param name="notice">The notice to show.</param>
    public static void Set(string key, EditorNotice notice)
    {
        lock (s_lock)
        {
            int index = IndexOf(key);
            if (index >= 0) s_notices[index] = (key, notice);
            else s_notices.Add((key, notice));
        }
    }

    /// <summary>Stops showing the notice with a key, if there is one.</summary>
    /// <param name="key">The key it was set with.</param>
    public static void Clear(string key)
    {
        lock (s_lock)
        {
            int index = IndexOf(key);
            if (index >= 0) s_notices.RemoveAt(index);
        }
    }

    /// <summary>
    /// Replaces the contents of <paramref name="notices"/> with the current ones and their keys: errors, then warnings,
    /// each in the order they were first set.
    /// </summary>
    /// <param name="notices">The list to fill.</param>
    public static void CopyTo(List<(string Key, EditorNotice Notice)> notices)
    {
        notices.Clear();
        lock (s_lock)
        {
            int errors = 0;
            foreach ((string Key, EditorNotice Notice) entry in s_notices)
            {
                if (entry.Notice.Severity == NoticeSeverity.Error) notices.Insert(errors++, entry);
                else notices.Add(entry);
            }
        }
    }

    /// <summary>Forgets the notices whose click action belongs to a script or package, before a script reload replaces it.</summary>
    internal static void RemoveFromScripts()
    {
        lock (s_lock) s_notices.RemoveAll(entry => IsFromScript(entry.Notice.OnClick));
    }

    /// <summary>Whether an action's code, or the object it runs on, belongs to a script or package.</summary>
    private static bool IsFromScript(Action action)
        => action.Method.IsCollectible || action.Target?.GetType().IsCollectible == true;

    /// <summary>Where the notice with a key is, or -1. Call while holding the lock.</summary>
    private static int IndexOf(string key)
    {
        for (int i = 0; i < s_notices.Count; i++)
            if (s_notices[i].Key == key) return i;
        return -1;
    }
}
