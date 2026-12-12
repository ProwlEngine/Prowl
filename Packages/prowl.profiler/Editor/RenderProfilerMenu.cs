// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core.Diagnostics;

namespace Prowl.Editor.GUI.Panels;

/// <summary>Window menu entries for Graphite's render profiler and debugger viewer.</summary>
internal static class RenderProfilerMenu
{
    [MenuItem("Window/Debug/Render Profiler", priority: 101)]
    static void OpenProfiler() => RenderProfilerSource.Current?.Windows?.ShowLive();

    [MenuItem("Window/Debug/Render Snapshots", priority: 102)]
    static void OpenSnapshots() => RenderProfilerSource.Current?.Windows?.ShowSnapshots();

    [MenuItem("Window/Debug/Load Render Snapshot...", priority: 103)]
    static void LoadSnapshot() => RenderProfilerSource.Current?.Windows?.LoadSnapshot();
}
