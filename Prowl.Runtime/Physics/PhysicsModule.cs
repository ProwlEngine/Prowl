// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Collections.Generic;

using Prowl.Echo;
using Prowl.Runtime;
using Prowl.Runtime.Diagnostics;
using Prowl.Runtime.Resources;
using Prowl.Vector;

[assembly: EngineModule(typeof(PhysicsModule))]

namespace Prowl.Runtime;

internal sealed class PhysicsModule : EngineModule
{
    internal static readonly FrameStat s_stat = FrameStats.Register("Physics", Color32.FromArgb(255, 0xf3, 0x77, 0x48));

    public override SceneModule CreateSceneModule(Scene scene) => new PhysicsWorld();

    public override void Initialize()
    {
        if (PlayerSettingsLoader.Read(PlayerSettingsFiles.Physics) is not { } settings) return;

        PhysicsWorld.Defaults = new PhysicsWorldSettings
        {
            Gravity = new Float3(settings.GetValue<float>("GravityX", 0), settings.GetValue<float>("GravityY", -9.81f), settings.GetValue<float>("GravityZ", 0)),
            SolverIterations = settings.GetValue<int>("SolverIterations", 12),
            RelaxIterations = settings.GetValue<int>("RelaxIterations", 4),
            Substep = settings.GetValue<int>("SubSteps", 3),
            AllowSleep = settings.GetValue<bool>("AllowSleep", true),
            UseMultithreading = settings.GetValue<bool>("UseMultithreading", true),
            AutoSyncTransforms = settings.GetValue<bool>("AutoSyncTransforms", true),
            EnhancedDeterminism = settings.GetValue<bool>("EnhancedDeterminism", false),
            ThreadModel = settings.TryGet("ThreadModel", out EchoObject? model) && model.IntValue == (int)PhysicsThreadModel.Persistent
                ? PhysicsThreadModel.Persistent : PhysicsThreadModel.Regular,
            EnableAuxiliaryContactPoints = settings.GetValue<bool>("EnableAuxiliaryContactPoints", true),
            PersistentContactManifold = settings.GetValue<bool>("PersistentContactManifold", true),
            SpeculativeRelaxationFactor = settings.GetValue<float>("SpeculativeRelaxationFactor", 0.9f),
        };

        // Settings load before the first scene, but worlds already made get them too.
        foreach (Scene world in Scene.All)
            world.Physics.ApplySettings(PhysicsWorld.Defaults);

        // Collision matrix (uint[] serializes as a compound holding an "array" list)
        if (settings.TryGet("CollisionMatrixRows", out EchoObject? cmProp) && cmProp.TryGet("array", out EchoObject? rows)
            && rows.TagType == EchoType.List)
        {
            uint[] packed = new uint[CollisionMatrix.LayerCount];
            int i = 0;
            foreach (EchoObject row in rows.List)
            {
                if (i >= packed.Length) break;
                packed[i++] = row.UIntValue;
            }

            CollisionMatrix.SetRows(packed);
        }
    }
}

public static class PhysicsExtensions
{
    extension(Scene scene)
    {
        /// <summary>This scene's physics simulation.</summary>
        public PhysicsWorld Physics => scene.GetModule<PhysicsWorld>();
    }

    extension(FrameStats)
    {
        public static FrameStat Physics => PhysicsModule.s_stat;
    }
}
