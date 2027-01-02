// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Colliders;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;

[assembly: EngineModule(typeof(AutoCollidersModule))]

namespace Prowl.Editor.Colliders;

internal sealed class AutoCollidersModule : EngineModule
{
    private readonly ColliderModelImport _modelImport = new();

    // Also from the constructor, so a model imported before the engine starts still gets its colliders
    public AutoCollidersModule() => RuntimeImporters.AddModelExtension(_modelImport);

    public override void Initialize() => RuntimeImporters.AddModelExtension(_modelImport);

    public override void Shutdown() => RuntimeImporters.RemoveModelExtension(_modelImport);
}
