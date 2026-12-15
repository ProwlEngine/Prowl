using System;
using System.Runtime.CompilerServices;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkCommandBuffer : CommandBuffer
{
    private readonly VkGraphicsDevice _gd;
    private CommandPool _pool;
    private Silk.NET.Vulkan.CommandBuffer _cb;

    internal bool IsRecording => _commandBufferBegun;

    private bool _commandBufferBegun;
    private readonly System.Collections.Generic.List<VkBuffer> _stagingBuffers = [];
    private string? _lastNamed;

    private readonly VkDescriptorBinder _descriptorBinder;

    private GpuQueries _pendingQueries;

    public CommandPool CommandPool => _pool;
    public Silk.NET.Vulkan.CommandBuffer CommandBuffer => _cb;


    public VkCommandBuffer(VkGraphicsDevice gd, CommandPool pool)
        : base(gd)
    {
        _gd = gd;
        _pool = pool;
        _descriptorBinder = new VkDescriptorBinder(this, gd);

        Constructor_RecordAllocation();
    }

    internal System.Collections.Generic.IReadOnlyList<VkSwapchain> UsedSwapchains => _usedSwapchains;

    internal override void Begin()
    {
        if (_commandBufferBegun)
        {
            throw new RenderException(
                "CommandBuffer must be in its initial state, or End() must have been called, for Begin() to be valid to call.");
        }
        _usedSwapchains.Clear();
        HasEnded = false;
        if (_cb.Handle == 0)
        {
            _cb = _gd.AllocatePrimaryCommandBuffer(_pool);
            _lastNamed = null;
        }
        SetDebugNameIfChanged(Name);

        CommandBufferBeginInfo beginInfo = new()
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit
        };
        _gd._vk.BeginCommandBuffer(_cb, in beginInfo);
        _commandBufferBegun = true;
        _pendingQueries = _gd.BeginQueries(_cb, Profilers.GpuStats != null, Timer != null);

        ClearCachedState();
        ClearGraphicsState();

        // A fresh recording binds into a fresh execution: previously-resolved descriptor sets and
        // transient UBO ranges belong to the prior execution and must not be reused.
        _descriptorBinder.ClearForNewRecording();
    }

    internal override void End()
    {
        if (!_commandBufferBegun)
        {
            throw new RenderException("CommandBuffer must have been started before End() may be called.");
        }

        _commandBufferBegun = false;
        HasEnded = true;

        if (!_currentFramebufferEverActive && _currentFramebuffer != null)
        {
            BeginCurrentRenderPass();
        }

        if (_activeRenderPass.Handle != default)
        {
            EndCurrentRenderPass();
        }

        _gd.EndQueries(_cb, in _pendingQueries);
        _gd._vk.EndCommandBuffer(_cb);
    }

    internal GpuQueries TakePendingQueries()
    {
        GpuQueries queries = _pendingQueries;
        _pendingQueries = default;
        return queries;
    }

    internal void SetPool(CommandPool pool, Silk.NET.Vulkan.CommandBuffer cb)
    {
        _lastNamed = null;
        _pool = pool;
        _cb = cb;
    }

    internal void ResetForReuse()
    {
        _commandBufferBegun = false;
        HasEnded = false;
        Timer = null;
        ReleaseStagingBuffers(returnToPool: true);
    }

    private VkBuffer GetFilledStagingBuffer(IntPtr source, uint sizeInBytes)
    {
        VkBuffer staging = _gd.RentStagingBuffer(sizeInBytes);
        Unsafe.CopyBlock((byte*)staging.Memory.BlockMappedPointer, source.ToPointer(), sizeInBytes);
        _stagingBuffers.Add(staging);
        return staging;
    }

    private void ReleaseStagingBuffers(bool returnToPool)
    {
        foreach (VkBuffer buffer in _stagingBuffers)
        {
            if (returnToPool)
                _gd.ReturnStagingBuffer(buffer);
            else
                buffer.Dispose();
        }
        _stagingBuffers.Clear();
    }

    private protected override void NameChanged(string name) => SetDebugNameIfChanged(name);

    private void SetDebugNameIfChanged(string name)
    {
        if (_cb.Handle == 0 || name.Length == 0 || string.Equals(_lastNamed, name, StringComparison.Ordinal))
            return;

        _gd.SetResourceName(this, name);
        _lastNamed = name;
    }

    private protected override void DisposeCore()
    {
        // A disposed command buffer may still be in flight, so buffers retire via VkBuffer.Dispose rather than pooling immediately.
        ReleaseStagingBuffers(returnToPool: false);
        DisposeCore_RecordFree();
    }
}
