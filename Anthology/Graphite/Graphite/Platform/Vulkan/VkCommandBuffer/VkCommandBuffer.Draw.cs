using System;
using System.Collections.Generic;

using Silk.NET.Vulkan;

using VkBufferHandle = Silk.NET.Vulkan.Buffer;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkCommandBuffer
{
    private IVertexSource? _vbCacheSource;
    private VkGraphicsProgram? _vbCacheProgram;
    private int _vbCacheCount;
    private uint _vbCacheVersion;
    private VertexBinding[] _vbCacheBindings = Array.Empty<VertexBinding>();

    private VkBufferHandle _ibCacheBuffer;
    private IndexFormat _ibCacheFormat;
    private bool _ibCacheValid;

    private protected override void DrawCore(uint vertexCount, uint instanceCount, uint vertexStart, uint instanceStart)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        _gd._vk.CmdDraw(_cb, vertexCount, instanceCount, vertexStart, instanceStart);
    }

    private protected override void DrawIndexedCore(uint indexCount, uint instanceCount, uint indexStart, int vertexOffset, uint instanceStart)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        BindIndexBufferFromSource();
        _gd._vk.CmdDrawIndexed(_cb, indexCount, instanceCount, indexStart, vertexOffset, instanceStart);
    }

    private protected override void DrawIndirectCore(DeviceBuffer indirectBuffer, uint offset, uint drawCount, uint stride)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        VkBuffer vkBuffer = ResolveIndirectBuffer(indirectBuffer);
        _gd._vk.CmdDrawIndirect(_cb, vkBuffer.DeviceBuffer, offset, drawCount, stride);
    }

    private protected override void DrawIndexedIndirectCore(DeviceBuffer indirectBuffer, uint offset, uint drawCount, uint stride)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        BindIndexBufferFromSource();
        VkBuffer vkBuffer = ResolveIndirectBuffer(indirectBuffer);
        _gd._vk.CmdDrawIndexedIndirect(_cb, vkBuffer.DeviceBuffer, offset, drawCount, stride);
    }

    private protected override void DrawIndirectCountCore(DeviceBuffer indirectBuffer, uint offset, DeviceBuffer countBuffer, uint countOffset, uint maxDrawCount, uint stride)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        _gd._vk.CmdDrawIndirectCount(_cb, ResolveIndirectBuffer(indirectBuffer).DeviceBuffer, offset, ResolveIndirectBuffer(countBuffer).DeviceBuffer, countOffset, maxDrawCount, stride);
    }

    private protected override void DrawIndexedIndirectCountCore(DeviceBuffer indirectBuffer, uint offset, DeviceBuffer countBuffer, uint countOffset, uint maxDrawCount, uint stride)
    {
        PreDrawCommand();
        BindVertexBuffersFromSource();
        BindIndexBufferFromSource();
        _gd._vk.CmdDrawIndexedIndirectCount(_cb, ResolveIndirectBuffer(indirectBuffer).DeviceBuffer, offset, ResolveIndirectBuffer(countBuffer).DeviceBuffer, countOffset, maxDrawCount, stride);
    }

    private protected override void DispatchCore(uint groupCountX, uint groupCountY, uint groupCountZ)
    {
        PreDispatchCommand();
        _gd._vk.CmdDispatch(_cb, groupCountX, groupCountY, groupCountZ);
        EndTemporaryStorage();
    }

    private protected override void ComputeBarrierCore()
    {
        EnsureNoRenderPass();
        MemoryBarrier barrier = new()
        {
            SType = StructureType.MemoryBarrier,
            SrcAccessMask = AccessFlags.ShaderWriteBit,
            DstAccessMask = AccessFlags.ShaderReadBit | AccessFlags.ShaderWriteBit | AccessFlags.IndirectCommandReadBit,
        };
        _gd._vk.CmdPipelineBarrier(_cb, PipelineStageFlags.ComputeShaderBit, PipelineStageFlags.ComputeShaderBit | PipelineStageFlags.DrawIndirectBit, 0, 1, in barrier, 0, null, 0, null);
    }

    private protected override void DispatchIndirectCore(DeviceBuffer indirectBuffer, uint offset)
    {
        PreDispatchCommand();
        VkBuffer vkBuffer = ResolveIndirectBuffer(indirectBuffer);
        _gd._vk.CmdDispatchIndirect(_cb, vkBuffer.DeviceBuffer, offset);
        EndTemporaryStorage();
    }

    private static VkBuffer ResolveIndirectBuffer(DeviceBuffer indirectBuffer)
    {
        VkBuffer vkBuffer = Util.AssertSubtype<DeviceBuffer, VkBuffer>(indirectBuffer);
        return vkBuffer;
    }

    private void MarkStorageWrites(ShaderProgram program)
    {
        foreach ((PropertyID name, ResourceKind kind) in program.StorageWriteElements)
        {
            if (!_activeProperties.Entries.TryGetValue(name, out PropertyEntry? entry))
                continue;

            if (kind == ResourceKind.StructuredBufferReadWrite)
                entry.Buffer?.Buffer.MarkContentChanged();
            else
                (entry.TextureView?.Target ?? entry.Texture)?.MarkContentChanged();
        }
    }

    private void PreDrawCommand()
    {
        MarkStorageWrites(_currentShaderProgram);

        // Resolve + transition property textures (must precede the render pass) and prepare descriptor
        // sets. Returns false when nothing changed since the last draw and the sets are still bound.
        bool needBind = _descriptorBinder.Prepare(
            _currentShaderProgram,
            reportProgram: _currentShaderProgram,
            isGraphics: true);

        EnsureRenderPassActive();
        ResolveAndBindGraphicsPipeline();

        if (needBind)
            _descriptorBinder.EmitBind(_currentShaderProgram.PipelineLayout, PipelineBindPoint.Graphics);

        PushConstants(_currentShaderProgram, _currentShaderProgram.PipelineLayout, ref _pushedGraphics, ref _pushedGraphicsVersion);
    }

    private void PreDispatchCommand()
    {
        EnsureNoRenderPass();
        MarkStorageWrites(_currentComputeProgram);

        bool needBind = _descriptorBinder.Prepare(
            _currentComputeProgram,
            reportProgram: _currentComputeProgram,
            isGraphics: false);

        if (needBind)
            _descriptorBinder.EmitBind(_currentComputeProgram._pipelineLayout, PipelineBindPoint.Compute);

        PushConstants(_currentComputeProgram, _currentComputeProgram._pipelineLayout, ref _pushedCompute, ref _pushedComputeVersion);
    }

    // Pushes the whole block when the program or the data changed since the last push for this bind point.
    private void PushConstants(ShaderProgram program, PipelineLayout layout, ref ShaderProgram? pushed, ref uint pushedVersion)
    {
        PushConstantRange range = program.PushConstants;
        if (range.SizeInBytes == 0 || (ReferenceEquals(pushed, program) && pushedVersion == _pushConstantVersion))
            return;

        fixed (byte* data = _pushConstants)
            _gd._vk.CmdPushConstants(_cb, layout, VkFormats.ToVkShaderStages(range.Stages), 0, range.SizeInBytes, data);

        pushed = program;
        pushedVersion = _pushConstantVersion;
    }

    private void ResolveAndBindGraphicsPipeline()
    {
        PrimitiveTopology srcTopology = _currentVertexSource!.Topology;

        if (_hasResolvedPipeline && _resolvedTopology == srcTopology) return;

        VkPipelineCacheKey key = new(_framebufferOutputs!.Value, srcTopology);

        // A program whose pipeline is still building draws with its stand in's, which shares its layouts
        VkGraphicsProgram program = _currentShaderProgram;
        if (program.StandIn is VkGraphicsProgram standIn && !program.TryGetPipeline(in key, out _currentResolvedPipeline))
        {
            program.BuildInBackground(key);
            _currentResolvedPipeline = standIn.GetOrAddPipeline(in key);
        }
        else
        {
            _currentResolvedPipeline = program.GetOrAddPipeline(in key);
        }
        _resolvedTopology = srcTopology;
        _hasResolvedPipeline = true;

        _gd._vk.CmdBindPipeline(_cb, PipelineBindPoint.Graphics, _currentResolvedPipeline.Pipeline);
        ReportPipelineBind(_currentShaderProgram, _currentResolvedPipeline.Id, isCompute: false, key.Outputs, srcTopology);
    }

    private void BindVertexBuffersFromSource()
    {
        VkGraphicsProgram program = _currentShaderProgram;
        IReadOnlyList<VertexLayoutDescription> layouts = program.VertexLayouts;
        int count = layouts.Count;

        if (count == 0) return;

        IVertexSource source = _currentVertexSource!;

        // Same source + program as last draw: reuse the resolved bindings, skip re-resolving and rebinding.
        uint sourceVersion = source is VertexSource versioned ? versioned.Version : 0;
        if (_vbCacheSource == source && _vbCacheProgram == program && _vbCacheCount == count && _vbCacheVersion == sourceVersion)
        {
            ReportVertexBindings(layouts, _vbCacheBindings, count);
            return;
        }

        Util.EnsureArrayMinimumSize(ref _vbCacheBindings, (uint)count);

        VkBufferHandle* buffers = stackalloc VkBufferHandle[count];
        ulong* offsets = stackalloc ulong[count];

        for (int slot = 0; slot < count; slot++)
        {
            VertexLayoutDescription layout = layouts[slot];
            source.ResolveSlot((uint)slot, in layout, out VertexBinding binding);
            CheckVertexBindingUsage(in binding, (uint)slot);

            VkBuffer vkBuffer = Util.AssertSubtype<DeviceBuffer, VkBuffer>(binding.Buffer);
            buffers[slot] = vkBuffer.DeviceBuffer;
            offsets[slot] = binding.Offset;


            _vbCacheBindings[slot] = binding;
        }

        _gd._vk.CmdBindVertexBuffers(_cb, 0u, (uint)count, buffers, offsets);

        _vbCacheSource = source;
        _vbCacheProgram = program;
        _vbCacheCount = count;
        _vbCacheVersion = sourceVersion;
        ReportVertexBindings(layouts, _vbCacheBindings, count);
    }

    private void BindIndexBufferFromSource()
    {
        bool has = _currentVertexSource!.TryGetIndexBuffer(out DeviceBuffer ib, out IndexFormat fmt, out uint indexCount);
        DrawIndexed_CheckIndexBufferResolved(has);
        CheckIndexBufferUsage(ib);

        VkBuffer vkBuffer = Util.AssertSubtype<DeviceBuffer, VkBuffer>(ib);

        ReportIndexBinding(ib, fmt, indexCount);
        VkBufferHandle nativeBuffer = vkBuffer.DeviceBuffer;
        if (_ibCacheValid && _ibCacheBuffer.Handle == nativeBuffer.Handle && _ibCacheFormat == fmt)
            return;

        _gd._vk.CmdBindIndexBuffer(_cb, nativeBuffer, 0, VkFormats.ToVkIndexFormat(fmt));

        _ibCacheBuffer = nativeBuffer;
        _ibCacheFormat = fmt;
        _ibCacheValid = true;
    }
}
