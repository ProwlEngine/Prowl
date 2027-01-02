using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>How lightmap texels hold light.</summary>
public enum LightmapEncoding
{
    /// <summary>Light as is, for float formats.</summary>
    Linear,

    /// <summary>Colour times alpha times 8, for 8 bit formats.</summary>
    RGBM,
}

/// <summary>
/// Order 2 RGB spherical harmonics, the raw radiance projection in band 0, 1, 2 order. The light probe representation
/// for diffuse light on objects without a lightmap.
/// </summary>
public struct SphericalHarmonicsL2
{
    private const float K0 = 0.2820947918f;
    private const float K1 = 0.4886025119f;
    private const float K2a = 1.0925484306f;
    private const float K2b = 0.3153915652f;
    private const float K2c = 0.5462742153f;

    // Cosine lobe convolution over pi per band
    private const float A0 = 1.0f;
    private const float A1 = 2.0f / 3.0f;
    private const float A2 = 1.0f / 4.0f;

    public Float3 C0, C1, C2, C3, C4, C5, C6, C7, C8;

    /// <summary>Harmonics that light every normal with the same radiance.</summary>
    public static SphericalHarmonicsL2 FromConstant(Float3 color) => new() { C0 = color / (A0 * K0) };

    public static SphericalHarmonicsL2 operator *(in SphericalHarmonicsL2 sh, float scale) => new()
    {
        C0 = sh.C0 * scale, C1 = sh.C1 * scale, C2 = sh.C2 * scale,
        C3 = sh.C3 * scale, C4 = sh.C4 * scale, C5 = sh.C5 * scale,
        C6 = sh.C6 * scale, C7 = sh.C7 * scale, C8 = sh.C8 * scale,
    };

    /// <summary>The seven vectors the shaders evaluate with one dot each per band, so a normal gives irradiance over pi.</summary>
    internal readonly ProbeShRecord Pack()
    {
        Float3 c0 = C0 * (A0 * K0);
        Float3 c1 = C1 * (A1 * K1), c2 = C2 * (A1 * K1), c3 = C3 * (A1 * K1);
        Float3 c4 = C4 * (A2 * K2a), c5 = C5 * (A2 * K2a), c7 = C7 * (A2 * K2a);
        Float3 c6 = C6 * (A2 * K2b);
        Float3 c8 = C8 * (A2 * K2c);
        return new ProbeShRecord
        {
            Ar = new Float4(c3.X, c1.X, c2.X, c0.X - c6.X),
            Ag = new Float4(c3.Y, c1.Y, c2.Y, c0.Y - c6.Y),
            Ab = new Float4(c3.Z, c1.Z, c2.Z, c0.Z - c6.Z),
            Br = new Float4(c4.X, c5.X, c6.X * 3f, c7.X),
            Bg = new Float4(c4.Y, c5.Y, c6.Y * 3f, c7.Y),
            Bb = new Float4(c4.Z, c5.Z, c6.Z * 3f, c7.Z),
            C = new Float4(c8.X, c8.Y, c8.Z, 0),
        };
    }

    /// <summary>The harmonics a packed record was made from, the inverse of <see cref="Pack"/>.</summary>
    internal static SphericalHarmonicsL2 Unpack(in ProbeShRecord p)
    {
        Float3 c6 = new Float3(p.Br.Z, p.Bg.Z, p.Bb.Z) / 3f;
        return new SphericalHarmonicsL2
        {
            C0 = (new Float3(p.Ar.W, p.Ag.W, p.Ab.W) + c6) / (A0 * K0),
            C1 = new Float3(p.Ar.Y, p.Ag.Y, p.Ab.Y) / (A1 * K1),
            C2 = new Float3(p.Ar.Z, p.Ag.Z, p.Ab.Z) / (A1 * K1),
            C3 = new Float3(p.Ar.X, p.Ag.X, p.Ab.X) / (A1 * K1),
            C4 = new Float3(p.Br.X, p.Bg.X, p.Bb.X) / (A2 * K2a),
            C5 = new Float3(p.Br.Y, p.Bg.Y, p.Bb.Y) / (A2 * K2a),
            C6 = c6 / (A2 * K2b),
            C7 = new Float3(p.Br.W, p.Bg.W, p.Bb.W) / (A2 * K2a),
            C8 = new Float3(p.C.X, p.C.Y, p.C.Z) / (A2 * K2c),
        };
    }

    /// <summary>Diffuse irradiance over pi for a unit normal, as the shaders compute it, never below zero.</summary>
    public readonly Float3 Evaluate(Float3 n)
    {
        ProbeShRecord p = Pack();
        Float4 a = new(n.X, n.Y, n.Z, 1);
        Float4 b = new(n.X * n.Y, n.Y * n.Z, n.Z * n.Z, n.Z * n.X);
        float c = n.X * n.X - n.Y * n.Y;
        Float3 result = new Float3(Float4.Dot(p.Ar, a), Float4.Dot(p.Ag, a), Float4.Dot(p.Ab, a))
            + new Float3(Float4.Dot(p.Br, b), Float4.Dot(p.Bg, b), Float4.Dot(p.Bb, b))
            + new Float3(p.C.X, p.C.Y, p.C.Z) * c;
        return new Float3(MathF.Max(result.X, 0), MathF.Max(result.Y, 0), MathF.Max(result.Z, 0));
    }
}

/// <summary>Baked light probes: positions, their harmonics and a tetrahedralization of them, from the host's baker.</summary>
public sealed class LightProbeData
{
    public Double3[] Positions = [];
    public SphericalHarmonicsL2[] Coefficients = [];

    /// <summary>Four probe indices per tetrahedron.</summary>
    public int[] Tetrahedra = [];

    /// <summary>Four per tetrahedron: the one across the face opposite each corner, or -1 on the hull.</summary>
    public int[] Neighbours = [];
}

/// <summary>Packed harmonics as the shaders read them, 112 bytes, matching Graphite_ProbeSH.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProbeShRecord
{
    public Float4 Ar, Ag, Ab, Br, Bg, Bb, C;
}

/// <summary>A probe for the sampling pass, 144 bytes: its position split high and low, then its packed harmonics.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProbeRecord
{
    public Float4 PositionHigh;
    public Float4 PositionLow;
    public ProbeShRecord Sh;
}

/// <summary>A tetrahedron for the sampling pass, 80 bytes. Its rows give the barycentrics of corners 1 to 3 from a point's offset to corner 0.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct ProbeTetRecord
{
    public const uint Degenerate = uint.MaxValue;

    public uint Corner0, Corner1, Corner2, Corner3;
    public int Neighbour0, Neighbour1, Neighbour2, Neighbour3;
    public Float4 Row1, Row2, Row3;
}

/// <summary>A probe anchor in a world. Generation checked, so a handle of a removed anchor stays invalid.</summary>
public readonly record struct ProbeAnchorHandle(int Index, int Generation)
{
    public bool IsValid => Generation > 0;
}

public sealed partial class RenderWorld
{
    private LightProbeData? _probeData;
    private bool _probesDirty;

    /// <summary>
    /// The baked light probes that light renderables without a lightmap, sampled at their bounds center, or null for
    /// none. The data is copied. Host thread.
    /// </summary>
    public void SetLightProbes(LightProbeData? data)
    {
        if (data != null)
            Validate(data);

        _probeData = data == null ? null : new LightProbeData
        {
            Positions = [.. data.Positions],
            Coefficients = [.. data.Coefficients],
            Tetrahedra = [.. data.Tetrahedra],
            Neighbours = [.. data.Neighbours],
        };
        _probesDirty = true;
    }

    private static void Validate(LightProbeData data)
    {
        if (data.Coefficients.Length != data.Positions.Length || data.Tetrahedra.Length % 4 != 0 || data.Neighbours.Length != data.Tetrahedra.Length)
            throw new ArgumentException("Light probe data needs a harmonic per position and four corners and four neighbours per tetrahedron.", nameof(data));
        int tets = data.Tetrahedra.Length / 4;
        foreach (int corner in data.Tetrahedra)
        {
            if ((uint)corner >= (uint)data.Positions.Length)
                throw new ArgumentException($"A tetrahedron corner {corner} is not a probe.", nameof(data));
        }
        foreach (int neighbour in data.Neighbours)
        {
            if (neighbour < -1 || neighbour >= tets)
                throw new ArgumentException($"A tetrahedron neighbour {neighbour} is not a tetrahedron or -1.", nameof(data));
        }
    }

    private readonly HandleStore<Double3> _probeAnchors = new();

    /// <summary>
    /// A point the light probes are sampled at for draws that are not renderables, such as a provider's items, which
    /// name it in <see cref="DrawItem.Probe"/>. Host thread.
    /// </summary>
    public ProbeAnchorHandle AddProbeAnchor(Double3 position)
    {
        (int index, int generation) = _probeAnchors.Add(position);
        return new ProbeAnchorHandle(index, generation);
    }

    public void SetProbeAnchor(ProbeAnchorHandle handle, Double3 position) => _probeAnchors.Set(handle.Index, handle.Generation, position);

    public void RemoveProbeAnchor(ProbeAnchorHandle handle) => _probeAnchors.Remove(handle.Index, handle.Generation);

    public bool IsAlive(ProbeAnchorHandle handle) => _probeAnchors.IsAlive(handle.Index, handle.Generation);

    private void ExtractBakedLighting()
    {
        if (_probesDirty)
        {
            _probesDirty = false;
            Probes.ReceiveProbes(_probeData);
            Lighting.SetProbes(Probes.Active);
        }
        _probeAnchors.Extract(Probes.ReceiveAnchor);
        if (Probes.TakeSlotsChanged())
            _render.RefreshProbeSlots();
    }

    internal WorldProbes Probes { get; private set; } = null!;
}

/// <summary>
/// The render side of a world's light probes: harmonics per renderable without a lightmap. Those are sampled on the GPU in FrameStart for renderables that moved, or all of them when the
/// probes change: each finds the tetrahedron holding its bounds center, starting from the one it was in last, and
/// blends its corners, or blends the nearest probes outside the probe hull.
/// </summary>
internal sealed class WorldProbes
{
    public const uint NoSlot = uint.MaxValue;

    private readonly TableHost _tables;
    private readonly Stack<uint> _freeSlots = new();
    private uint _nextSlot;
    private uint[] _slotObject = new uint[64];
    private Double3[] _slotAnchor = new Double3[64];
    private uint[] _anchorSlot = [];

    // A slot's object index when it belongs to an anchor rather than a renderable
    private const uint AnchorSlot = uint.MaxValue - 1;
    private bool[] _requested = new bool[64];
    private readonly List<int> _requests = [];
    private bool _requestAll;
    private Float4[] _requestScratch = new Float4[128];
    private LightProbeData? _pending;
    private bool _probesChanged;

    public WorldProbes(TableHost tables)
    {
        _tables = tables;
        ProbeRecords = tables.Array("Records");
        TetRecords = tables.Array("Tetrahedra");
        Requests = tables.Array("Requests");
        ObjectShBuffer = new PersistentBuffer(RenderResourceID.Intern($"{tables.Prefix}.ObjectSh"), BufferUsage.StructuredBufferReadWrite);
        ObjectSh = ResolveSh(64);
    }

    public PersistentBuffer ObjectShBuffer { get; }

    public GpuArray ProbeRecords { get; }
    public GpuArray TetRecords { get; }

    /// <summary>This frame's renderables to sample, two vectors each: the bounds center's high part with the harmonics slot as uint bits, then its low part.</summary>
    public GpuArray Requests { get; }

    /// <summary>Harmonics per slot, written by the sampling pass. The last vector's w holds the tetrahedron the walk ended in.</summary>
    public DeviceBuffer ObjectSh { get; private set; }

    public uint ProbeCount { get; private set; }
    public uint TetCount { get; private set; }
    public uint RequestCount { get; private set; }

    /// <summary>Whether the world has probes. Renderables hold harmonics slots only while it does.</summary>
    public bool Active { get; private set; }

    public void Release()
    {
        ProbeRecords.Release();
        TetRecords.Release();
        Requests.Release();
        ObjectShBuffer.Release(_tables.Store);
    }

    public bool TakeSlotsChanged()
    {
        bool changed = SlotsChanged;
        SlotsChanged = false;
        return changed;
    }

    /// <summary>Whether a renderable could be lit by the probes differently than before the last change.</summary>
    public bool SlotsChanged { get; private set; }

    public void ReceiveProbes(LightProbeData? data)
    {
        _pending = data;
        _probesChanged = true;
        bool active = data != null && data.Positions.Length > 0;
        SlotsChanged |= Active != active;
        Active = active;
    }

    /// <summary>Gives a renderable a harmonics slot. Extraction or render thread.</summary>
    public uint Assign(int objectIndex)
    {
        uint slot = _freeSlots.Count > 0 ? _freeSlots.Pop() : _nextSlot++;
        if (slot >= _slotObject.Length)
        {
            Array.Resize(ref _slotObject, Math.Max((int)slot + 1, _slotObject.Length * 2));
            Array.Resize(ref _requested, _slotObject.Length);
            Array.Resize(ref _slotAnchor, _slotObject.Length);
        }
        _slotObject[slot] = (uint)objectIndex;
        Request(slot);
        return slot;
    }

    /// <summary>Takes an anchor's position, giving it a slot sampled again whenever it moves. Extraction.</summary>
    public void ReceiveAnchor(int index, int generation, uint sequence, bool alive, in Double3 position)
    {
        if (index >= _anchorSlot.Length)
        {
            int old = _anchorSlot.Length;
            Array.Resize(ref _anchorSlot, Math.Max(index + 1, old * 2 + 4));
            Array.Fill(_anchorSlot, NoSlot, old, _anchorSlot.Length - old);
        }
        uint slot = _anchorSlot[index];
        if (!alive)
        {
            if (slot != NoSlot)
                Release(slot);
            _anchorSlot[index] = NoSlot;
            return;
        }
        if (slot == NoSlot)
        {
            slot = Assign(0);
            _anchorSlot[index] = slot;
        }
        _slotObject[slot] = AnchorSlot;
        _slotAnchor[slot] = position;
        Request(slot);
    }

    /// <summary>The harmonics slot of an anchor, none while the world has no probes. Render thread.</summary>
    public uint AnchorSlotOf(int index) => Active && (uint)index < (uint)_anchorSlot.Length ? _anchorSlot[index] : NoSlot;

    public void Release(uint slot)
    {
        _slotObject[slot] = NoSlot;
        _freeSlots.Push(slot);
    }

    /// <summary>Samples the slot's harmonics again this frame.</summary>
    public void Request(uint slot)
    {
        if (_requested[slot])
            return;
        _requested[slot] = true;
        _requests.Add((int)slot);
    }

    /// <summary>
    /// Uploads changed probes and this frame's requests, growing the harmonics buffer to the slots in use and adding
    /// the persistent buffer. Render thread, after the world's render side updated.
    /// </summary>
    public void Update(RenderWorld.RenderSide render, Uploader uploader)
    {
        if (_probesChanged)
        {
            _probesChanged = false;
            UploadProbes(uploader);
            _requestAll = true;
        }

        if (ObjectSh.SizeInBytes < Math.Max(_nextSlot, 1) * (uint)Marshal.SizeOf<ProbeShRecord>())
        {
            uint capacity = ObjectSh.SizeInBytes / (uint)Marshal.SizeOf<ProbeShRecord>();
            while (capacity < _nextSlot)
                capacity *= 2;
            ObjectSh = ResolveSh(capacity);
            _requestAll = true;
        }

        if (_requestAll)
        {
            _requestAll = false;
            for (uint slot = 0; slot < _nextSlot; slot++)
            {
                if (_slotObject[slot] != NoSlot)
                    Request(slot);
            }
        }

        RequestCount = 0;
        if (ProbeCount > 0)
        {
            if (_requestScratch.Length < _requests.Count * 2)
                _requestScratch = new Float4[_requests.Count * 4];
            foreach (int slot in _requests)
            {
                uint objectIndex = _slotObject[slot];
                if (objectIndex == NoSlot)
                    continue;
                (Float3 high, Float3 low) = Precise.Split(objectIndex == AnchorSlot ? _slotAnchor[slot] : render.WorldCenter[objectIndex]);
                _requestScratch[RequestCount * 2] = new Float4(high.X, high.Y, high.Z, BitConverter.UInt32BitsToSingle((uint)slot));
                _requestScratch[RequestCount * 2 + 1] = new Float4(low.X, low.Y, low.Z, 0);
                RequestCount++;
            }
            Requests.Write<Float4>(uploader, _requestScratch.AsSpan(0, (int)RequestCount * 2));
        }

        foreach (int slot in _requests)
            _requested[slot] = false;
        _requests.Clear();
    }

    private void UploadProbes(Uploader uploader)
    {
        LightProbeData? data = _pending;
        _pending = null;
        if (data == null || data.Positions.Length == 0)
        {
            ProbeCount = 0;
            TetCount = 0;
            return;
        }

        ProbeRecord[] probes = new ProbeRecord[data.Positions.Length];
        for (int i = 0; i < probes.Length; i++)
        {
            (Float3 high, Float3 low) = Precise.Split(data.Positions[i]);
            probes[i] = new ProbeRecord { PositionHigh = new Float4(high.X, high.Y, high.Z, 0), PositionLow = new Float4(low.X, low.Y, low.Z, 0), Sh = data.Coefficients[i].Pack() };
        }

        int tetCount = data.Tetrahedra.Length / 4;
        ProbeTetRecord[] tets = new ProbeTetRecord[Math.Max(tetCount, 1)];
        for (int t = 0; t < tetCount; t++)
            tets[t] = Tet(data, t);

        ProbeRecords.Write<ProbeRecord>(uploader, probes);
        TetRecords.Write<ProbeTetRecord>(uploader, tets.AsSpan(0, tetCount));
        ProbeCount = (uint)probes.Length;
        TetCount = (uint)tetCount;
    }

    // Barycentrics of corners 1 to 3 by Cramer's rule over the edges from corner 0, solved in double once here. The shader
    // applies them to the point's offset from corner 0, taken high and low, so tetrahedra keep their precision anywhere.
    private static ProbeTetRecord Tet(LightProbeData data, int t)
    {
        ReadOnlySpan<int> corners = data.Tetrahedra.AsSpan(t * 4, 4);
        ReadOnlySpan<int> neighbours = data.Neighbours.AsSpan(t * 4, 4);
        ProbeTetRecord record = new()
        {
            Corner0 = (uint)corners[0],
            Corner1 = (uint)corners[1],
            Corner2 = (uint)corners[2],
            Corner3 = (uint)corners[3],
            Neighbour0 = neighbours[0],
            Neighbour1 = neighbours[1],
            Neighbour2 = neighbours[2],
            Neighbour3 = neighbours[3],
        };

        Double3 a = data.Positions[corners[0]];
        Double3 v1 = data.Positions[corners[1]] - a;
        Double3 v2 = data.Positions[corners[2]] - a;
        Double3 v3 = data.Positions[corners[3]] - a;
        double det = Dot(v1, Cross(v2, v3));
        if (Math.Abs(det) < 1e-12)
        {
            record.Corner0 = ProbeTetRecord.Degenerate;
            return record;
        }

        record.Row1 = Row(Cross(v2, v3) / det);
        record.Row2 = Row(Cross(v3, v1) / det);
        record.Row3 = Row(Cross(v1, v2) / det);

        // Nearly flat ones give noisy barycentrics, so a walk that leaves the hull through one does not trust it
        double edges = Length(v1) * Length(v2) * Length(v3);
        record.Row1.W = Math.Abs(det) < SliverRatio * edges ? 1 : 0;
        return record;
    }

    private const double SliverRatio = 1e-3;

    private static Float4 Row(Double3 r) => new((float)r.X, (float)r.Y, (float)r.Z, 0);

    private static double Length(Double3 v) => Math.Sqrt(Dot(v, v));

    private static double Dot(Double3 a, Double3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    private static Double3 Cross(Double3 a, Double3 b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private DeviceBuffer ResolveSh(uint capacity) => ObjectShBuffer.Resolve(_tables.Device, _tables.Store, capacity * (uint)Marshal.SizeOf<ProbeShRecord>());
}

/// <summary>Samples a world's light probes for its requests, after the upload and before any camera reads them.</summary>
internal sealed class ProbePass(LazyCompute program) : IDisposable
{
    private static readonly PropertyID s_probes = "Graphite_Probes", s_probeTets = "Graphite_ProbeTets", s_probeRequests = "Graphite_ProbeRequests",
        s_probeOutput = "Graphite_ProbeOutput";

    [StructLayout(LayoutKind.Sequential)]
    private struct Push
    {
        public uint ProbeCount;
        public uint TetCount;
        public uint RequestCount;
        private uint _pad;
    }

    private readonly PropertySet _properties = new();

    public void Add(FrameGraph graph, WorldProbes probes)
    {
        if (probes.RequestCount == 0)
            return;
        graph.AddPass("Graphite.LightProbes", (Pass: this, Graph: graph, Probes: probes), static (builder, s) =>
        {
            builder.Read(s.Graph.Import(s.Probes.ProbeRecords.Buffer), BufferAccess.ShaderRead);
            builder.Read(s.Graph.Import(s.Probes.TetRecords.Buffer), BufferAccess.ShaderRead);
            builder.Read(s.Graph.Import(s.Probes.Requests.Buffer), BufferAccess.ShaderRead);
            builder.Write(s.Graph.Import(s.Probes.ObjectSh), BufferAccess.ShaderRead | BufferAccess.ShaderWrite);
        }, static (context, s) => s.Pass.Render(context, s.Probes));
    }

    private void Render(PassContext context, WorldProbes probes)
    {
        CommandBuffer cmd = context.Command;
        cmd.SetComputeShader(program.Program);
        _properties.SetBuffer(s_probes, probes.ProbeRecords.Buffer);
        _properties.SetBuffer(s_probeTets, probes.TetRecords.Buffer);
        _properties.SetBuffer(s_probeRequests, probes.Requests.Buffer);
        _properties.SetBuffer(s_probeOutput, probes.ObjectSh);
        cmd.SetProperties(_properties);
        cmd.SetPushConstants(new Push { ProbeCount = probes.ProbeCount, TetCount = probes.TetCount, RequestCount = probes.RequestCount });
        cmd.Dispatch((probes.RequestCount + 63) / 64, 1, 1);
    }

    public void Dispose() => program.Dispose();
}
