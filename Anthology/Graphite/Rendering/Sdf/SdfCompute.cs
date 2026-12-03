using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>
/// Generates the signed distance fields of many meshes at once on the GPU, the same field as <see cref="SdfGenerator"/>.
/// <para/>
/// Every voxel within a cell of a triangle measures it exactly, then closest triangles flood outward in halving steps,
/// looking every way for the far steps and along each axis for the near ones. The sign counts crossings along columns
/// on all three axes and takes the majority.
/// </summary>
internal sealed class SdfCompute : IDisposable
{
    // Voxels of one batch, so the working buffers stay well under a gigabyte
    private const long BatchVoxels = 48L << 20;

    private const int GroupSize = 64;
    private const int MaxGroupsX = 65535;
    private const int SeedColumns = 32;

    // Far steps look every way, since a closest triangle has to turn corners to get far. Near ones only need each axis
    private const int AllDirections = 3;
    private const int AllDirectionsStep = 16;

    private static readonly PropertyID s_grids = "Sdf_Grids", s_groups = "Sdf_Groups", s_triangles = "Sdf_Triangles", s_seeds = "Sdf_Seeds",
        s_flags = "Sdf_Flags", s_closest = "Sdf_Closest", s_next = "Sdf_Next";

    private readonly GraphicsDevice _device;
    private readonly Renderer _renderer;
    private readonly LazyCompute _clear, _seed, _flood, _mark, _parity, _resolve, _subMeshes;
    private readonly FrameGraph _graph;
    private readonly PropertySet _properties = new();
    private readonly object _lock = new();

    public SdfCompute(Renderer renderer)
    {
        _renderer = renderer;
        _device = renderer.Device;
        LazyCompute Kernel(string name) => InternalShaders.Compute(_device, renderer.Compiler, $"Internal/{name}.glsl");
        _clear = Kernel("SdfClear");
        _seed = Kernel("SdfSeed");
        _flood = Kernel("SdfFlood");
        _mark = Kernel("SdfMark");
        _parity = Kernel("SdfParity");
        _resolve = Kernel("SdfResolve");
        _subMeshes = Kernel("SdfSubMeshes");
        _graph = new FrameGraph(_device, "Graphite.Sdf");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GridData
    {
        public Float3 Origin;
        public float Cell;
        public Int3 Size;
        public int Offset;
        public float Scale;
        public float Pad0, Pad1, Pad2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TriangleData
    {
        public Float3 A;
        public int Grid;
        public Float3 B;
        public int SubMesh;
        public Float3 C;
        public float Pad1;
    }

    // One thread's share of a triangle's band: a run of columns along the axis its plane faces most
    [StructLayout(LayoutKind.Sequential)]
    private struct SeedRun
    {
        public int Triangle;
        public int Axis;
        public int U0, V0, UCount;
        public int First, Count;
        public int W0W1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public int Count, Step, Axis, Mode;
    }

    private sealed class Job
    {
        public int Index;
        public AABB Bounds;
        public float Cell;
        public Int3 Resolution;
        public float MaxDistance;
        public bool HasSubMeshes;
        public TriangleData[] Triangles = [];

        public int Count => Resolution.X * Resolution.Y * Resolution.Z;
    }

    // A batch laid out for the GPU: its grids back to back, each starting on a thread group so a group finds its grid
    // in one read, and every triangle and seed run of their meshes
    private sealed record Batch(List<Job> Jobs, GridData[] Grids, int[] Groups, TriangleData[] Triangles, SeedRun[] Seeds, int Voxels, int TopStep);

    public GpuSdf?[] Generate(IReadOnlyList<SdfSource> sources, IReadOnlyList<SdfOptions> options, bool readBack)
    {
        var jobs = new Job?[sources.Count];
        Parallel.For(0, sources.Count, i => jobs[i] = Prepare(sources[i], i, options[i]));

        var batches = new List<List<Job>>();
        long voxels = 0;
        foreach (Job? job in jobs)
        {
            if (job == null) continue;
            if (batches.Count == 0 || voxels + job.Count > BatchVoxels)
            {
                batches.Add([]);
                voxels = 0;
            }
            batches[^1].Add(job);
            voxels += job.Count;
        }

        // The next batch is laid out on the CPU while the GPU works through this one
        var sdfs = new GpuSdf?[sources.Count];
        Task<Batch>? pending = batches.Count > 0 ? Task.Run(() => Build(batches[0])) : null;
        for (int b = 0; b < batches.Count; b++)
        {
            Batch batch = pending!.Result;
            int following = b + 1;
            pending = following < batches.Count ? Task.Run(() => Build(batches[following])) : null;
            lock (_lock) Run(batch, sdfs, readBack);
        }
        return sdfs;
    }

    private static Job? Prepare(SdfSource source, int index, SdfOptions options)
    {
        var triangles = new List<TriangleData>(source.Indices.Length / 3);
        Float3 min = new(float.MaxValue), max = new(float.MinValue);
        source.ForEachTriangle((a, b, c, subMesh) =>
        {
            triangles.Add(new TriangleData { A = a, B = b, C = c, SubMesh = subMesh });
            min = Maths.Min(min, Maths.Min(a, Maths.Min(b, c)));
            max = Maths.Max(max, Maths.Max(a, Maths.Max(b, c)));
        });
        if (triangles.Count == 0) return null;
        if (!SdfGenerator.Layout(new AABB(min, max), options, out AABB bounds, out float cell, out Int3 resolution)) return null;

        return new Job
        {
            Index = index, Bounds = bounds, Cell = cell, Resolution = resolution,
            MaxDistance = SdfGenerator.MaxDistanceOf(bounds), HasSubMeshes = source.HasSubMeshes, Triangles = [.. triangles],
        };
    }

    private static Batch Build(List<Job> jobs)
    {
        var grids = new GridData[jobs.Count];
        int triangleCount = 0, maxResolution = 1, voxels = 0;
        for (int j = 0; j < jobs.Count; j++)
        {
            Job job = jobs[j];
            grids[j] = new GridData { Origin = job.Bounds.Min, Cell = job.Cell, Size = job.Resolution, Offset = voxels, Scale = short.MaxValue / job.MaxDistance };
            voxels += (job.Count + GroupSize - 1) / GroupSize * GroupSize;
            triangleCount += job.Triangles.Length;
            maxResolution = Math.Max(maxResolution, Math.Max(job.Resolution.X, Math.Max(job.Resolution.Y, job.Resolution.Z)));
        }

        int[] groups = new int[voxels / GroupSize];
        int[] firstTriangle = new int[jobs.Count];
        for (int j = 0, at = 0; j < jobs.Count; at += jobs[j].Triangles.Length, j++)
        {
            Array.Fill(groups, j, grids[j].Offset / GroupSize, (jobs[j].Count + GroupSize - 1) / GroupSize);
            firstTriangle[j] = at;
        }

        var triangles = new TriangleData[triangleCount];
        Parallel.For(0, jobs.Count, j =>
        {
            TriangleData[] source = jobs[j].Triangles;
            for (int t = 0; t < source.Length; t++)
            {
                triangles[firstTriangle[j] + t] = source[t];
                triangles[firstTriangle[j] + t].Grid = j;
            }
        });

        int topStep = 1;
        while (topStep * 2 < maxResolution) topStep *= 2;
        return new Batch(jobs, grids, groups, triangles, SeedRuns(triangles, grids), voxels, topStep);
    }

    private void Run(Batch batch, GpuSdf?[] sdfs, bool readBack)
    {
        int voxels = batch.Voxels, triangles = batch.Triangles.Length, seeds = batch.Seeds.Length;
        DeviceBuffer grids = Upload<GridData>(batch.Grids), groups = Upload<int>(batch.Groups);
        DeviceBuffer triangleBuffer = Upload<TriangleData>(batch.Triangles), seedBuffer = Upload<SeedRun>(batch.Seeds);
        DeviceBuffer flags = Storage(voxels), current = Storage(voxels), next = Storage(voxels);

        // Each flood pass swaps the buffers, and the resolve writes the one not holding the closest triangles
        DeviceBuffer resolved = FloodPlan(batch.TopStep).Count % 2 == 0 ? next : current;
        var textures = new Texture[batch.Jobs.Count];
        var subMeshTextures = new Texture?[batch.Jobs.Count];
        bool anySubMeshes = false;
        for (int j = 0; j < textures.Length; j++)
        {
            textures[j] = CreateTexture(_device, batch.Jobs[j].Resolution);
            if (batch.Jobs[j].HasSubMeshes)
            {
                subMeshTextures[j] = CreateTexture(_device, batch.Jobs[j].Resolution, PixelFormat.R8_UNorm);
                anySubMeshes = true;
            }
        }
        try
        {
            _properties.SetBuffer(s_grids, grids);
            _properties.SetBuffer(s_groups, groups);
            _properties.SetBuffer(s_triangles, triangleBuffer);
            _properties.SetBuffer(s_seeds, seedBuffer);
            _properties.SetBuffer(s_flags, flags);

            _graph.AddPass("Graphite.Sdf", builder =>
            {
                foreach (DeviceBuffer buffer in (ReadOnlySpan<DeviceBuffer>)[grids, groups, triangleBuffer, seedBuffer, flags, current, next])
                    builder.Write(_graph.Import(buffer));
            }, context =>
            {
                CommandBuffer cmd = context.Command;
                void Step(LazyCompute kernel, int threads, Push push, DeviceBuffer from, DeviceBuffer to)
                {
                    cmd.SetComputeShader(kernel.Program);
                    _properties.SetBuffer(s_closest, from);
                    _properties.SetBuffer(s_next, to);
                    cmd.SetProperties(_properties);
                    cmd.SetPushConstants(push);
                    int groupCount = Math.Max(1, (threads + GroupSize - 1) / GroupSize), x = Math.Min(groupCount, MaxGroupsX);
                    cmd.Dispatch((uint)x, (uint)((groupCount + x - 1) / x), 1);
                    cmd.ComputeBarrier();
                }

                DeviceBuffer a = current, b = next;
                Step(_clear, voxels, new Push { Count = voxels, Mode = 0 }, a, b);
                Step(_seed, seeds, new Push { Count = seeds, Mode = 0 }, a, b);
                Step(_seed, seeds, new Push { Count = seeds, Mode = 1 }, a, b);
                foreach ((int step, int axis) in FloodPlan(batch.TopStep))
                {
                    Step(_flood, voxels, new Push { Count = voxels, Step = step, Axis = axis }, a, b);
                    (a, b) = (b, a);
                }
                Step(_clear, voxels, new Push { Count = voxels, Mode = 1 }, a, b);
                for (int axis = 0; axis < 3; axis++)
                    Step(_mark, triangles, new Push { Count = triangles, Axis = axis }, a, b);
                for (int axis = 0; axis < 3; axis++)
                    Step(_parity, voxels, new Push { Count = voxels, Axis = axis }, a, b);
                Step(_resolve, voxels / 2, new Push { Count = voxels }, a, b);
                if (anySubMeshes)
                    Step(_subMeshes, voxels / 4, new Push { Count = voxels }, a, b);
            });

            _graph.AddPass("Graphite.SdfTextures", builder =>
            {
                builder.Read(_graph.Import(resolved), BufferAccess.TransferRead);
                builder.Read(_graph.Import(flags), BufferAccess.TransferRead);
                foreach (Texture texture in textures)
                    builder.Write(_graph.Import(texture), TextureState.TransferDst);
                foreach (Texture? texture in subMeshTextures)
                    if (texture != null) builder.Write(_graph.Import(texture), TextureState.TransferDst);
            }, context =>
            {
                for (int j = 0; j < textures.Length; j++)
                {
                    context.Command.CopyBufferToTexture(resolved, (uint)batch.Grids[j].Offset * sizeof(short), textures[j], TextureRegion.Whole(textures[j]));
                    if (subMeshTextures[j] is { } subMeshes)
                        context.Command.CopyBufferToTexture(flags, (uint)batch.Grids[j].Offset, subMeshes, TextureRegion.Whole(subMeshes));
                }
            });

            _renderer.WaitForRenderThread();
            _graph.Execute();

            // A read back waits for the GPU, otherwise the device is waited on before the buffers go
            short[]? packed = readBack ? Read<short>(resolved, voxels) : null;
            byte[]? nearest = readBack && anySubMeshes ? Read<byte>(flags, voxels) : null;
            if (!readBack) _device.WaitForIdle();
            Parallel.For(0, batch.Jobs.Count, j =>
            {
                Job job = batch.Jobs[j];
                var volume = new SdfVolume
                {
                    Bounds = job.Bounds, Resolution = job.Resolution, VoxelSize = job.Cell, MaxDistance = job.MaxDistance,
                    Values = packed == null ? [] : packed.AsSpan(batch.Grids[j].Offset, job.Count).ToArray(),
                    SubMeshes = nearest == null || !job.HasSubMeshes ? [] : nearest.AsSpan(batch.Grids[j].Offset, job.Count).ToArray(),
                };
                sdfs[job.Index] = new GpuSdf(textures[j], subMeshTextures[j], volume);
            });
        }
        finally
        {
            foreach (DeviceBuffer buffer in (ReadOnlySpan<DeviceBuffer>)[grids, groups, triangleBuffer, seedBuffer, flags, current, next])
                buffer.Dispose();
        }
    }

    internal static Texture CreateTexture(GraphicsDevice device, Int3 resolution, PixelFormat format = PixelFormat.R16_SNorm)
    {
        Texture texture = device.ResourceFactory.CreateTexture(TextureDescription.Texture3D(
            (uint)resolution.X, (uint)resolution.Y, (uint)resolution.Z, 1, format, TextureUsage.Sampled));
        texture.Name = "Graphite.Sdf";
        return texture;
    }

    private DeviceBuffer Upload<T>(T[] data) where T : unmanaged
    {
        DeviceBuffer buffer = Storage((Math.Max(data.Length, 1) * Marshal.SizeOf<T>() + 3) / 4);
        if (data.Length > 0) _device.UpdateBuffer(buffer, 0, (ReadOnlySpan<T>)data);
        return buffer;
    }

    private DeviceBuffer Storage(int words) => _device.ResourceFactory.CreateBuffer(new BufferDescription((uint)Math.Max(words, 1) * 4, BufferUsage.StructuredBufferReadWrite));

    // The packed shorts of the batch, waiting for the GPU
    private T[] Read<T>(DeviceBuffer buffer, int voxels) where T : unmanaged
    {
        uint bytes = (uint)(voxels * Marshal.SizeOf<T>());
        using DeviceBuffer staging = _device.ResourceFactory.CreateBuffer(new BufferDescription(bytes, BufferUsage.Staging));
        _device.Record(cmd => cmd.CopyBuffer(buffer, 0, staging, 0, bytes), "Graphite.SdfReadback").Wait();
        T[] values = new T[voxels];
        _device.Map<T>(staging)[..voxels].CopyTo(values);
        _device.Unmap(staging);
        return values;
    }

    private static List<(int Step, int Axis)> FloodPlan(int top)
    {
        var plan = new List<(int, int)>();
        for (int step = top; step >= 1; step /= 2)
        {
            if (step >= AllDirectionsStep) plan.Add((step, AllDirections));
            else for (int axis = 0; axis < 3; axis++) plan.Add((step, axis));
        }
        for (int axis = 0; axis < 3; axis++) plan.Add((1, axis));
        return plan;
    }

    private static Int3 Index(Float3 p, in GridData g, int offset)
    {
        Float3 f = (p - g.Origin) / g.Cell - 0.5f;
        return new Int3(
            Math.Clamp((int)MathF.Floor(f.X) + offset, 0, g.Size.X - 1),
            Math.Clamp((int)MathF.Floor(f.Y) + offset, 0, g.Size.Y - 1),
            Math.Clamp((int)MathF.Floor(f.Z) + offset, 0, g.Size.Z - 1));
    }

    private static void CrossAxes(int axis, out int ua, out int va)
    {
        ua = axis == 0 ? 1 : 0;
        va = axis == 2 ? 1 : 2;
    }

    // Every triangle's band as columns along the axis its normal leans on most, in runs of a few columns each
    private static SeedRun[] SeedRuns(TriangleData[] triangles, GridData[] grids)
    {
        int[] counts = new int[triangles.Length + 1];
        Parallel.For(0, triangles.Length, t =>
        {
            Columns(triangles[t], grids[triangles[t].Grid], out _, out _, out _, out int columns);
            counts[t + 1] = (columns + SeedColumns - 1) / SeedColumns;
        });
        for (int t = 1; t < counts.Length; t++) counts[t] += counts[t - 1];

        var runs = new SeedRun[counts[^1]];
        Parallel.For(0, triangles.Length, t =>
        {
            Columns(triangles[t], grids[triangles[t].Grid], out int axis, out Int3 lo, out Int3 hi, out int columns);
            CrossAxes(axis, out int ua, out int va);
            int uCount = hi[ua] - lo[ua] + 1;
            for (int i = counts[t], first = 0; i < counts[t + 1]; i++, first += SeedColumns)
                runs[i] = new SeedRun
                {
                    Triangle = t, Axis = axis, U0 = lo[ua], V0 = lo[va], UCount = uCount,
                    First = first, Count = Math.Min(SeedColumns, columns - first),
                    W0W1 = lo[axis] | (hi[axis] << 16),
                };
        });
        return runs;
    }

    // The voxels of a triangle's bounds grown by a cell, and the axis its normal leans on most
    private static void Columns(in TriangleData t, in GridData g, out int axis, out Int3 lo, out Int3 hi, out int columns)
    {
        lo = Index(Maths.Min(t.A, Maths.Min(t.B, t.C)), g, -1);
        hi = Index(Maths.Max(t.A, Maths.Max(t.B, t.C)), g, 2);
        Float3 n = Float3.Cross(t.B - t.A, t.C - t.A);
        float x = MathF.Abs(n.X), y = MathF.Abs(n.Y), z = MathF.Abs(n.Z);
        axis = x >= y && x >= z ? 0 : y >= z ? 1 : 2;
        CrossAxes(axis, out int ua, out int va);
        columns = (hi[ua] - lo[ua] + 1) * (hi[va] - lo[va] + 1);
    }

    public void Dispose()
    {
        _graph.Dispose();
        foreach (LazyCompute kernel in (ReadOnlySpan<LazyCompute>)[_clear, _seed, _flood, _mark, _parity, _resolve, _subMeshes])
            kernel.Dispose();
    }
}
