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

        ShortcutManager.Register("GraphEditor/Recenter", "Recenter View", KeyCode.Space);
        ShortcutManager.Register("GraphEditor/GroupSelection", "Group Selected", KeyCode.G, ctrl: true);
    }
}
