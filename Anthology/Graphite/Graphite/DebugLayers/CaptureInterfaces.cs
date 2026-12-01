using System;

using Prowl.Vector;

namespace Prowl.Graphite.Debugging;

/// <summary>
/// Graph level capture tap, called synchronously on the thread executing the graph, outside any render pass.
/// Spans are reused buffers and only valid for the duration of the call.
/// </summary>
public interface ICaptureProfiler : IProfiler
{
    void DescribeGroup(in GroupCaptureInfo group);

    void OnPassEnd(in PassInfo pass, ReadOnlySpan<PassReference> references, ICaptureContext capture);
}

/// <summary>Services a hook can request during a callback. Only valid for the duration of <see cref="ICaptureProfiler.OnPassEnd"/>.</summary>
public interface ICaptureContext
{
    /// <summary>Records a copy of the whole resource into a new staging buffer owned by the caller. Throws for an instance target backing.</summary>
    CaptureCopy Copy(in PassReference reference, CopyPlacement placement);
}

/// <summary>Observes the commands recorded into each pass command buffer.</summary>
public interface ICommandStreamProfiler : IProfiler
{
    /// <summary>Returns the sink for this pass's commands, or null to skip them.</summary>
    IPassCommandSink? BeginPassCommands(in PassInfo pass);
}

/// <summary>
/// Receives every command of one pass in order, then <see cref="End"/>. Spans and in-pass update bytes are only valid for the duration of the call.
/// </summary>
public interface IPassCommandSink
{
    void End();

    void SetFramebuffer(in FramebufferInfo framebuffer, in TargetLoadStoreOps ops);

    void ClearColorTarget(uint index, Color color);

    void ClearDepthStencil(float depth, byte stencil);

    void SetPipeline(in PipelineBindInfo pipeline);

    void SetViewport(in Viewport viewport);

    void SetScissor(uint x, uint y, uint width, uint height);

    void SetStencilReference(uint reference);

    void SetBlendConstants(Color constants);

    void BindVertexBuffers(ReadOnlySpan<VertexBindingUse> bindings);

    void BindIndexBuffer(in IndexBindingUse binding);

    void SetProperties(ReadOnlySpan<PropertyState> properties);

    void SetPushConstants(uint offset, ReadOnlySpan<byte> data);

    void SetDescriptorTable(uint set, ReadOnlySpan<ResourceLayoutElementDescription> layout, ReadOnlySpan<DescriptorTableEntryState> entries);

    void Draw(uint vertexCount, uint instanceCount, uint firstVertex, uint firstInstance);

    void DrawIndexed(uint indexCount, uint instanceCount, uint firstIndex, int vertexOffset, uint firstInstance);

    void DrawIndirect(in ResourceVersion buffer, uint offset, uint drawCount, uint stride);

    void DrawIndexedIndirect(in ResourceVersion buffer, uint offset, uint drawCount, uint stride);

    void DrawIndirectCount(in ResourceVersion buffer, uint offset, in ResourceVersion countBuffer, uint countOffset, uint maxDrawCount, uint stride);

    void DrawIndexedIndirectCount(in ResourceVersion buffer, uint offset, in ResourceVersion countBuffer, uint countOffset, uint maxDrawCount, uint stride);

    void Dispatch(uint groupCountX, uint groupCountY, uint groupCountZ);

    void DispatchIndirect(in ResourceVersion buffer, uint offset);

    void ComputeBarrier();

    void UpdateBuffer(in ResourceVersion after, uint offset, ReadOnlySpan<byte> data);

    void UpdateTexture(in ResourceVersion after, in TextureRegion region, ReadOnlySpan<byte> data);

    void CopyBuffer(in ResourceVersion source, uint sourceOffset, in ResourceVersion destinationAfter, uint destinationOffset, uint sizeInBytes);

    void CopyTexture(in ResourceVersion source, in TextureRegion sourceRegion, in ResourceVersion destinationAfter, in TextureRegion destinationRegion, uint layerCount);

    void BlitTexture(in ResourceVersion source, in ResourceVersion destinationAfter, ReadOnlySpan<TextureBlit> regions);

    void CopyTextureToBuffer(in ResourceVersion source, in TextureRegion region, in ResourceVersion destinationAfter, uint destinationOffset);

    void CopyBufferToTexture(in ResourceVersion source, uint sourceOffset, in ResourceVersion destinationAfter, in TextureRegion region);

    void ResolveTexture(in ResourceVersion source, in ResourceVersion destinationAfter);

    void GenerateMips(in ResourceVersion textureAfter);

    void PushMarker(string name, object? meta);

    void PopMarker();
}
