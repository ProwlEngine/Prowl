// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;
using System.Reflection;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Resources;
using Prowl.Runtime.GUI.Designs;

[assembly: EngineModule(typeof(UIModule))]

namespace Prowl.Runtime.GUI.Designs;

internal sealed class UIModule : EngineModule
{
    /// <summary>Registers the surface shaders, and the breakpoints designed screens style against.</summary>
    public override void Initialize()
    {
        Assembly assembly = typeof(UIModule).Assembly;
        BuiltInShaders.AddIncludeRoot("Prowl/", assembly, "Shaders");
        BuiltInAssets.Register<Shader>("Shader", "PaperSurface", assembly, "Shaders/PaperSurface.shader");
        BuiltInAssets.Register<Shader>("Shader", "PaperSurfaceBlur", assembly, "Shaders/PaperSurfaceBlur.shader");

        if (PlayerSettingsLoader.Read(PlayerSettingsFiles.UI) is { } settings
            && settings.TryGet("Breakpoints", out EchoObject? breakpoints)
            && Serializer.Deserialize<List<NamedBreakpoint>>(breakpoints) is { } list)
            ScreenBreakpoints.All = list;
    }

    public override void Shutdown() => PaperSurface.Unhook();
}
