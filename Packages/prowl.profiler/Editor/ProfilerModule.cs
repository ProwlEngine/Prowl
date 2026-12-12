// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Core.Diagnostics;
using Prowl.Profiler;
using Prowl.Runtime;

[assembly: EngineModule(typeof(ProfilerModule))]

namespace Prowl.Profiler;

/// <summary>Graphics.FrameProfilers is static and outlives hot reload, so it is unset before this assembly unloads.</summary>
public sealed class ProfilerModule : EngineModule
{
    public override void Shutdown() => RenderProfilerSource.Detach();
}
