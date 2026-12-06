using System;
using System.Collections.Generic;

namespace Prowl.Graphite.Rendering;

internal sealed partial class FramePipeline
{
    private static readonly PropertyID s_sdfInstances = "SceneSdf_Instances", s_sdfWork = "SceneSdf_Works", s_sdfCandidates = "SceneSdf_Candidates",
        s_sdfDistance = "SceneSdf_Distance", s_sdfIds = "SceneSdf_Ids", s_sdfSampler = "SceneSdf_Sampler", s_sdfResolution = "_Resolution", s_sdfBand = "_Band";

    private ComputeProgram? _sceneSdfBuild;
    private readonly PropertySet _sceneSdfProperties = new();

    // Each world's scene SDF finds what changed and queues its uploads, before the frame's uploads are fenced
    private void PrepareSceneSdf()
    {
        foreach (WorldFrame world in _frameWorlds)
            world.World.Sdf.Update(world.World.Render, world.World.Lighting.Resources, _uploader, _retired);
    }

    /// <summary>Rebuilds the bricks of the world's scene SDF that changed, a thread group a brick.</summary>
    internal void AddSceneSdf(WorldFrame world)
    {
        WorldSdf sdf = world.World.Sdf;
        if (sdf.WorkCount == 0 || sdf.Distance is not { } distance || sdf.Ids is not { } ids)
            return;

        ComputeProgram program = _sceneSdfBuild ??= SceneSdfProgram();
        int work = sdf.WorkCount;
        _graph.AddPass("Graphite.SceneSdf", builder =>
        {
            foreach (DeviceBuffer buffer in (ReadOnlySpan<DeviceBuffer>)[sdf.Instances.Buffer, sdf.Work.Buffer, sdf.Candidates.Buffer])
                builder.Read(_graph.Import(buffer), BufferAccess.ShaderRead);
            builder.Write(_graph.Import(distance), TextureState.Storage);
            builder.Write(_graph.Import(ids), TextureState.Storage);
        }, context =>
        {
            CommandBuffer cmd = context.Command;
            cmd.SetComputeShader(program);
            cmd.SetDescriptorTable(GraphiteBindings.FrameSet, Resources.TextureTable);
            _sceneSdfProperties.SetBuffer(s_sdfInstances, sdf.Instances.Buffer);
            _sceneSdfProperties.SetBuffer(s_sdfWork, sdf.Work.Buffer);
            _sceneSdfProperties.SetBuffer(s_sdfCandidates, sdf.Candidates.Buffer);
            _sceneSdfProperties.SetTexture(s_sdfDistance, distance);
            _sceneSdfProperties.SetTexture(s_sdfIds, ids);
            _sceneSdfProperties.SetSampler(s_sdfSampler, Resources.LinearClamp);
            _sceneSdfProperties.SetInt(s_sdfResolution, sdf.Resolution);
            _sceneSdfProperties.SetFloat(s_sdfBand, WorldSdf.Band);
            cmd.SetProperties(_sceneSdfProperties);
            int x = Math.Min(work, 65535);
            cmd.Dispatch((uint)x, (uint)((work + x - 1) / x), 1);
        });
    }

    // Reads the meshes' fields through the frame's texture table, its own buffers in the user set
    private ComputeProgram SceneSdfProgram()
    {
        ComputeDescription description = InternalShaders.FilePass("Internal/SceneSdfBuild.glsl").Variants(_compiler, _device.BackendType).RequireCompute();
        List<ResourceLayoutElementDescription> user = [];
        foreach (ResourceLayoutDescription layout in description.ResourceLayouts ?? [])
            if (layout.Set == GraphiteBindings.UserSet)
                user.AddRange(layout.Elements);
        description.ResourceLayouts = [ProgramCache.FrameLayout, new ResourceLayoutDescription(GraphiteBindings.ViewSet, []),
            new ResourceLayoutDescription(GraphiteBindings.PassSet, []), new ResourceLayoutDescription(GraphiteBindings.UserSet, [.. user])];
        ComputeProgram program = _device.ResourceFactory.CreateComputeProgram(description);
        program.Name = "Graphite.SceneSdfBuild";
        return program;
    }
}
