using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkGraphicsDevice
{
    private struct SlotState
    {
        public ulong FinalSerial;
        public VkUniformArena UniformArena;
        public CommandPool Pool;
        public List<VkCommandBuffer> Wrappers;
        public int WrappersInUse;
        public List<VkCommandBuffer> QueuedCommandBuffers;
        public ulong CurrentExecutionId;
    }

    private const uint MinStagingBufferSize = 256;
    private const uint MaxPooledStagingBufferSize = 4 * 1024 * 1024;
    private const ulong MaxStagingPoolBytes = 32 * 1024 * 1024;
    private const int MaxStagingPoolEntries = 128;

    private SlotState[] _slots = null!;
    private readonly List<VkBuffer> _transientFreePool = [];
    private readonly object _transientFreePoolLock = new();
    private readonly List<VkBuffer> _stagingFreePool = [];
    private readonly object _stagingFreePoolLock = new();
    private ulong _stagingPoolBytes;
    private int _allocatedStagingBufferCount;

    /// <summary>Test hook: total staging buffers ever allocated for uploads.</summary>
    internal int AllocatedStagingBufferCount => Volatile.Read(ref _allocatedStagingBufferCount);

    private void InitializeSlots()
    {
        _slots = new SlotState[_maxExecutingTasks];
        for (uint i = 0; i < _maxExecutingTasks; i++)
        {
            VkBuffer primary = new(this, new BufferDescription(_transientInitialSize,
                BufferUsage.Dynamic | BufferUsage.UniformBuffer))
            {
                Name = $"TransientPrimary[{i}]"
            };

            _slots[i] = new SlotState
            {
                UniformArena = new VkUniformArena(this, primary),
                Pool = CreateCommandPool($"Slot[{i}]"),
                Wrappers = [],
                QueuedCommandBuffers = [],
                CurrentExecutionId = 0,
            };
        }
    }

    private protected override ExecutionTask BeginExecutionCore(ulong executionId, uint ringSlot)
    {
        ref SlotState slot = ref _slots[ringSlot];

        PollSubmissions();
        Volatile.Write(ref slot.FinalSerial, 0);

        List<VkBuffer> overflow = slot.UniformArena.OverflowBuffers;
        if (overflow.Count > 0)
        {
            lock (_transientFreePoolLock)
            {
                _transientFreePool.AddRange(overflow);
            }
            overflow.Clear();
        }
        slot.UniformArena.BeginExecution();

        ResetCommandPool(slot.Pool);
        lock (slot.Wrappers)
        {
            for (int i = 0; i < slot.WrappersInUse; i++)
                slot.Wrappers[i].ResetForReuse();
            slot.WrappersInUse = 0;
        }

        _descriptorSetCaches.SweepAll(executionId, Math.Max(_maxExecutingTasks, VkDescriptorSetCache.MinRetention));

        slot.CurrentExecutionId = executionId;

        return new VkExecutionTask(this, executionId, ringSlot,
            slot.UniformArena, slot.QueuedCommandBuffers);
    }

    private protected override void CompleteExecutionCore(ExecutionTask task)
    {
        VkExecutionTask vkTask = Util.AssertSubtype<ExecutionTask, VkExecutionTask>(task);
        ulong serial = vkTask.FinalSubmit();
        Volatile.Write(ref _slots[task.RingSlot].FinalSerial, serial);
    }

    private protected override bool IsExecutionCompleteCore(ExecutionTask task)
    {
        ref SlotState slot = ref _slots[task.RingSlot];

        if (slot.CurrentExecutionId != task.Id)
            return true;

        ulong serial = Volatile.Read(ref slot.FinalSerial);
        return serial != 0 && GetCompletedSerial() >= serial;
    }

    private protected override void PollSubmissionsCore() => PollSubmissions();

    private protected override bool WaitForExecutionCore(ExecutionTask task, ulong nanosecondTimeout)
    {
        ref SlotState slot = ref _slots[task.RingSlot];

        if (slot.CurrentExecutionId != task.Id)
            return true;

        ulong serial = Volatile.Read(ref slot.FinalSerial);
        return serial != 0 && WaitForSerial(serial, nanosecondTimeout);
    }

    internal VkBuffer CreateTransientBuffer(uint sizeInBytes)
    {
        lock (_transientFreePoolLock)
        {
            for (int i = 0; i < _transientFreePool.Count; i++)
            {
                if (_transientFreePool[i].SizeInBytes >= sizeInBytes)
                {
                    VkBuffer buf = _transientFreePool[i];
                    _transientFreePool.RemoveAt(i);
                    return buf;
                }
            }
        }

        VkBuffer overflow = new(this, new BufferDescription(sizeInBytes,
            BufferUsage.Dynamic | BufferUsage.UniformBuffer))
        {
            Name = "TransientOverflow"
        };
        return overflow;
    }

    internal VkBuffer RentStagingBuffer(uint sizeInBytes)
    {
        uint allocSize = sizeInBytes;
        if (sizeInBytes <= MaxPooledStagingBufferSize)
        {
            allocSize = Math.Max(MinStagingBufferSize, BitOperations.RoundUpToPowerOf2(sizeInBytes));
            uint maxReuseSize = Math.Min(MaxPooledStagingBufferSize, allocSize * 2);

            lock (_stagingFreePoolLock)
            {
                // Newest first, so surplus buffers of a busy size go unused and reach the front to be evicted
                int bestIndex = -1;
                uint bestSize = uint.MaxValue;
                for (int i = _stagingFreePool.Count - 1; i >= 0; i--)
                {
                    uint candidateSize = _stagingFreePool[i].SizeInBytes;
                    if (candidateSize >= sizeInBytes && candidateSize <= maxReuseSize && candidateSize < bestSize)
                    {
                        bestSize = candidateSize;
                        bestIndex = i;
                        if (candidateSize == allocSize)
                            break;
                    }
                }

                if (bestIndex >= 0)
                {
                    VkBuffer reused = _stagingFreePool[bestIndex];
                    _stagingFreePool.RemoveAt(bestIndex);
                    _stagingPoolBytes -= reused.SizeInBytes;
                    return reused;
                }
            }
        }

        Interlocked.Increment(ref _allocatedStagingBufferCount);
        return new VkBuffer(this, new BufferDescription(allocSize, BufferUsage.Staging))
        {
            Name = "Staging Buffer"
        };
    }

    internal void ReturnStagingBuffer(VkBuffer buffer)
    {
        if (buffer.SizeInBytes > MaxPooledStagingBufferSize)
        {
            buffer.Dispose();
            return;
        }

        lock (_stagingFreePoolLock)
        {
            if (IsDisposed)
            {
                buffer.Dispose();
                return;
            }

            _stagingFreePool.Add(buffer);
            _stagingPoolBytes += buffer.SizeInBytes;

            // Evicts the longest-unused buffers, so sizes that are no longer uploaded cannot hold the pool full
            while (_stagingFreePool.Count > MaxStagingPoolEntries || _stagingPoolBytes > MaxStagingPoolBytes)
            {
                VkBuffer oldest = _stagingFreePool[0];
                _stagingFreePool.RemoveAt(0);
                _stagingPoolBytes -= oldest.SizeInBytes;
                oldest.Dispose();
            }
        }
    }

    private void DisposeSlots()
    {
        if (_slots != null)
        {
            foreach (ref SlotState slot in _slots.AsSpan())
            {
                foreach (VkCommandBuffer wrapper in slot.Wrappers)
                    wrapper.Dispose();
                _vk.DestroyCommandPool(_device, slot.Pool, null);
                slot.UniformArena?.PrimaryBuffer.Dispose();
                foreach (VkBuffer overflow in slot.UniformArena?.OverflowBuffers ?? [])
                    overflow.Dispose();
            }
        }

        lock (_transientFreePoolLock)
        {
            foreach (VkBuffer buf in _transientFreePool)
                buf.Dispose();
            _transientFreePool.Clear();
        }

        lock (_stagingFreePoolLock)
        {
            foreach (VkBuffer buf in _stagingFreePool)
                buf.Dispose();
            _stagingFreePool.Clear();
            _stagingPoolBytes = 0;
        }
    }
}
