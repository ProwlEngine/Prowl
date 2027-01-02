using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

using Prowl.Vector;

namespace Prowl.Graphite.Rendering;

/// <summary>The cascades of a world's scene SDF, see <see cref="RenderWorld.SetSceneSdf"/>.</summary>
public struct SceneSdfDesc
{
    /// <summary>The point the cascades centre on. Hosts move it with the main camera.</summary>
    public Double3 Center;

    /// <summary>The edge of a voxel of the finest cascade in metres. Each cascade's voxels are twice the last's.</summary>
    public float VoxelSize;

    /// <summary>Voxels along each axis of every cascade, a multiple of 8 from 32 to 256.</summary>
    public int Resolution;

    /// <summary>Cascades, from 1 to 8, each covering twice the distance of the last.</summary>
    public int Cascades;

    public SceneSdfDesc()
    {
        VoxelSize = 0.25f;
        Resolution = 128;
        Cascades = 4;
    }
}

public sealed partial class RenderWorld
{
    private SceneSdfDesc? _sceneSdf;

    /// <summary>
    /// The cascades the world keeps its scene SDF in, or null for none. Every renderable whose mesh has an
    /// <see cref="GpuMesh.Sdf"/> and that does not deform goes in, each voxel holding the distance to the nearest and
    /// which one it is. Host thread.
    /// </summary>
    public void SetSceneSdf(SceneSdfDesc? desc)
    {
        if (desc is { } given)
        {
            if (!(given.VoxelSize > 0) || !float.IsFinite(given.VoxelSize))
                throw new ArgumentException($"A scene SDF needs a positive voxel size, {given.VoxelSize} was given.", nameof(desc));
            if (given.Resolution is < 32 or > 256 || given.Resolution % WorldSdf.BrickSize != 0)
                throw new ArgumentException($"A scene SDF's resolution is a multiple of 8 from 32 to 256, {given.Resolution} was given.", nameof(desc));
            if (given.Cascades is < 1 or > WorldSdf.MaxCascades)
                throw new ArgumentException($"A scene SDF has 1 to {WorldSdf.MaxCascades} cascades, {given.Cascades} was given.", nameof(desc));
        }
        _sceneSdf = desc;
    }

    public SceneSdfDesc? SceneSdf => _sceneSdf;

    private void ExtractSceneSdf() => Sdf.Desc = _sceneSdf;

    internal WorldSdf Sdf { get; private set; } = null!;
}

/// <summary>A world's scene SDF as a view's pass reads it, see Graphite/SceneSdf.glsl.</summary>
/// <param name="Distance">Signed distance in metres, the cascades stacked along Z.</param>
/// <param name="Ids">The renderable nearest each voxel in the low 24 bits and its sub mesh in the high 8, or none, stacked as <paramref name="Distance"/>.</param>
/// <param name="Instances">Per renderable: from the world to its mesh, its distance fields and its materials, see SceneSdf_Instance.</param>
/// <param name="Materials">The base colour and map of every renderable's sub meshes, see SceneSdf_Material.</param>
/// <param name="Cascades">Each cascade's first corner from <paramref name="Anchor"/>, then its voxel size, finest first.</param>
/// <param name="Anchor">The world point the cascades and instances are measured from.</param>
/// <param name="CascadeCount">How many cascades there are.</param>
/// <param name="Resolution">Voxels along each axis of a cascade.</param>
public readonly record struct SceneSdfInputs(Texture Distance, Texture Ids, DeviceBuffer Instances, DeviceBuffer Materials, DeviceBuffer Cascades, Double3 Anchor, int CascadeCount, int Resolution);

/// <summary>A renderable as the scene SDF reads it, 112 bytes, matching SceneSdf_Instance.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SdfInstance
{
    /// <summary>From the anchor to the mesh, the rows of a 3x4 matrix.</summary>
    public Float4 Row0, Row1, Row2;

    /// <summary>The field's bounds in the mesh, then the least the mesh is scaled by.</summary>
    public Float4 BoundsMin;

    /// <summary>The field's bounds in the mesh, then the distance a stored value of one stands for.</summary>
    public Float4 BoundsMax;

    /// <summary>The field's 3D texture slot, its sub mesh field's slot or none, and its run of <see cref="SdfMaterial"/>s.</summary>
    public uint FieldSlot, SubMeshSlot, MaterialFirst, MaterialCount;

    /// <summary>The edge of the field's voxels in the world, then nothing.</summary>
    public Float4 Cell;
}

/// <summary>A sub mesh's material as the scene SDF reads it, 48 bytes, matching SceneSdf_Material.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SdfMaterial
{
    public Float4 Color;

    /// <summary>The light it gives off, its emission colour times its luminance.</summary>
    public Float4 Emission;

    /// <summary>The base colour map's 2D texture slot or none, and its sampler slot.</summary>
    public uint MapSlot, MapSampler;

    /// <summary>The emission colour map's 2D texture slot or none, and its sampler slot.</summary>
    public uint EmissionMapSlot, EmissionMapSampler;
}

/// <summary>One brick of a cascade rebuilt this frame, 48 bytes, matching SceneSdf_Work.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct SdfBrickWork
{
    public int Cascade, X, Y, Z;

    /// <summary>The cascade's first corner from the anchor, then its voxel size.</summary>
    public Float4 Origin;

    public uint First, Count, Pad0, Pad1;
}

/// <summary>
/// The render side of a world's scene SDF: the cascades snapped around the host's centre, what changed since they were
/// built, and the bricks to rebuild this frame with the renderables that reach each.
/// </summary>
internal sealed class WorldSdf(TableHost tables)
{
    public const int BrickSize = 8;
    public const int MaxCascades = 8;

    /// <summary>Distances are kept within this many voxels of a cascade, far enough for a trace to step well.</summary>
    public const float Band = 4f;

    public const uint None = 0xFFFFFFFFu;

    // Anchors snap to this many metres, so the floats measured from them stay precise
    private const double AnchorStep = 1024.0;

    public SceneSdfDesc? Desc;

    public GpuArray Instances { get; } = tables.Array("Instances");
    public GpuArray Work { get; } = tables.Array("Work");
    public GpuArray Candidates { get; } = tables.Array("Candidates");
    public GpuArray Cascades { get; } = tables.Array("Cascades");
    public GpuArray Materials { get; } = tables.Array("Materials");

    public Texture? Distance { get; private set; }
    public Texture? Ids { get; private set; }

    /// <summary>Bricks to rebuild this frame, listed in <see cref="Work"/>.</summary>
    public int WorkCount { get; private set; }

    public Double3 Anchor { get; private set; }
    public Float4[] CascadeMin { get; private set; } = [];
    public int Resolution { get; private set; }

    private (float VoxelSize, int Resolution, int Cascades) _shape;
    private Int3[] _origins = [];
    private bool[] _cascadeFresh = [];

    // What each renderable was when the cascades were last built, by renderable index
    private SdfInstance[] _instances = [];
    private (Float3 Min, Float3 Max)[] _boxes = [];
    private bool[] _had = [];
    private int[] _hash = [];
    private SdfMaterial[][] _materialsOf = [];
    private readonly List<SdfMaterial> _materials = [];

    private readonly List<(Float3 Min, Float3 Max)> _changed = [];
    private readonly List<SdfBrickWork> _work = [];
    private readonly List<uint> _candidates = [];

    public SceneSdfInputs? Inputs => Distance is { } distance && Ids is { } ids
        ? new SceneSdfInputs(distance, ids, Instances.Buffer, Materials.Buffer, Cascades.Buffer, Anchor, CascadeMin.Length, Resolution)
        : null;

    /// <summary>
    /// Snaps the cascades, finds the renderables that changed and lists the bricks to rebuild with the renderables
    /// that reach each, then queues their uploads. Lets everything go while the world has none. Render thread.
    /// </summary>
    public void Update(RenderWorld.RenderSide render, IMaterialResources resources, Uploader uploader, List<IDisposable> retired)
    {
        WorkCount = 0;
        if (Desc is not { } desc)
        {
            Release(retired);
            return;
        }

        EnsureTextures(desc, retired);
        SnapCascades(desc);
        CollectInstances(render, resources);
        PlanWork(desc);

        Cascades.Write<Float4>(uploader, CascadeMin);
        if (_changed.Count > 0 || WorkCount > 0)
        {
            PackMaterials();
            Instances.Write<SdfInstance>(uploader, _instances);
            Materials.Write<SdfMaterial>(uploader, _materials.Count > 0 ? CollectionsMarshal.AsSpan(_materials) : [default(SdfMaterial)]);
        }
        if (WorkCount > 0)
        {
            Work.Write<SdfBrickWork>(uploader, CollectionsMarshal.AsSpan(_work));
            Candidates.Write<uint>(uploader, _candidates.Count > 0 ? CollectionsMarshal.AsSpan(_candidates) : [None]);
        }
    }

    private void Release(List<IDisposable> retired)
    {
        if (Distance != null) retired.Add(Distance);
        if (Ids != null) retired.Add(Ids);
        Distance = Ids = null;
        _shape = default;
        _had = [];
    }

    public void Release(RenderStore store)
    {
        foreach (GpuArray array in (ReadOnlySpan<GpuArray>)[Instances, Work, Candidates, Cascades, Materials])
            array.Release();
        if (Distance != null) store.Retire(Distance);
        if (Ids != null) store.Retire(Ids);
        Distance = Ids = null;
    }

    private void EnsureTextures(in SceneSdfDesc desc, List<IDisposable> retired)
    {
        var shape = (desc.VoxelSize, desc.Resolution, desc.Cascades);
        if (Distance != null && shape == _shape)
            return;
        Release(retired);
        _shape = shape;
        Resolution = desc.Resolution;
        uint r = (uint)desc.Resolution, depth = r * (uint)desc.Cascades;
        GraphicsDevice device = tables.Device;
        Distance = device.ResourceFactory.CreateTexture(TextureDescription.Texture3D(r, r, depth, 1, PixelFormat.R32_Float, TextureUsage.Storage | TextureUsage.Sampled));
        Distance.Name = $"{tables.Prefix}.Distance";
        Ids = device.ResourceFactory.CreateTexture(TextureDescription.Texture3D(r, r, depth, 1, PixelFormat.R32_UInt, TextureUsage.Storage | TextureUsage.Sampled));
        Ids.Name = $"{tables.Prefix}.Ids";
        _origins = new Int3[desc.Cascades];
        _cascadeFresh = new bool[desc.Cascades];
        CascadeMin = new Float4[desc.Cascades];
        Array.Fill(_cascadeFresh, true);
    }

    // Each cascade's first voxel, snapped to whole bricks around the centre, measured from an anchor snapped coarser still
    private void SnapCascades(in SceneSdfDesc desc)
    {
        Double3 anchor = new(Math.Round(desc.Center.X / AnchorStep) * AnchorStep, Math.Round(desc.Center.Y / AnchorStep) * AnchorStep, Math.Round(desc.Center.Z / AnchorStep) * AnchorStep);
        if (anchor != Anchor)
        {
            Anchor = anchor;
            Array.Fill(_cascadeFresh, true);
            _had = [];
        }

        Double3 centre = desc.Center - anchor;
        for (int c = 0; c < desc.Cascades; c++)
        {
            double size = desc.VoxelSize * (double)(1 << c);
            Int3 origin = new(Snap(centre.X, size, desc.Resolution), Snap(centre.Y, size, desc.Resolution), Snap(centre.Z, size, desc.Resolution));
            if (origin != _origins[c])
            {
                _origins[c] = origin;
                _cascadeFresh[c] = true;
            }
            CascadeMin[c] = new Float4((float)(origin.X * size), (float)(origin.Y * size), (float)(origin.Z * size), (float)size);
        }
    }

    private static int Snap(double centre, double size, int resolution)
        => (int)Math.Floor(Math.Floor(centre / size - resolution / 2) / BrickSize) * BrickSize;

    // Every renderable with a field that does not deform, as the shaders read it, noting the boxes of those that
    // changed both where they were and where they are now
    private void CollectInstances(RenderWorld.RenderSide render, IMaterialResources resources)
    {
        _changed.Clear();
        int capacity = render.Capacity;
        if (_instances.Length < capacity)
        {
            Array.Resize(ref _instances, capacity);
            Array.Resize(ref _boxes, capacity);
            Array.Resize(ref _hash, capacity);
            Array.Resize(ref _materialsOf, capacity);
        }
        bool fresh = _had.Length == 0;
        if (_had.Length < capacity)
            Array.Resize(ref _had, capacity);

        for (int i = 0; i < capacity; i++)
        {
            bool has = render.Alive[i] && render.Mesh[i]?.Sdf is { IsDisposed: false } && render.Deformed[i] == null
                && (render.Flags[i] & (RenderableFlags.Hidden | RenderableFlags.ShadowsOnly)) == 0 && !AllTransparent(render, i);
            if (!has)
            {
                if (_had[i])
                    _changed.Add(_boxes[i]);
                _had[i] = false;
                _instances[i] = default;
                continue;
            }

            GpuSdf sdf = render.Mesh[i]!.Sdf!;
            Double4x4 transform = render.Transform[i];
            int hash = HashCode.Combine(transform, sdf);
            for (int s = 0; s < render.SliceCount[i]; s++)
            {
                Material? material = render.SliceMaterials[render.SliceBase[i] + s];
                hash = HashCode.Combine(hash, material, material?.Version ?? 0);
            }
            if (_had[i] && hash == _hash[i] && !fresh)
                continue;

            if (_had[i])
                _changed.Add(_boxes[i]);
            _instances[i] = Instance(sdf, transform, resources, out (Float3 Min, Float3 Max) box);
            _materialsOf[i] = MaterialsOf(render, i, resources);
            _boxes[i] = box;
            _changed.Add(box);
            _hash[i] = hash;
            _had[i] = true;
        }
    }

    // Every live renderable's materials back to back, each instance pointing at its run
    private void PackMaterials()
    {
        _materials.Clear();
        for (int i = 0; i < _had.Length; i++)
        {
            if (!_had[i]) continue;
            SdfMaterial[] materials = _materialsOf[i];
            _instances[i].MaterialFirst = (uint)_materials.Count;
            _instances[i].MaterialCount = (uint)materials.Length;
            _materials.AddRange(materials);
        }
    }

    private static SdfMaterial[] MaterialsOf(RenderWorld.RenderSide render, int index, IMaterialResources resources)
    {
        var materials = new SdfMaterial[Math.Max(render.SliceCount[index], 1)];
        for (int s = 0; s < materials.Length; s++)
        {
            materials[s] = new SdfMaterial { Color = Float4.One, MapSlot = None, EmissionMapSlot = None };
            if (s >= render.SliceCount[index] || render.SliceMaterials[render.SliceBase[index] + s] is not { } material) continue;
            if (material.TryGet("base_color", out MaterialValue baseColor))
                materials[s].Color = baseColor.Vector;
            if (material.TryGet("emission_color", out MaterialValue emission) && material.TryGet("emission_luminance", out MaterialValue luminance))
                materials[s].Emission = new Float4(emission.Vector.X * luminance.Float, emission.Vector.Y * luminance.Float, emission.Vector.Z * luminance.Float, 0f);
            if (material.TryGet("base_color_map", out MaterialValue map) && map.Texture is { IsDisposed: false } texture)
            {
                materials[s].MapSlot = resources.TextureSlot(texture, MaterialPropertyType.Texture2D, "white");
                materials[s].MapSampler = resources.SamplerSlot(map.Sampler);
            }
            if (material.TryGet("emission_color_map", out MaterialValue emissionMap) && emissionMap.Texture is { IsDisposed: false } emissionTexture)
            {
                materials[s].EmissionMapSlot = resources.TextureSlot(emissionTexture, MaterialPropertyType.Texture2D, "white");
                materials[s].EmissionMapSampler = resources.SamplerSlot(emissionMap.Sampler);
            }
        }
        return materials;
    }

    // Glass and other see through surfaces block no light, so a renderable drawn only with them stays out
    private static bool AllTransparent(RenderWorld.RenderSide render, int index)
    {
        int count = render.SliceCount[index];
        for (int s = 0; s < count; s++)
            if (render.SliceMaterials[render.SliceBase[index] + s] is not { Draw.Transparent: true })
                return false;
        return count > 0;
    }

    private SdfInstance Instance(GpuSdf sdf, in Double4x4 transform, IMaterialResources resources, out (Float3 Min, Float3 Max) box)
    {
        SdfVolume volume = sdf.Volume;
        Double4x4.Invert(transform, out Double4x4 inverse);
        Double4x4 local = inverse * Double4x4.CreateTranslation(Anchor);

        // The field's box in the world, from its corners
        Double3 min = new(double.MaxValue), max = new(double.MinValue);
        for (int corner = 0; corner < 8; corner++)
        {
            Double3 p = new((corner & 1) == 0 ? volume.Bounds.Min.X : volume.Bounds.Max.X, (corner & 2) == 0 ? volume.Bounds.Min.Y : volume.Bounds.Max.Y,
                (corner & 4) == 0 ? volume.Bounds.Min.Z : volume.Bounds.Max.Z);
            Double3 world = Double4x4.TransformPoint(p, transform) - Anchor;
            min = Maths.Min(min, world);
            max = Maths.Max(max, world);
        }
        box = ((Float3)min, (Float3)max);

        double scale = Math.Min(Length(transform.C0), Math.Min(Length(transform.C1), Length(transform.C2)));
        return new SdfInstance
        {
            Row0 = Row(local, 0), Row1 = Row(local, 1), Row2 = Row(local, 2),
            BoundsMin = new Float4(volume.Bounds.Min, (float)scale),
            BoundsMax = new Float4(volume.Bounds.Max, volume.MaxDistance),
            FieldSlot = resources.TextureSlot(sdf.Texture, MaterialPropertyType.Texture3D, "black"),
            SubMeshSlot = sdf.SubMeshes is { IsDisposed: false } subMeshes ? resources.TextureSlot(subMeshes, MaterialPropertyType.Texture3D, "black") : None,
            Cell = new Float4((float)(volume.VoxelSize * scale), 0f, 0f, 0f),
        };
    }

    private static double Length(in Double4 column) => Math.Sqrt(column.X * column.X + column.Y * column.Y + column.Z * column.Z);

    private static Float4 Row(in Double4x4 m, int row) => row switch
    {
        0 => new Float4((float)m.C0.X, (float)m.C1.X, (float)m.C2.X, (float)m.C3.X),
        1 => new Float4((float)m.C0.Y, (float)m.C1.Y, (float)m.C2.Y, (float)m.C3.Y),
        _ => new Float4((float)m.C0.Z, (float)m.C1.Z, (float)m.C2.Z, (float)m.C3.Z),
    };

    // Every brick of a cascade that moved, and the bricks the changed boxes reach in the others, each with the
    // renderables whose box comes within the band of it
    private void PlanWork(in SceneSdfDesc desc)
    {
        _work.Clear();
        _candidates.Clear();
        int bricks = desc.Resolution / BrickSize;
        var marked = new bool[bricks * bricks * bricks];
        for (int c = 0; c < desc.Cascades; c++)
        {
            float size = CascadeMin[c].W, reach = Band * size, brickSize = size * BrickSize;
            Float3 origin = new(CascadeMin[c].X, CascadeMin[c].Y, CascadeMin[c].Z);
            Array.Clear(marked);
            bool any = _cascadeFresh[c];
            if (_cascadeFresh[c])
                Array.Fill(marked, true);
            else
            {
                foreach ((Float3 min, Float3 max) in _changed)
                    any |= Mark(marked, bricks, origin, brickSize, min - reach, max + reach);
            }
            _cascadeFresh[c] = false;
            if (!any)
                continue;

            // The renderables reaching each marked brick
            var reaching = new List<uint>?[marked.Length];
            for (int i = 0; i < _had.Length; i++)
            {
                if (!_had[i]) continue;
                (Float3 min, Float3 max) = _boxes[i];
                if (!Range(bricks, origin, brickSize, min - reach, max + reach, out Int3 lo, out Int3 hi)) continue;
                for (int z = lo.Z; z <= hi.Z; z++)
                    for (int y = lo.Y; y <= hi.Y; y++)
                        for (int x = lo.X; x <= hi.X; x++)
                        {
                            int b = (z * bricks + y) * bricks + x;
                            if (marked[b]) (reaching[b] ??= []).Add((uint)i);
                        }
            }

            for (int b = 0; b < marked.Length; b++)
            {
                if (!marked[b]) continue;
                List<uint>? list = reaching[b];
                _work.Add(new SdfBrickWork
                {
                    Cascade = c, X = b % bricks, Y = b / bricks % bricks, Z = b / (bricks * bricks), Origin = CascadeMin[c],
                    First = (uint)_candidates.Count, Count = (uint)(list?.Count ?? 0),
                });
                if (list != null) _candidates.AddRange(list);
            }
        }
        WorkCount = _work.Count;
    }

    private static bool Mark(bool[] marked, int bricks, Float3 origin, float brickSize, Float3 min, Float3 max)
    {
        if (!Range(bricks, origin, brickSize, min, max, out Int3 lo, out Int3 hi)) return false;
        for (int z = lo.Z; z <= hi.Z; z++)
            for (int y = lo.Y; y <= hi.Y; y++)
                for (int x = lo.X; x <= hi.X; x++)
                    marked[(z * bricks + y) * bricks + x] = true;
        return true;
    }

    // The bricks a box touches, false when it misses the cascade
    private static bool Range(int bricks, Float3 origin, float brickSize, Float3 min, Float3 max, out Int3 lo, out Int3 hi)
    {
        Float3 a = (min - origin) / brickSize, b = (max - origin) / brickSize;
        lo = new Int3(Math.Max(0, (int)MathF.Floor(a.X)), Math.Max(0, (int)MathF.Floor(a.Y)), Math.Max(0, (int)MathF.Floor(a.Z)));
        hi = new Int3(Math.Min(bricks - 1, (int)MathF.Floor(b.X)), Math.Min(bricks - 1, (int)MathF.Floor(b.Y)), Math.Min(bricks - 1, (int)MathF.Floor(b.Z)));
        return lo.X <= hi.X && lo.Y <= hi.Y && lo.Z <= hi.Z;
    }
}

/// <summary>Rebuilds the bricks of a world's scene SDF that changed, while it has one. Group <see cref="FeatureGroup.SceneSdf"/>.</summary>
public sealed class SceneSdfFeature : FrameFeature
{
    internal SceneSdfFeature() : base(FrameSlot.Shadows, order: 200, group: FeatureGroup.SceneSdf) { }

    internal override bool IsBuiltIn => true;

    public override void Setup(FrameBuilder builder) => throw new NotSupportedException();

    public override void Render(FrameContext context) => throw new NotSupportedException();

    internal override void AddBuiltIn(FramePipeline frame, WorldFrame? world) => frame.AddSceneSdf(world!);
}
