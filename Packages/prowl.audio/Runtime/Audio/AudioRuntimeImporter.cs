// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Runtime.Resources;

namespace Prowl.Runtime.Audio;

/// <summary>Sounds, decoded from the file's bytes.</summary>
internal sealed class AudioRuntimeImporter : RuntimeImporter
{
    public override IReadOnlyList<string> Extensions { get; } = [".wav", ".mp3", ".flac", ".ogg"];

    public override Type AssetType => typeof(AudioClip);

    public override void Import(RuntimeImportContext context) => context.SetMain(new AudioClip(context.ReadAllBytes()));
}
