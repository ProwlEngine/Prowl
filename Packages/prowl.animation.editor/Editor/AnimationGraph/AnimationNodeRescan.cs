// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core;
using Prowl.Runtime;

namespace Prowl.Editor.GUI.AnimationGraph;

internal static class AnimationNodeRescan
{
    // Node types can come from any script assembly, so every reload looks for them again
    [InitializeOnLoad]
    private static void Reset() => AnimationNodeRegistry.Reset();
}
