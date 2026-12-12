// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.GUI.Designs;

[assembly: EngineModule(typeof(UIModule))]

namespace Prowl.Runtime.GUI.Designs;

internal sealed class UIModule : EngineModule
{
    /// <summary>The breakpoints designed screens style against.</summary>
    public override void Initialize()
    {
        if (PlayerSettingsLoader.Read(PlayerSettingsFiles.UI) is { } settings
            && settings.TryGet("Breakpoints", out EchoObject? breakpoints)
            && Serializer.Deserialize<List<NamedBreakpoint>>(breakpoints) is { } list)
            ScreenBreakpoints.All = list;
    }
}
