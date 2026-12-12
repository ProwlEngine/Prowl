// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using Prowl.Graphite;
using Prowl.Runtime;
using Prowl.Runtime.ParticleSystem;
using Prowl.Runtime.Resources;

[assembly: EngineModule(typeof(ParticlesModule))]

namespace Prowl.Runtime.ParticleSystem;

/// <summary>The default particle assets, by the GUIDs they have always had.</summary>
public static class ParticleDefaults
{
    public static readonly Guid Shader = BuiltInAssets.DeterministicGuid("$Default:Shader/Particle");
    public static readonly Guid Material = BuiltInAssets.DeterministicGuid("$Default:Material/Particle");
}

public sealed class ParticlesModule : EngineModule
{
    private readonly List<DeviceBuffer> _fallbackBuffers = [];
    private object? _fallbackFor;

    public override void Initialize()
    {
        BuiltInAssets.Register<Shader>("Shader", "Particle", typeof(ParticlesModule).Assembly, "Shaders/Particle.shader");
        BuiltInAssets.Register<Material>("Material", "Particle", typeof(ParticlesModule).Assembly, "Particle.mat");
        EnsureFallbackBuffers();
    }

    // The renderer exists before modules start, so Initialize makes them. BeginFrame covers a renderer made after.
    public override void BeginFrame() => EnsureFallbackBuffers();

    private void EnsureFallbackBuffers()
    {
        if (Graphics.Renderer is not { } renderer || ReferenceEquals(renderer, _fallbackFor)) return;
        ReleaseFallbackBuffers();
        _fallbackFor = renderer;
        foreach ((string name, uint size) in (ReadOnlySpan<(string, uint)>)[("ProwlParticleRecords", 96u), ("ProwlParticleOrder", 16u)])
        {
            DeviceBuffer buffer = Graphics.Device!.ResourceFactory.CreateBuffer(new BufferDescription(size, BufferUsage.StructuredBufferReadOnly));
            buffer.Name = name;
            renderer.Globals.SetBuffer(name, buffer);
            _fallbackBuffers.Add(buffer);
        }
    }

    public override void Shutdown() => ReleaseFallbackBuffers();

    private void ReleaseFallbackBuffers()
    {
        if (Graphics.Renderer is { } renderer && ReferenceEquals(renderer, _fallbackFor))
        {
            renderer.Globals.SetBuffer("ProwlParticleRecords", null);
            renderer.Globals.SetBuffer("ProwlParticleOrder", null);
        }
        foreach (DeviceBuffer buffer in _fallbackBuffers) Graphics.DeferDispose(buffer);
        _fallbackBuffers.Clear();
        _fallbackFor = null;
    }
}
