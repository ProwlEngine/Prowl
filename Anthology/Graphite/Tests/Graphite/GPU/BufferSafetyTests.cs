using System;
using System.Threading;

using Xunit;

namespace Prowl.Graphite.Tests;

// CPU writes to a buffer the GPU may still be reading. UpdateBuffer stages the data and submits a
// queue-ordered copy behind a full barrier, so work already submitted keeps seeing the old
// contents and work submitted afterwards sees the new ones. There is no in-flight tracking.
//
// Getting a buffer genuinely in flight requires the GPU to still be busy when the CPU writes, so
// these tests submit a deliberately slow dispatch and then verify the frame really is incomplete
// before racing it. If the GPU wins anyway the test skips rather than reporting a false failure.
public abstract class BufferSafetyTests<T> : GraphicsDeviceTestBase<T> where T : IGraphicsDeviceCreator
{
    // Tuned so the dispatch takes tens of milliseconds: long enough for the CPU to win the race,
    // far short of any driver timeout.
    private const uint SpinIterations = 20_000_000;

    private const uint OldValue = 0x11111111;
    private const uint NewValue = 0x22222222;

    private ComputeProgram CreateProbeProgram()
    {
        ShaderStageDescription stage = TestShaderLoader.LoadCompute(GD.BackendType, "OrphanProbe.glsl");
        ResourceLayoutDescription[] layouts =
        [
            new ResourceLayoutDescription
            {
                Set = 0,
                Elements =
                [
                    new ResourceLayoutElementDescription("Params", ResourceKind.UniformBuffer, ShaderStages.Compute, 0)
                    {
                        UniformFields = [new UniformBlockField("Iterations", 0, sizeof(uint), UniformScalarType.Int1)]
                    },
                    new ResourceLayoutElementDescription("Source", ResourceKind.StructuredBufferReadWrite, ShaderStages.Compute, 1),
                    new ResourceLayoutElementDescription("Output", ResourceKind.StructuredBufferReadWrite, ShaderStages.Compute, 2),
                ]
            }
        ];
        return RF.CreateComputeProgram(new ComputeDescription(stage, layouts, 1, 1, 1));
    }

    private DeviceBuffer CreateSourceBuffer()
    {
        DeviceBuffer buffer = RF.CreateBuffer(new BufferDescription(sizeof(uint) * 4, BufferUsage.StructuredBufferReadWrite));
        buffer.Name = "WriteSource";
        GD.UpdateBuffer(buffer, 0, new uint[] { OldValue, 0, 0, 0 });
        return buffer;
    }

    private DeviceBuffer CreateOutputBuffer()
        => RF.CreateBuffer(new BufferDescription(sizeof(uint) * 4, BufferUsage.StructuredBufferReadWrite));

    // Submits a slow dispatch that reads `source`, and returns with the frame ended but still
    // executing on the GPU.
    private ExecutionTask SubmitSlowExecutionReading(DeviceBuffer source, DeviceBuffer output, ComputeProgram program)
    {
        PropertySet props = new();
        props.SetInt("Iterations", (int)SpinIterations);
        props.SetBuffer("Source", source);
        props.SetBuffer("Output", output);

        return GD.RunTestGraph((context, cl) =>
        {
            cl.SetComputeShader(program);
            cl.SetProperties(props);
            cl.Dispatch(1, 1, 1);
        });
    }

    [Fact]
    public void WriteWhileInFlight_GpuStillReadsTheOldContents()
    {
        DeviceBuffer source = CreateSourceBuffer();
        DeviceBuffer output = CreateOutputBuffer();
        ComputeProgram program = CreateProbeProgram();

        ExecutionTask id = SubmitSlowExecutionReading(source, output, program);
        Assert.SkipWhen(GD.IsExecutionComplete(id), "GPU completed the frame before the CPU could race it.");

        GD.UpdateBuffer(source, 0, new uint[] { NewValue, 0, 0, 0 });
        GD.WaitForIdle();

        // The copy is queued behind the in-flight dispatch, so the dispatch must observe the value
        // the buffer held when it was submitted.
        Assert.Equal(OldValue, ReadUInt(output, 0));

        // The write is not lost: a frame submitted after the copy sees the new contents.
        DeviceBuffer secondOutput = CreateOutputBuffer();
        SubmitSlowExecutionReading(source, secondOutput, program);
        GD.WaitForIdle();

        Assert.Equal(NewValue, ReadUInt(secondOutput, 0));
    }

    [Fact]
    public void UpdateBuffer_FromManyThreads_KeepsEachThreadsData()
    {
        const int ThreadCount = 16;
        const int MaxWords = 16384;
        const uint Updates = 1000;
        uint[] results = new uint[ThreadCount];
        Exception?[] errors = new Exception?[ThreadCount];

        Thread[] threads = new Thread[ThreadCount];
        for (int t = 0; t < ThreadCount; t++)
        {
            int index = t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    using DeviceBuffer buffer = RF.CreateBuffer(new BufferDescription(MaxWords * sizeof(uint), BufferUsage.Staging));
                    Random random = new(index);
                    for (uint i = 1; i <= Updates; i++)
                    {
                        // A new array per upload on purpose: the race shows up far less often when one is reused
                        uint[] payload = new uint[random.Next(1, MaxWords)];
                        Array.Fill(payload, i);
                        GD.UpdateBuffer(buffer, 0, payload);
                        Span<uint> map = GD.Map<uint>(buffer);
                        if (map[0] == i && map[payload.Length - 1] == i)
                            results[index]++;
                        GD.Unmap(buffer);
                    }
                }
                catch (Exception error)
                {
                    errors[index] = error;
                }
            });
        }

        foreach (Thread thread in threads)
            thread.Start();
        foreach (Thread thread in threads)
            thread.Join();

        Assert.All(errors, Assert.Null);
        Assert.All(results, matched => Assert.Equal(Updates, matched));
    }

    private uint ReadUInt(DeviceBuffer buffer, int index)
    {
        DeviceBuffer readback = GetReadback(buffer);
        Span<uint> map = GD.Map<uint>(readback);
        uint value = map[index];
        GD.Unmap(readback);
        return value;
    }
}

#if TEST_VULKAN
[Trait("Backend", "Vulkan")]
[Collection("GPU Tests")]
public class VulkanBufferSafetyTests : BufferSafetyTests<VulkanDeviceCreator> { }
#endif
