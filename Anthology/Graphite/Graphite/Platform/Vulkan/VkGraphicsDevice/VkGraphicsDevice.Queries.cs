using System.Collections.Concurrent;

using Silk.NET.Vulkan;

namespace Prowl.Graphite.Vk;

internal struct GpuQueries
{
    public QueryPool? Timing;
    public QueryPool? Stats;
}

internal unsafe partial class VkGraphicsDevice
{
    private const QueryPipelineStatisticFlags PipelineStatsFlags =
        QueryPipelineStatisticFlags.InputAssemblyVerticesBit |
        QueryPipelineStatisticFlags.InputAssemblyPrimitivesBit |
        QueryPipelineStatisticFlags.ClippingInvocationsBit |
        QueryPipelineStatisticFlags.ClippingPrimitivesBit |
        QueryPipelineStatisticFlags.FragmentShaderInvocationsBit;

    private const int StatsCounterCount = 5;

    private readonly ConcurrentQueue<QueryPool> _availableTimingPools = new();
    private readonly ConcurrentQueue<QueryPool> _availableStatsPools = new();

    internal GpuQueries BeginQueries(Silk.NET.Vulkan.CommandBuffer cb, bool stats, bool timed)
    {
        GpuQueries queries = default;
        if (!stats && !timed)
            return queries;

        if (_timestampValidBits != 0)
        {
            QueryPool timing = GetPool(_availableTimingPools, QueryType.Timestamp, 2, 0);
            _vk.CmdResetQueryPool(cb, timing, 0, 2);
            _vk.CmdWriteTimestamp(cb, PipelineStageFlags.TopOfPipeBit, timing, 0);
            queries.Timing = timing;
        }

        if (stats && _physicalDeviceFeatures.PipelineStatisticsQuery)
        {
            QueryPool pool = GetPool(_availableStatsPools, QueryType.PipelineStatistics, 1, PipelineStatsFlags);
            _vk.CmdResetQueryPool(cb, pool, 0, 1);
            _vk.CmdBeginQuery(cb, pool, 0, QueryControlFlags.None);
            queries.Stats = pool;
        }

        return queries;
    }

    internal void EndQueries(Silk.NET.Vulkan.CommandBuffer cb, in GpuQueries queries)
    {
        if (queries.Stats is { } stats)
            _vk.CmdEndQuery(cb, stats, 0);

        if (queries.Timing is { } timing)
            _vk.CmdWriteTimestamp(cb, PipelineStageFlags.BottomOfPipeBit, timing, 1);
    }

    private void ResolveQueries(in GpuQueries queries, out double? milliseconds, out GpuVertexStats? vertexStats)
    {
        milliseconds = null;
        vertexStats = null;

        if (queries.Timing is { } timing)
        {
            ulong* timestamps = stackalloc ulong[2];
            _vk.GetQueryPoolResults(
                _device, timing, 0, 2,
                (nuint)(sizeof(ulong) * 2), timestamps, sizeof(ulong),
                QueryResultFlags.ResultWaitBit | QueryResultFlags.Result64Bit).CheckResult();
            _availableTimingPools.Enqueue(timing);

            milliseconds = TimestampTicks(timestamps[0], timestamps[1], _timestampValidBits) * _physicalDeviceProperties.Limits.TimestampPeriod / 1_000_000.0;
        }

        if (queries.Stats is { } stats)
        {
            ulong* results = stackalloc ulong[StatsCounterCount];
            _vk.GetQueryPoolResults(
                _device, stats, 0, 1,
                (nuint)(sizeof(ulong) * StatsCounterCount), results, sizeof(ulong) * StatsCounterCount,
                QueryResultFlags.ResultWaitBit | QueryResultFlags.Result64Bit).CheckResult();
            _availableStatsPools.Enqueue(stats);

            vertexStats = new GpuVertexStats(results[0], results[1], results[2], results[3], results[4]);
        }
    }

    /// <summary>Ticks from one timestamp to a later one when only the low valid bits count, across a wrap of the counter.</summary>
    internal static ulong TimestampTicks(ulong start, ulong end, uint validBits)
    {
        ulong mask = validBits >= 64 ? ulong.MaxValue : (1UL << (int)validBits) - 1;
        return ((end & mask) - (start & mask)) & mask;
    }

    private void DestroyQueryPools()
    {
        while (_availableTimingPools.TryDequeue(out QueryPool pool))
            _vk.DestroyQueryPool(_device, pool, null);
        while (_availableStatsPools.TryDequeue(out QueryPool pool))
            _vk.DestroyQueryPool(_device, pool, null);
    }

    private QueryPool GetPool(ConcurrentQueue<QueryPool> free, QueryType type, uint count, QueryPipelineStatisticFlags statistics)
    {
        if (free.TryDequeue(out QueryPool pool))
            return pool;

        QueryPoolCreateInfo ci = new(sType: StructureType.QueryPoolCreateInfo)
        {
            QueryType = type,
            QueryCount = count,
            PipelineStatistics = statistics,
        };
        _vk.CreateQueryPool(_device, in ci, null, out QueryPool newPool).CheckResult();
        return newPool;
    }
}
