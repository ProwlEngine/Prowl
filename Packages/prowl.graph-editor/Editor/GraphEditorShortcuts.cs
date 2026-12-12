// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Runtime;

namespace Prowl.Editor.GraphEditor;

internal static class GraphEditorShortcuts
{
    [InitializeOnLoad]
    public static void Register()
    {
        ShortcutManager.RegisterGroup("GraphEditor", "Graph Editor", 20);

        ShortcutManager.Register("GraphEditor/Delete", "Delete Selected", KeyCode.Delete);
        ShortcutManager.Register("GraphEditor/Duplicate", "Duplicate Selected", KeyCode.D, ctrl: true);
        ShortcutManager.Register("GraphEditor/Copy", "Copy Selected", KeyCode.C, ctrl: true);
        ShortcutManager.Register("GraphEditor/Paste", "Paste", KeyCode.V, ctrl: true);
        ShortcutManager.Register("GraphEditor/SelectAll", "Select All", KeyCode.A, ctrl: true);
        ShortcutManager.Register("GraphEditor/FrameSelection", "Frame Selection", KeyCode.F);
        ShortcutManager.Register("GraphEditor/Recenter", "Recenter View", KeyCode.Space);
        ShortcutManager.Register("GraphEditor/GroupSelection", "Group Selected", KeyCode.G, ctrl: true);
    }
}
