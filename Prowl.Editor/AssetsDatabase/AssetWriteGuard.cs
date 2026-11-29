// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

using Prowl.Editor.Projects;

namespace Prowl.Editor;

/// <summary>
/// Parts of the Assets folder the editor must not change, such as a locked package. The asset database refuses to
/// save, create, move, rename or delete anything inside them, and panels grey out the actions that would.
/// </summary>
/// <remarks>
/// Paths are relative to the Assets folder with forward slashes, as <see cref="EditorAssetBackend"/> uses them.
/// Providers are asked on the main thread, many times a frame, so answering must be cheap.
/// </remarks>
public static class AssetWriteGuard
{
    /// <summary>Decides which paths are protected.</summary>
    public interface IProvider
    {
        /// <summary>
        /// Why <paramref name="relativePath"/> must not be changed, or null when it may be. With
        /// <paramref name="includeDescendants"/>, a folder counts as protected when anything inside it is, which is what
        /// moving or deleting the folder needs.
        /// </summary>
        string? GetReason(string relativePath, bool includeDescendants);
    }

    private static readonly List<IProvider> s_providers = [];
    private static readonly object s_lock = new();

    /// <summary>Raised when an editor action was refused because its path is protected, with the reason, so the user can be told.</summary>
    public static event Action<string>? Refused;

    /// <summary>Says that an action was refused for <paramref name="reason"/>. Safe to call from any thread.</summary>
    public static void ReportRefused(string reason) => Refused?.Invoke(reason);

    /// <summary>
    /// For editor code that writes into Assets itself rather than through the asset database: true, after saying why,
    /// when <paramref name="relativePath"/> is protected, so the caller writes nothing.
    /// </summary>
    public static bool Refuses(string relativePath, string action)
    {
        if (!IsReadOnly(relativePath.Replace('\\', '/').Trim('/'), out string reason)) return false;
        Runtime.Debug.LogWarning($"Can't {action} '{relativePath}': {reason}");
        ReportRefused(reason);
        return true;
    }

    private static int s_holds;
    private static int s_holdsBegun;

    /// <summary>How many holds have begun so far: a pass that sees it change knew of a hold it may have missed.</summary>
    public static int HoldsBegun => Volatile.Read(ref s_holdsBegun);

    /// <summary>
    /// True while a package change is moving package folders (Packages/&lt;name&gt;). The asset database leaves the file changes
    /// it sees queued meanwhile, so it never imports a folder half moved; the refresh after the change takes them in.
    /// </summary>
    public static bool HoldsFileChanges => Volatile.Read(ref s_holds) > 0;

    /// <summary>Holds file changes (see <see cref="HoldsFileChanges"/>) until the result is disposed. Safe from any thread.</summary>
    public static IDisposable HoldFileChanges()
    {
        Interlocked.Increment(ref s_holds);
        Interlocked.Increment(ref s_holdsBegun);
        return new Hold();
    }

    private sealed class Hold : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Interlocked.Decrement(ref s_holds);
        }
    }

    public static void Register(IProvider provider)
    {
        lock (s_lock)
            if (!s_providers.Contains(provider)) s_providers.Add(provider);
    }

    public static void Unregister(IProvider provider)
    {
        lock (s_lock) s_providers.Remove(provider);
    }

    /// <summary>True when the file or folder at <paramref name="relativePath"/>, or anything a write there would create, is protected.</summary>
    public static bool IsReadOnly(string relativePath, out string reason) => Check(relativePath, includeDescendants: false, out reason);

    public static bool IsReadOnly(string relativePath) => IsReadOnly(relativePath, out _);

    /// <summary>True when moving, renaming or deleting <paramref name="relativePath"/> would change something protected.</summary>
    public static bool BlocksRemoval(string relativePath, out string reason) => Check(relativePath, includeDescendants: true, out reason);

    public static bool BlocksRemoval(string relativePath) => BlocksRemoval(relativePath, out _);

    /// <summary><see cref="IsReadOnly(string, out string)"/> for an absolute path; false for anything that isn't one of the open project's assets.</summary>
    public static bool IsReadOnlyAbsolute(string absolutePath, out string reason)
    {
        reason = "";
        if (Project.Current is not { } project) return false;
        return project.GetAssetPath(absolutePath) is { Length: > 0 } assetPath && IsReadOnly(assetPath, out reason);
    }

    private static bool Check(string relativePath, bool includeDescendants, out string reason)
    {
        reason = "";
        string path = Normalize(relativePath);
        IProvider[] providers;
        lock (s_lock)
        {
            if (s_providers.Count == 0) return false;
            providers = [.. s_providers];
        }

        foreach (IProvider provider in providers)
        {
            if (provider.GetReason(path, includeDescendants) is { } why)
            {
                reason = why;
                return true;
            }
        }
        return false;
    }

    // Dot segments are folded away, so "Packages/x/../com.acme.tool/a.cs" is judged as the path it really is.
    internal static string Normalize(string relativePath)
    {
        var parts = new List<string>();
        foreach (string part in relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts);
    }
}
