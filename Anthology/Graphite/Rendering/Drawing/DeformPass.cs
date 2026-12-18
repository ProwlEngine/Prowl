using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Prowl.Graphite.ShaderDef;
using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>
/// Fills the frame's new deformed copies from their meshes, then deforms the copies a view sees this frame whose bones
/// or blend shape weights changed: morphing copies take their rest pose, each slot of active frames adds its deltas
/// across every copy, then skinning reads the result. Each step is one dispatch for every copy sharing a world and pages,
/// over a table of jobs. Barriers fall between those steps only, as copies never share words. A copy deformed the frame
/// it is made skips the streams the deform writes. After the upload and before the fence every view follows.
/// </summary>
internal sealed class DeformPass(GraphicsDevice device, LazyCompute program, GeometryPool geometry) : IDisposable
{
    private static readonly PropertyID s_deformSource = "Graphite_DeformSource", s_deformTarget = "Graphite_DeformTarget",
        s_skinMatrices = "Graphite_SkinMatrices", s_deformJobs = "Graphite_DeformJobs";

    [StructLayout(LayoutKind.Sequential)]
    private struct Job
    {
        public uint Mode, FirstGroup, Count, Streams;
        public uint SourceWord, TargetWord, Normal, TargetNormal;
        public uint Tangent, TargetTangent, BoneIndices, BoneWeights;
        public uint BoneBase, BoneCount, Deltas;
        public float Weight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public uint FirstJob, JobCount, GroupsX;
    }

    // The copies of one step that read and write the same pages, in the job table from First
    private record struct Batch(RenderWorld.RenderSide World, DeviceBuffer Source, DeviceBuffer Target, int First, int Count, uint Groups);

    private const uint MaxGroupsX = 65535;
    private const uint SkinnedStreams = (1u << (int)VertexSemantic.Position) | (1u << (int)VertexSemantic.Normal) | (1u << (int)VertexSemantic.Tangent);

    private readonly PropertySet _properties = new();
    private readonly List<(RenderWorld.RenderSide World, int Index)> _deforming = [];
    private readonly List<(RenderWorld.RenderSide World, DeviceBuffer Source, DeviceBuffer Target, Job Job)> _step = [];
    private readonly List<Job> _jobs = [];
    private readonly List<Batch> _batches = [];
    private readonly List<int> _stepEnds = [];
    private readonly List<DeviceBuffer?> _tables = [];

    public readonly List<RenderWorld.RenderSide> Worlds = [];

    public void Add(FrameGraph graph)
        => graph.AddPass("Graphite.Deform", (Pass: this, Graph: graph), static (builder, s) => s.Pass.Declare(s.Graph, builder), static (context, s) => s.Pass.Render(context));

    private void Declare(FrameGraph graph, PassBuilder builder)
    {
        foreach (GeometryPage page in geometry.Pages)
        {
            builder.Write(graph.Import(page.Vertices), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
            builder.Write(graph.Import(page.Indices), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
        }
        foreach (RenderWorld.RenderSide world in Worlds)
            builder.Read(graph.Import(world.SkinMatrices.Buffer), BufferAccess.ShaderRead);
    }

    private void Render(PassContext context)
    {
        _deforming.Clear();
        _jobs.Clear();
        _batches.Clear();
        _stepEnds.Clear();
        int slots = 0;
        foreach (RenderWorld.RenderSide world in Worlds)
        {
            foreach ((int index, MeshPlacement from, MeshPlacement to) in world.NewCopies)
            {
                uint skipped = world.DeformNow[index] ? SkinnedStreams : 0;
                DeviceBuffer source = geometry.Pages[from.Page].Vertices, target = geometry.Pages[to.Page].Vertices;
                for (int s = 0; s < MeshLayout.StreamCount; s++)
                {
                    if ((from.StreamsPresent & (1u << s) & ~skipped) != 0)
                        Copy(world, source, target, from.StreamOffsets[s], to.StreamOffsets[s], MeshLayout.WordsPerVertex((VertexSemantic)s) * from.VertexCount);
                }
                Copy(world, geometry.Pages[from.Page].Indices, geometry.Pages[to.Page].Indices, from.IndexBase, to.IndexBase, from.Indices.Size);
            }

            foreach (int index in world.Deforming)
            {
                if (!world.DeformNow[index])
                    continue;
                _deforming.Add((world, index));
                MeshPlacement from = world.Mesh[index]!.Placement!, to = world.Deformed[index]!;
                if (from.BlendFrames.Length == 0)
                    continue;
                slots = Math.Max(slots, world.ActiveFrames[index].Length);
                DeviceBuffer source = geometry.Pages[from.Page].Vertices, target = geometry.Pages[to.Page].Vertices;
                for (int s = 0; s < MeshLayout.StreamCount; s++)
                {
                    if ((from.StreamsPresent & (1u << s) & SkinnedStreams) != 0)
                        Copy(world, source, target, from.StreamOffsets[s], s == (int)VertexSemantic.Position ? world.PoseTarget[index] : to.StreamOffsets[s], MeshLayout.WordsPerVertex((VertexSemantic)s) * from.VertexCount);
                }
            }
        }
        EndStep();

        for (int slot = 0; slot < slots; slot++)
        {
            foreach ((RenderWorld.RenderSide world, int index) in _deforming)
            {
                if (slot < world.ActiveFrames[index].Length)
                    Morph(world, index, world.ActiveFrames[index][slot]);
            }
            EndStep();
        }
        foreach ((RenderWorld.RenderSide world, int index) in _deforming)
            Skin(world, index);
        EndStep();

        Record(context.Command, context.Task.RingSlot, morphs: slots > 0);
        foreach (RenderWorld.RenderSide world in Worlds)
            world.CommitDeformation();
    }

    // Adds one frame's weighted deltas to the copy's pose
    private void Morph(RenderWorld.RenderSide world, int index, (int Frame, float Weight) active)
    {
        MeshPlacement from = world.Mesh[index]!.Placement!, to = world.Deformed[index]!;
        BlendFrame frame = from.BlendFrames[active.Frame];
        bool normals = frame.Normals != BlendFrame.None, tangents = frame.Tangents != BlendFrame.None;
        _step.Add((world, geometry.Pages[from.Page].Vertices, geometry.Pages[to.Page].Vertices, new Job
        {
            Mode = 2,
            Count = frame.Count,
            Streams = (normals ? 1u : 0) | (tangents ? 2u : 0),
            SourceWord = frame.Vertices,
            Deltas = frame.Positions,
            Normal = frame.Normals,
            Tangent = frame.Tangents,
            TargetWord = world.PoseTarget[index],
            TargetNormal = to.StreamOffsets[(int)VertexSemantic.Normal],
            TargetTangent = to.StreamOffsets[(int)VertexSemantic.Tangent],
            Weight = active.Weight,
        }));
    }

    // Skins the copy from the mesh's rest pose, or from its own pose when it morphs
    private void Skin(RenderWorld.RenderSide world, int index)
    {
        MeshPlacement from = world.Mesh[index]!.Placement!, to = world.Deformed[index]!;
        if (!world.Skins(index, from))
            return;
        (uint first, uint count) = world.BonesOf(index);
        uint ownPose = from.BlendFrames.Length > 0 ? 4u : 0;
        _step.Add((world, geometry.Pages[from.Page].Vertices, geometry.Pages[to.Page].Vertices, new Job
        {
            Mode = 1,
            Count = from.VertexCount,
            Streams = ((from.StreamsPresent >> (int)VertexSemantic.Normal) & 1) | (((from.StreamsPresent >> (int)VertexSemantic.Tangent) & 1) << 1) | ownPose,
            SourceWord = from.StreamOffsets[(int)VertexSemantic.Position],
            TargetWord = world.PoseTarget[index],
            Normal = from.StreamOffsets[(int)VertexSemantic.Normal],
            TargetNormal = to.StreamOffsets[(int)VertexSemantic.Normal],
            Tangent = from.StreamOffsets[(int)VertexSemantic.Tangent],
            TargetTangent = to.StreamOffsets[(int)VertexSemantic.Tangent],
            BoneIndices = from.StreamOffsets[(int)VertexSemantic.BoneIndices],
            BoneWeights = from.StreamOffsets[(int)VertexSemantic.BoneWeights],
            BoneBase = first,
            BoneCount = count,
        }));
    }

    private void Copy(RenderWorld.RenderSide world, DeviceBuffer source, DeviceBuffer target, uint sourceWord, uint targetWord, uint words)
        => _step.Add((world, source, target, new Job { Mode = 0, Count = words, SourceWord = sourceWord, TargetWord = targetWord }));

    // Gathers the step's jobs into one batch per world and pair of pages, each job numbering its first workgroup
    private void EndStep()
    {
        for (int i = 0; i < _step.Count; i++)
        {
            (RenderWorld.RenderSide world, DeviceBuffer source, DeviceBuffer target, Job _) = _step[i];
            if (world == null!)
                continue;
            int first = _jobs.Count;
            uint groups = 0;
            for (int j = i; j < _step.Count; j++)
            {
                (RenderWorld.RenderSide otherWorld, DeviceBuffer otherSource, DeviceBuffer otherTarget, Job job) = _step[j];
                if (otherWorld != world || otherSource != source || otherTarget != target)
                    continue;
                _step[j] = default;
                if (job.Count == 0)
                    continue;
                job.FirstGroup = groups;
                groups += (job.Count + 63) / 64;
                _jobs.Add(job);
            }
            if (groups > 0)
                _batches.Add(new Batch(world, source, target, first, _jobs.Count - first, groups));
        }
        _step.Clear();
        _stepEnds.Add(_batches.Count);
    }

    // Uploads the job table, then dispatches each batch, a barrier after each step that has work after it
    private void Record(CommandBuffer cmd, uint ringSlot, bool morphs)
    {
        if (_batches.Count == 0)
            return;
        while (_tables.Count <= ringSlot)
            _tables.Add(null);
        DeviceBuffer table = Table(ringSlot, (uint)_jobs.Count * (uint)Unsafe.SizeOf<Job>());
        Span<Job> mapped = device.Map<Job>(table);
        CollectionsMarshal.AsSpan(_jobs).CopyTo(mapped);
        device.Unmap(table);

        cmd.SetComputeShader(program.Program);
        _properties.SetBuffer(s_deformJobs, table);
        int batch = 0;
        for (int step = 0; step < _stepEnds.Count; step++)
        {
            for (; batch < _stepEnds[step]; batch++)
            {
                Batch b = _batches[batch];
                _properties.SetBuffer(s_deformSource, b.Source);
                _properties.SetBuffer(s_deformTarget, b.Target);
                _properties.SetBuffer(s_skinMatrices, b.World.SkinMatrices.Buffer);
                cmd.SetProperties(_properties);
                uint x = Math.Min(b.Groups, MaxGroupsX);
                cmd.SetPushConstants(new Push { FirstJob = (uint)b.First, JobCount = (uint)b.Count, GroupsX = x });
                cmd.Dispatch(x, (b.Groups + x - 1) / x, 1);
            }
            // Copies need a barrier only before morphs read the rest pose; every morph slot needs one before the next
            bool last = step == _stepEnds.Count - 1;
            if (!last && (step > 0 || morphs))
                cmd.ComputeBarrier();
        }
    }

    private DeviceBuffer Table(uint ringSlot, uint bytes)
    {
        if (_tables[(int)ringSlot] is { } existing && existing.SizeInBytes >= bytes)
            return existing;
        _tables[(int)ringSlot]?.Dispose();
        uint size = 1024;
        while (size < bytes)
            size *= 2;
        DeviceBuffer table = device.ResourceFactory.CreateBuffer(new BufferDescription(size, BufferUsage.StructuredBufferReadOnly | BufferUsage.Dynamic));
        table.Name = "Graphite.DeformJobs";
        _tables[(int)ringSlot] = table;
        return table;
    }

    public void Dispose()
    {
        program.Dispose();
        foreach (DeviceBuffer? table in _tables)
            table?.Dispose();
    }
}
