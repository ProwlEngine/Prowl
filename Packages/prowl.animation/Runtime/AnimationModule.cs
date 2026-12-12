// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Vector;

[assembly: EngineModule(typeof(AnimationModule))]

namespace Prowl.Runtime;

internal sealed class AnimationModule : EngineModule
{
    internal static readonly FrameStat s_stat = FrameStats.Register("Animation", Color32.FromArgb(255, 0xff, 0x70, 0xa6));

    private readonly AnimationModelImport _modelImport = new();

    // Also from the constructor, so a model imported before the engine starts still gets its clips
    public AnimationModule() => RuntimeImporters.AddModelExtension(_modelImport);

    public override void Initialize() => RuntimeImporters.AddModelExtension(_modelImport);

    public override void Shutdown() => RuntimeImporters.RemoveModelExtension(_modelImport);

    public override SceneModule CreateSceneModule(Scene scene) => new SceneAnimation();
}

public static class AnimationExtensions
{
    extension(Scene scene)
    {
        /// <summary>Every animator in the scene, advanced once per frame in its own phase.</summary>
        public SceneAnimation Animation => scene.GetModule<SceneAnimation>();
    }

    extension(FrameStats)
    {
        public static FrameStat Animation => AnimationModule.s_stat;
    }
}
