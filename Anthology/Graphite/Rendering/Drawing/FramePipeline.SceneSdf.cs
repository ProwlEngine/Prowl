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
        if (sdf.WorkCount == 0 || sdf.Distance == null || sdf.Ids == null)
            return;

        _sceneSdfBuild ??= SceneSdfProgram();
        _graph.AddPass("Graphite.SceneSdf", (Frame: this, Sdf: sdf), static (builder, s) =>
        {
            foreach (DeviceBuffer buffer in (ReadOnlySpan<DeviceBuffer>)[s.Sdf.Instances.Buffer, s.Sdf.Work.Buffer, s.Sdf.Candidates.Buffer])
                builder.Read(s.Frame._graph.Import(buffer), BufferAccess.ShaderRead);
            builder.Write(s.Frame._graph.Import(s.Sdf.Distance!), TextureState.Storage);
            builder.Write(s.Frame._graph.Import(s.Sdf.Ids!), TextureState.Storage);
        }, static (context, s) =>
        {
            CommandBuffer cmd = context.Command;
            PropertySet properties = s.Frame._sceneSdfProperties;
            cmd.SetComputeShader(s.Frame._sceneSdfBuild!);
            cmd.SetDescriptorTable(GraphiteBindings.FrameSet, s.Frame.Resources.TextureTable);
            properties.SetBuffer(s_sdfInstances, s.Sdf.Instances.Buffer);
            properties.SetBuffer(s_sdfWork, s.Sdf.Work.Buffer);
            properties.SetBuffer(s_sdfCandidates, s.Sdf.Candidates.Buffer);
            properties.SetTexture(s_sdfDistance, s.Sdf.Distance!);
            properties.SetTexture(s_sdfIds, s.Sdf.Ids!);
            properties.SetSampler(s_sdfSampler, s.Frame.Resources.LinearClamp);
            properties.SetInt(s_sdfResolution, s.Sdf.Resolution);
            properties.SetFloat(s_sdfBand, WorldSdf.Band);
            cmd.SetProperties(properties);
            int work = s.Sdf.WorkCount;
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
