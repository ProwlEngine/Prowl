// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Vector;

[assembly: EngineModule(typeof(NavigationModule))]

namespace Prowl.Runtime;

internal sealed class NavigationModule : EngineModule
{
    internal static readonly FrameStat s_stat = FrameStats.Register("Navigation", Color32.FromArgb(255, 0x73, 0x8d, 0x45));

    public override SceneModule CreateSceneModule(Scene scene) => new NavMeshWorld();

    /// <summary>The navigation tables and world settings, which a navmesh world reads as its surfaces and agents register.</summary>
    public override void Initialize()
    {
        if (PlayerSettingsLoader.Read(PlayerSettingsFiles.Navigation) is not { } settings) return;

        List<string>? names = settings.TryGet("AreaNames", out EchoObject? namesProp) ? Serializer.Deserialize<List<string>>(namesProp) : null;
        List<float>? costs = settings.TryGet("AreaCosts", out EchoObject? costsProp) ? Serializer.Deserialize<List<float>>(costsProp) : null;
        if (names?.Count > 0 || costs?.Count > 0)
            NavMeshAreas.ApplyTable(names ?? [], costs ?? []);

        if (settings.TryGet("AgentTypes", out EchoObject? typesProp)
            && Serializer.Deserialize<List<NavMeshAgentType>>(typesProp) is { Count: > 0 } types)
            NavMeshAgentTypes.ApplyTable(types);

        if (settings.TryGet("World", out EchoObject? worldProp)
            && Serializer.Deserialize<NavMeshWorldSettings>(worldProp) is { } world)
            NavMeshWorld.ApplyProjectSettings(world);
    }
}

public static class NavigationExtensions
{
    extension(Scene scene)
    {
        /// <summary>This scene's navigation state (registered navmeshes, queries, crowd).</summary>
        public NavMeshWorld Navigation => scene.GetModule<NavMeshWorld>();
    }

    extension(FrameStats)
    {
        public static FrameStat Navigation => NavigationModule.s_stat;
    }
}
