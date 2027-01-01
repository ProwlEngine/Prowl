using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Silk.NET.Vulkan;

using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Prowl.Graphite.Vk;

internal unsafe partial class VkGraphicsDevice
{
    private readonly object _pendingLock = new();
    private readonly Dictionary<ulong, ExecutionRecord> _executionRecords = [];
    private readonly Queue<PendingSubmission> _pending = new();
    private VkSemaphore _timelineSemaphore;
    private int _graphicsQueueSubmitCount;

    /// <summary>Test hook: total vkQueueSubmit calls made against the graphics queue.</summary>
    internal int GraphicsQueueSubmitCount => System.Threading.Volatile.Read(ref _graphicsQueueSubmitCount);

    private const PipelineStageFlags AcquireWaitStages = PipelineStageFlags.ColorAttachmentOutputBit | PipelineStageFlags.TransferBit;

    private VkSemaphore[] _acquireWaitSemaphores = new VkSemaphore[1];
    private PipelineStageFlags[] _acquireWaitStages = new PipelineStageFlags[1];
    private ulong[] _acquireWaitValues = new ulong[1];

    private int AddAcquireWait_NoLock(int count, VkSwapchain swapchain)
    {
        VkSemaphore pending = swapchain.TakePendingAcquire();
        if (pending.Handle == 0)
            return count;

        if (count == _acquireWaitSemaphores.Length)
        {
            System.Array.Resize(ref _acquireWaitSemaphores, count * 2);
            System.Array.Resize(ref _acquireWaitStages, count * 2);
            System.Array.Resize(ref _acquireWaitValues, count * 2);
        }

        _acquireWaitSemaphores[count] = pending;
        _acquireWaitStages[count] = AcquireWaitStages;
        return count + 1;
    }

    private int GatherAcquireWaits_NoLock(System.ReadOnlySpan<VkCommandBuffer> commandBuffers)
    {
        int count = 0;
        foreach (VkCommandBuffer cb in commandBuffers)
        {
            foreach (VkSwapchain swapchain in cb.UsedSwapchains)
                count = AddAcquireWait_NoLock(count, swapchain);
        }
        return count;
    }

    private void SubmitSemaphoresOnly_NoLock(VkSwapchain swapchain, VkSemaphore* signal)
    {
        int waitCount = AddAcquireWait_NoLock(0, swapchain);
        if (waitCount == 0 && signal == null)
            return;

        fixed (VkSemaphore* waits = _acquireWaitSemaphores)
        fixed (PipelineStageFlags* stages = _acquireWaitStages)
        {
            SubmitInfo si = new(sType: StructureType.SubmitInfo)
            {
                WaitSemaphoreCount = (uint)waitCount,
                PWaitSemaphores = waits,
                PWaitDstStageMask = stages,
                SignalSemaphoreCount = signal != null ? 1u : 0u,
                PSignalSemaphores = signal,
            };

            _graphicsQueueSubmitCount++;
            _vk.QueueSubmit(_graphicsQueue, 1, &si, default).CheckResult();
            FlushValidationErrors();
        }
    }

    internal void ConsumePendingAcquires(VkSwapchain swapchain)
    {
        lock (_graphicsQueueLock)
            SubmitSemaphoresOnly_NoLock(swapchain, null);
    }

    internal void SignalPresentSemaphore(VkSwapchain swapchain, VkSemaphore semaphore)
    {
        lock (_graphicsQueueLock)
            SubmitSemaphoresOnly_NoLock(swapchain, &semaphore);
    }

    internal void WaitForGraphicsQueueIdle()
    {
        lock (_graphicsQueueLock)
            _vk.QueueWaitIdle(_graphicsQueue);
    }

    private void CreateTimelineSemaphore()
    {
        if (!_timelineSupported)
            return;

        SemaphoreTypeCreateInfo typeCI = new(sType: StructureType.SemaphoreTypeCreateInfo)
        {
            SemaphoreType = SemaphoreType.Timeline,
            InitialValue = 0,
        };
        SemaphoreCreateInfo semaphoreCI = new(sType: StructureType.SemaphoreCreateInfo, pNext: &typeCI);
        _vk.CreateSemaphore(_device, in semaphoreCI, null, out _timelineSemaphore).CheckResult();
    }

    internal ulong GetCompletedSerial()
    {
        if (!_timelineSupported)
            return RetireSerialFences();

        _vk.GetSemaphoreCounterValue(_device, _timelineSemaphore, out ulong value).CheckResult();
        return value;
    }

    internal bool WaitForSerial(ulong serial, ulong nanosecondTimeout)
    {
        if (!GpuHangCheckEnabled)
            return WaitForSerialCore(serial, nanosecondTimeout) == Result.Success;

        const ulong Slice = 100_000_000;
        ulong remaining = nanosecondTimeout;
        while (true)
        {
            ulong wait = System.Math.Min(remaining, Slice);
            Result result = WaitForSerialCore(serial, wait);
            if (result == Result.Success)
                return true;
            if (result == Result.ErrorDeviceLost)
                throw new RenderException($"The Vulkan device was lost while waiting for submission {serial}.");

            CheckGpuProgress(GetCompletedSerial(), serial);
            if (nanosecondTimeout != ulong.MaxValue)
            {
                remaining -= wait;
                if (remaining == 0)
                    return false;
            }
        }
    }

    private Result WaitForSerialCore(ulong serial, ulong nanosecondTimeout)
    {
        if (!_timelineSupported)
            return WaitForSerialFence(serial, nanosecondTimeout);

        VkSemaphore timeline = _timelineSemaphore;
        SemaphoreWaitInfo waitInfo = new(sType: StructureType.SemaphoreWaitInfo)
        {
            SemaphoreCount = 1,
            PSemaphores = &timeline,
            PValues = &serial,
        };
        return _vk.WaitSemaphores(_device, in waitInfo, nanosecondTimeout);
    }

    private readonly System.Threading.Lock _serialFenceLock = new();
    private readonly Queue<(ulong Serial, Fence Fence)> _serialFences = new();
    private readonly Stack<Fence> _freeSerialFences = new();
    private ulong _fenceCompletedSerial;

    private Fence RentSerialFence()
    {
        lock (_serialFenceLock)
        {
            if (_freeSerialFences.TryPop(out Fence free))
                return free;
        }

        FenceCreateInfo fenceCI = new(sType: StructureType.FenceCreateInfo);
        _vk.CreateFence(_device, in fenceCI, null, out Fence fence).CheckResult();
        return fence;
    }

    /// <summary>Stands in for the timeline value where timeline semaphores are missing: the serial of the newest signalled submission fence.</summary>
    private ulong RetireSerialFences()
    {
        lock (_serialFenceLock)
        {
            while (_serialFences.TryPeek(out (ulong Serial, Fence Fence) entry) && _vk.GetFenceStatus(_device, entry.Fence) == Result.Success)
            {
                _serialFences.Dequeue();
                Fence fence = entry.Fence;
                _vk.ResetFences(_device, 1, &fence).CheckResult();
                _freeSerialFences.Push(fence);
                _fenceCompletedSerial = entry.Serial;
            }
            return _fenceCompletedSerial;
        }
    }

    // Holds the lock across the wait so the fence is not reset and reused under the waiter.
    private Result WaitForSerialFence(ulong serial, ulong nanosecondTimeout)
    {
        lock (_serialFenceLock)
        {
            foreach ((ulong Serial, Fence Fence) entry in _serialFences)
            {
                if (entry.Serial < serial)
                    continue;

                Fence fence = entry.Fence;
                Result result = _vk.WaitForFences(_device, 1, &fence, true, nanosecondTimeout);
                if (result == Result.Success)
                    RetireSerialFences();
                return result;
            }
            return Result.Success;
        }
    }

    private void DestroySerialFences()
    {
        lock (_serialFenceLock)
        {
            foreach ((ulong _, Fence fence) in _serialFences)
                _vk.DestroyFence(_device, fence, null);
            foreach (Fence fence in _freeSerialFences)
                _vk.DestroyFence(_device, fence, null);
            _serialFences.Clear();
            _freeSerialFences.Clear();
        }
    }

    private ulong Submit(System.ReadOnlySpan<Silk.NET.Vulkan.CommandBuffer> handles, System.ReadOnlySpan<VkCommandBuffer> tracked, VkGpuSubmission? submission = null)
    {
        FlushPendingInitCommands();
        PollSubmissions();

        lock (_graphicsQueueLock)
        {
            int waitCount = GatherAcquireWaits_NoLock(tracked);
            ulong serial = NextSubmitSerial();
            VkSemaphore timeline = _timelineSemaphore;

            fixed (Silk.NET.Vulkan.CommandBuffer* pHandles = handles)
            fixed (VkSemaphore* waits = _acquireWaitSemaphores)
            fixed (PipelineStageFlags* stages = _acquireWaitStages)
            fixed (ulong* waitValues = _acquireWaitValues)
            {
                TimelineSemaphoreSubmitInfo timelineInfo = new(sType: StructureType.TimelineSemaphoreSubmitInfo)
                {
                    WaitSemaphoreValueCount = (uint)waitCount,
                    PWaitSemaphoreValues = waitValues,
                    SignalSemaphoreValueCount = 1,
                    PSignalSemaphoreValues = &serial,
                };
                SubmitInfo si = new(sType: StructureType.SubmitInfo)
                {
                    PNext = &timelineInfo,
                    WaitSemaphoreCount = (uint)waitCount,
                    PWaitSemaphores = waits,
                    PWaitDstStageMask = stages,
                    CommandBufferCount = (uint)handles.Length,
                    PCommandBuffers = pHandles,
                    SignalSemaphoreCount = 1,
                    PSignalSemaphores = &timeline,
                };

                Fence fence = default;
                if (!_timelineSupported)
                {
                    si.PNext = null;
                    si.SignalSemaphoreCount = 0;
                    si.PSignalSemaphores = null;
                    fence = RentSerialFence();
                }

                _graphicsQueueSubmitCount++;
                _vk.QueueSubmit(_graphicsQueue, 1, &si, fence).CheckResult();

                if (!_timelineSupported)
                {
                    lock (_serialFenceLock)
                        _serialFences.Enqueue((serial, fence));
                }
            }

            FlushValidationErrors();

            if (submission != null)
                submission._serial = serial;

            lock (_pendingLock)
            {
                foreach (VkCommandBuffer cb in tracked)
                {
                    ProfilerSet profilers = cb.Profilers;
                    if (!profilers.IsEmpty)
                        RecordFor_NoLock(cb.ExecutionId, profilers).Outstanding++;

                    _pending.Enqueue(new PendingSubmission
                    {
                        Serial = serial,
                        CommandBuffer = cb,
                        Info = cb.ProfilerInfo,
                        ExecutionId = profilers.IsEmpty ? 0 : cb.ExecutionId,
                        Queries = cb.TakePendingQueries(),
                        Submission = submission,
                        Timer = cb.Timer,
                        TimerExecution = cb.ExecutionId,
                    });
                }
            }

            return serial;
        }
    }

    internal ulong SubmitImmediate(Silk.NET.Vulkan.CommandBuffer cb, CommandPool pool)
    {
        ulong serial = Submit(new System.ReadOnlySpan<Silk.NET.Vulkan.CommandBuffer>(in cb), []);
        TagImmediatePool(pool, cb, serial);
        return serial;
    }

    /// <summary>
    /// Submits an execution's queued command buffers as one vkQueueSubmit and returns its serial. An empty
    /// batch is only submitted when it is the execution's final one, so the execution still gets a serial.
    /// </summary>
    internal ulong SubmitExecutionBatch(List<VkCommandBuffer> commandBuffers, ulong executionId, bool isFinal, ProfilerSet profilers)
    {
        FlushPendingInitCommands();
        int count = commandBuffers.Count;
        if (count == 0 && !isFinal)
            return 0;

        Silk.NET.Vulkan.CommandBuffer[] handles = ArrayPool<Silk.NET.Vulkan.CommandBuffer>.Shared.Rent(count + 1);
        try
        {
            for (int i = 0; i < count; i++)
                handles[i] = commandBuffers[i].CommandBuffer;

            ulong serial = Submit(new System.ReadOnlySpan<Silk.NET.Vulkan.CommandBuffer>(handles, 0, count), CollectionsMarshal.AsSpan(commandBuffers));
            if (isFinal && !profilers.IsEmpty)
            {
                lock (_pendingLock)
                    RecordFor_NoLock(executionId, profilers).FinalSerial = serial;
            }
            return serial;
        }
        finally
        {
            ArrayPool<Silk.NET.Vulkan.CommandBuffer>.Shared.Return(handles);
        }
    }

    private protected override GpuSubmission RecordCore(System.Action<CommandBuffer> record, string name)
    {
        VkCommandBuffer cb = RentRecordCommandBuffer();
        try
        {
            cb.Name = name;
            cb.Begin();
            cb.RecordFullBarrier();
            record(cb);
            cb.RecordFullBarrier();
            cb.End();
        }
        catch
        {
            if (cb.IsRecording)
                cb.End();
            TagImmediatePool(cb.CommandPool, cb.CommandBuffer, 0);
            ReturnRecordCommandBuffer(cb);
            throw;
        }

        VkGpuSubmission submission = new(this);
        Silk.NET.Vulkan.CommandBuffer handle = cb.CommandBuffer;
        // Once submitted, another thread's poll can recycle the command buffer and give it a different pool
        CommandPool pool = cb.CommandPool;
        ulong serial = Submit(new System.ReadOnlySpan<Silk.NET.Vulkan.CommandBuffer>(in handle), new System.ReadOnlySpan<VkCommandBuffer>(in cb), submission);
        TagImmediatePool(pool, handle, serial);
        return submission;
    }

    [System.ThreadStatic] private static List<PendingSubmission>? s_done;

    internal void PollSubmissions()
    {
        ulong completed = GetCompletedSerial();

        List<PendingSubmission> done = s_done ??= [];
        done.Clear();
        lock (_pendingLock)
        {
            while (_pending.Count > 0 && _pending.Peek().Serial <= completed)
                done.Add(_pending.Dequeue());
        }

        foreach (PendingSubmission submission in done)
            CompleteSubmission(in submission);
        done.Clear();

        ResolveCompletedExecutions();

        if (completed != 0)
            RetireThrough(completed);
    }

    private void CompleteSubmission(in PendingSubmission pending)
    {
        double? milliseconds = null;
        GpuVertexStats? vertexStats = null;

        if (pending.CommandBuffer is { } cb)
        {
            ResolveQueries(in pending.Queries, out milliseconds, out vertexStats);
            if (pending.Timer is { } timer && milliseconds is { } timed)
                timer.Record(pending.TimerExecution, timed);

            if (pending.Submission != null)
                ReturnRecordCommandBuffer(cb);
        }

        if (pending.ExecutionId == 0)
            return;

        lock (_pendingLock)
        {
            ExecutionRecord record = _executionRecords[pending.ExecutionId];
            if (milliseconds is { } ms)
                record.Timings.Add((pending.Info, ms));
            if (vertexStats is { } vs)
                record.VertexStats.Add((pending.Info, vs));
            record.Outstanding--;
        }
    }

    private ExecutionRecord RecordFor_NoLock(ulong executionId, ProfilerSet profilers)
    {
        if (!_executionRecords.TryGetValue(executionId, out ExecutionRecord? record))
            _executionRecords[executionId] = record = new ExecutionRecord(profilers);
        return record;
    }

    private void ResolveCompletedExecutions()
    {
        List<KeyValuePair<ulong, ExecutionRecord>>? ready = null;
        lock (_pendingLock)
        {
            if (_executionRecords.Count == 0)
                return;

            ulong completed = GetCompletedSerial();
            foreach (KeyValuePair<ulong, ExecutionRecord> entry in _executionRecords)
            {
                ExecutionRecord record = entry.Value;
                if (record.FinalSerial != 0 && record.FinalSerial <= completed && record.Outstanding == 0)
                    (ready ??= []).Add(entry);
            }

            if (ready == null)
                return;

            foreach (KeyValuePair<ulong, ExecutionRecord> entry in ready)
                _executionRecords.Remove(entry.Key);
        }

        ready.Sort((x, y) => x.Key.CompareTo(y.Key));
        foreach (KeyValuePair<ulong, ExecutionRecord> entry in ready)
        {
            ExecutionRecord record = entry.Value;
            if (record.Profilers.GpuStats is { } stats)
            {
                foreach ((CommandBufferInfo info, double milliseconds) in record.Timings)
                    stats.RecordExecutionTime(info, milliseconds);
                foreach ((CommandBufferInfo info, GpuVertexStats vertexStats) in record.VertexStats)
                    stats.RecordGpuVertexStats(info, in vertexStats);
            }

            record.Profilers.EndExecution();
        }
    }

    private sealed class ExecutionRecord
    {
        public readonly ProfilerSet Profilers;
        public readonly List<(CommandBufferInfo Info, double Milliseconds)> Timings = [];
        public readonly List<(CommandBufferInfo Info, GpuVertexStats Stats)> VertexStats = [];
        public int Outstanding;
        public ulong FinalSerial;

        public ExecutionRecord(ProfilerSet profilers)
        {
            Profilers = profilers;
        }
    }

    private struct PendingSubmission
    {
        public ulong Serial;
        public VkCommandBuffer? CommandBuffer;
        public CommandBufferInfo Info;
        public ulong ExecutionId;
        public GpuQueries Queries;
        public VkGpuSubmission? Submission;
        public GpuTimer? Timer;
        public ulong TimerExecution;
    }
}
