// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.Resources;

[assembly: Prowl.Runtime.EngineModule(typeof(Prowl.Runtime.Video.VideoModule))]

namespace Prowl.Runtime.Video;

internal sealed class VideoModule : EngineModule
{
    private readonly VideoRuntimeImporter _importer = new();

    public override void Initialize() => RuntimeImporters.Register(_importer);

    public override void Shutdown() => RuntimeImporters.Unregister(_importer);
}

/// <summary>Videos, read as they play when they are files on disk and held in memory otherwise.</summary>
internal sealed class VideoRuntimeImporter : RuntimeImporter
{
    public override IReadOnlyList<string> Extensions { get; } = [".webm"];

    public override Type AssetType => typeof(VideoClip);

    public override void Import(RuntimeImportContext context)
        => context.SetMain(context.LocalPath is { } path ? new VideoClip(path) : new VideoClip(context.ReadAllBytes()));
}
