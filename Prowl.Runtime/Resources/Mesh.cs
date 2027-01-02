// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

using Prowl.Echo;
using Prowl.Graphite.Rendering;
using Prowl.Graphite.Rendering.Tools;
using Prowl.Runtime.Rendering;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using GBlendShapeData = Prowl.Graphite.Rendering.BlendShapeData;
using GBlendShapeFrame = Prowl.Graphite.Rendering.BlendShapeFrame;
using GVertexSemantic = Prowl.Graphite.Rendering.VertexSemantic;

namespace Prowl.Runtime.Resources;

public enum IndexFormat : byte
{
    UInt16 = 0,
    UInt32 = 1
}

/// <summary>Defines a portion of a Mesh's index buffer as a submesh.</summary>
/// <summary>A coarser level of a <see cref="Mesh"/>, drawn in its place once the mesh is small on screen.</summary>
public sealed class MeshLod
{
    /// <summary>The level's own mesh, null for a level drawing its mesh's vertices through <see cref="Indices"/>.</summary>
    public Mesh? Mesh;

    /// <summary>
    /// Indices into the vertices of the mesh this is a level of, its triangles split by <see cref="SubMeshes"/>, for a
    /// level that keeps no vertices of its own. Null when it has a <see cref="Mesh"/>.
    /// </summary>
    public uint[]? Indices;
    public SubMeshDescriptor[] SubMeshes = [];

    /// <summary>The mesh's projected diameter over the view height, 0 to 1, below which this level draws.</summary>
    public float ScreenSize;
    public bool CastShadows;

    internal GpuMesh? _gpuIndices;

    public MeshLod(Mesh mesh, float screenSize, bool castShadows = true)
    {
        Mesh = mesh;
        ScreenSize = screenSize;
        CastShadows = castShadows;
    }

    public MeshLod(uint[] indices, SubMeshDescriptor[] subMeshes, float screenSize, bool castShadows = true)
    {
        Indices = indices;
        SubMeshes = subMeshes;
        ScreenSize = screenSize;
        CastShadows = castShadows;
    }
}

public struct SubMeshDescriptor
{
    public int IndexStart;
    public int IndexCount;
    public Topology Topology;

    public SubMeshDescriptor(int indexStart, int indexCount, Topology topology = Topology.Triangles)
    {
        IndexStart = indexStart;
        IndexCount = indexCount;
        Topology = topology;
    }
}

/// <summary>
/// A named morph target (blend shape). Holds one or more <see cref="BlendShapeFrame"/>s; a single
/// frame is the common case (glTF), multiple frames describe a progressive morph (FBX). Per-vertex
/// deltas are added to the base mesh, weighted by the renderer's blend-shape weight.
/// </summary>
public sealed class BlendShape
{
    public string Name = string.Empty;
    public BlendShapeFrame[] Frames = Array.Empty<BlendShapeFrame>();
}

/// <summary>
/// One frame of a <see cref="BlendShape"/>. <see cref="Weight"/> is the weight (0-100) at which this
/// frame is fully applied. Delta arrays are parallel to the mesh's vertices; normals/tangents are optional.
/// </summary>
public sealed class BlendShapeFrame
{
    public float Weight = 100f;
    public Float3[] DeltaVertices = Array.Empty<Float3>();
    public Float3[]? DeltaNormals;
    public Float3[]? DeltaTangents;
}

[CreateAssetMenu("Mesh", Extension = ".mesh", Order = 4)]
public class Mesh : Asset, ISerializable
{
    private readonly bool _isReadable = true;
    private readonly bool _isWritable = true;

    /// <summary> Whether this mesh is readable by the CPU </summary>
    public bool IsReadable { get { EnsureLoaded(); return _isReadable; } }

    /// <summary> Whether this mesh is writable </summary>
    public bool IsWritable { get { EnsureLoaded(); return _isWritable; } }

    private AABB _bounds;

    /// <summary> The bounds of the mesh </summary>
    public AABB Bounds { get { EnsureLoaded(); return _bounds; } internal set => _bounds = value; }

    /// <summary> The format of the indices for this mesh </summary>
    public IndexFormat IndexFormat
    {
        get { EnsureLoaded(); return _indexFormat; }
        set
        {
            EnsureLoaded();
            if (IsWritable == false) return;
            changed = true;
            _indexFormat = value;
            _indices = [];
        }
    }

    /// <summary> The mesh's primitive type </summary>
    public Topology MeshTopology
    {
        get { EnsureLoaded(); return _meshTopology; }
        set
        {
            EnsureLoaded();
            if (IsWritable == false) return;
            changed = true;
            _meshTopology = value;
        }
    }

    private static T[] CopyArray<T>(T[] source) => source == null ? [] : (T[])source.Clone();

    /// <summary>
    /// Sets or gets the current vertices.
    /// Getting depends on isReadable.
    /// Note: When setting, if the vertex count is different than previous, it'll reset all other vertex data fields.
    /// </summary>
    public Float3[] Vertices
    {
        get { EnsureLoaded(); return _vertices ?? []; }
        set
        {
            EnsureLoaded();
            if (IsWritable == false)
                return;
            bool needsReset = _vertices == null || _vertices.Length != value.Length;

            // Copy Vertices
            _vertices = CopyArray(value);

            changed = true;
            if (needsReset)
            {
                _normals = null;
                _tangents = null;
                _colors = null;
                _colors32 = null;
                _uv = null;
                _uv2 = null;
                _indices = null;
                // Blend-shape deltas are indexed by vertex; a vertex-count change invalidates them.
                _blendShapes = Array.Empty<BlendShape>();
            }
        }
    }

    public Float3[] Normals
    {
        get => ReadVertexData(() => _normals ?? []);
        set => WriteVertexData(ref _normals, CopyArray(value), value.Length);
    }

    public Float4[] Tangents
    {
        get => ReadVertexData(() => _tangents ?? []);
        set => WriteVertexData(ref _tangents, CopyArray(value), value.Length);
    }

    public Color[] Colors
    {
        get => ReadVertexData(() => _colors ?? []);
        set => WriteVertexData(ref _colors, CopyArray(value), value.Length);
    }

    public Color32[] Colors32
    {
        get => ReadVertexData(() => _colors32 ?? []);
        set => WriteVertexData(ref _colors32, CopyArray(value), value.Length);
    }

    public Float2[] UV
    {
        get => ReadVertexData(() => _uv ?? []);
        set => WriteVertexData(ref _uv, CopyArray(value), value.Length);
    }

    public Float2[] UV2
    {
        get => ReadVertexData(() => _uv2 ?? []);
        set => WriteVertexData(ref _uv2, CopyArray(value), value.Length);
    }

    public uint[] Indices
    {
        get => ReadVertexData(() => _indices ?? []);
        set => WriteVertexData(ref _indices, CopyArray(value), value.Length, false);
    }

    public Float4[] BoneIndices
    {
        get => ReadVertexData(() => _boneIndices ?? []);
        set => WriteVertexData(ref _boneIndices, CopyArray(value), value.Length);
    }

    public Float4[] BoneWeights
    {
        get => ReadVertexData(() => _boneWeights ?? []);
        set => WriteVertexData(ref _boneWeights, CopyArray(value), value.Length);
    }

    public int VertexCount { get { EnsureLoaded(); return _vertices?.Length ?? 0; } }
    public int IndexCount { get { EnsureLoaded(); return _indices?.Length ?? 0; } }

    /// <summary>The Graphite mesh, made by <see cref="Upload"/>. Null when headless or before the mesh has geometry.</summary>
    public GpuMesh? GpuMesh { get { EnsureLoaded(); return _gpuMesh; } }

    /// <summary>The Graphite mesh without loading, for code that runs every frame.</summary>
    internal GpuMesh? GpuIfLoaded => IsLoaded ? _gpuMesh : null;

    /// <summary>
    /// The mesh's signed distance field on the CPU, saved with the mesh. Made by <see cref="GenerateSDF"/> headless or
    /// when read back, null otherwise.
    /// </summary>
    public SdfVolume? SDF
    {
        get { EnsureLoaded(); return _sdf; }
        set { EnsureLoaded(); _sdf = value; ReleaseGpuSdf(); }
    }

    /// <summary>The signed distance field as a Graphite 3D texture, uploaded on first use. Null when headless or there is none.</summary>
    public GpuSdf? GpuSDF
    {
        get
        {
            EnsureLoaded();
            if (_gpuSdf is { IsDisposed: false }) return _gpuSdf;
            if (_sdf == null || Graphics.Renderer == null) return null;
            return _gpuSdf = Graphics.Renderer.CreateSdf(_sdf);
        }
    }

    /// <summary>
    /// Builds the mesh's signed distance field, on the GPU when a device is open. <paramref name="readBack"/> also brings
    /// it to <see cref="SDF"/> so it saves with the mesh. Blocks until done.
    /// </summary>
    public void GenerateSDF(SdfOptions options, bool readBack = false) => GenerateSDFs([this], options, readBack);

    /// <summary>
    /// Builds the signed distance field of every mesh, together on the GPU when a device is open. <paramref name="readBack"/>
    /// also brings each to <see cref="SDF"/> so it saves with the mesh. <paramref name="worldScales"/> holds how much each
    /// mesh is scaled in the world, so its voxels come out <see cref="SdfOptions.VoxelSize"/> across in world units. Blocks
    /// until done.
    /// </summary>
    public static void GenerateSDFs(IReadOnlyList<Mesh> meshes, SdfOptions options, bool readBack = false, IReadOnlyList<float>? worldScales = null)
    {
        var sources = new SdfSource[meshes.Count];
        var perMesh = new SdfOptions[meshes.Count];
        for (int i = 0; i < meshes.Count; i++)
        {
            sources[i] = meshes[i].SdfSource();
            perMesh[i] = options;
            if (worldScales != null && worldScales[i] > 0f)
                perMesh[i].VoxelSize = options.VoxelSize / worldScales[i];
        }

        if (Graphics.Renderer is { } renderer)
        {
            try
            {
                GpuSdf?[] sdfs = renderer.GenerateSdfs(sources, perMesh, readBack);
                for (int i = 0; i < meshes.Count; i++)
                {
                    Mesh mesh = meshes[i];
                    mesh.SDF = readBack ? sdfs[i]?.Volume : null;
                    mesh._gpuSdf = sdfs[i];
                    if (mesh._gpuMesh != null) mesh._gpuMesh.Sdf = sdfs[i];
                }
                return;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"GPU SDF generation failed, generating on the CPU instead: {e.Message}");
            }
        }

        var volumes = new SdfVolume?[sources.Length];
        System.Threading.Tasks.Parallel.For(0, sources.Length, i => volumes[i] = SdfGenerator.Generate(sources[i], perMesh[i]));
        for (int i = 0; i < meshes.Count; i++)
            meshes[i].SDF = volumes[i];
    }

    // The triangle sub meshes, for the signed distance field
    private SdfSource SdfSource()
    {
        EnsureLoaded();
        var subMeshes = new SubMesh[SubMeshCount];
        for (int s = 0; s < subMeshes.Length; s++)
        {
            SubMeshDescriptor sub = GetSubMesh(s);
            subMeshes[s] = new SubMesh
            {
                IndexStart = (uint)sub.IndexStart,
                IndexCount = (uint)sub.IndexCount,
                Topology = sub.Topology == Topology.Triangles ? Graphite.PrimitiveTopology.TriangleList : Graphite.PrimitiveTopology.PointList,
            };
        }
        return new SdfSource(_vertices ?? [], _indices ?? [], subMeshes);
    }

    private void ReleaseGpuSdf()
    {
        Graphics.DeferDispose(_gpuSdf);
        _gpuSdf = null;
        if (_gpuMesh != null) _gpuMesh.Sdf = null;
    }

    public bool HasNormals { get { EnsureLoaded(); return (_normals?.Length ?? 0) > 0; } }
    public bool HasTangents { get { EnsureLoaded(); return (_tangents?.Length ?? 0) > 0; } }
    public bool HasColors { get { EnsureLoaded(); return (_colors?.Length ?? 0) > 0; } }
    public bool HasColors32 { get { EnsureLoaded(); return (_colors32?.Length ?? 0) > 0; } }
    public bool HasUV { get { EnsureLoaded(); return (_uv?.Length ?? 0) > 0; } }
    public bool HasUV2 { get { EnsureLoaded(); return (_uv2?.Length ?? 0) > 0; } }

    public bool HasBoneIndices { get { EnsureLoaded(); return (_boneIndices?.Length ?? 0) > 0; } }
    public bool HasBoneWeights { get { EnsureLoaded(); return (_boneWeights?.Length ?? 0) > 0; } }

    private Float4x4[]? _bindPoses;
    private string[]? _boneNames;
    public Float4x4[]? BindPoses { get { EnsureLoaded(); return _bindPoses; } set { EnsureLoaded(); _bindPoses = value; } }
    public string[]? BoneNames { get { EnsureLoaded(); return _boneNames; } set { EnsureLoaded(); _boneNames = value; } }

    // ─────────────────────── Blend shapes (morph targets) ───────────────────────
    private BlendShape[] _blendShapes = Array.Empty<BlendShape>();

    /// <summary>The blend shapes (morph targets) on this mesh.</summary>
    public BlendShape[] BlendShapes
    {
        get { EnsureLoaded(); return _blendShapes; }
        set { EnsureLoaded(); _blendShapes = value ?? Array.Empty<BlendShape>(); changed = true; }
    }

    public bool HasBlendShapes { get { EnsureLoaded(); return _blendShapes.Length > 0; } }
    public int BlendShapeCount { get { EnsureLoaded(); return _blendShapes.Length; } }

    public string GetBlendShapeName(int index)
    {
        EnsureLoaded();
        return (index >= 0 && index < _blendShapes.Length) ? _blendShapes[index].Name : string.Empty;
    }

    /// <summary>Index of the blend shape with the given name, or -1 if not found.</summary>
    public int GetBlendShapeIndex(string name)
    {
        EnsureLoaded();
        for (int i = 0; i < _blendShapes.Length; i++)
            if (_blendShapes[i].Name == name) return i;
        return -1;
    }

    public int GetBlendShapeFrameCount(int shapeIndex)
    {
        EnsureLoaded();
        return (shapeIndex >= 0 && shapeIndex < _blendShapes.Length) ? _blendShapes[shapeIndex].Frames.Length : 0;
    }

    public float GetBlendShapeFrameWeight(int shapeIndex, int frameIndex)
    {
        EnsureLoaded();
        if (shapeIndex < 0 || shapeIndex >= _blendShapes.Length) return 0f;
        BlendShapeFrame[] frames = _blendShapes[shapeIndex].Frames;
        return (frameIndex >= 0 && frameIndex < frames.Length) ? frames[frameIndex].Weight : 0f;
    }

    // Submesh support: each submesh defines a range within the shared index buffer
    private List<SubMeshDescriptor> _subMeshes = [];

    /// <summary>Number of submeshes. Returns 1 if no submeshes defined (entire mesh is one submesh).</summary>
    public int SubMeshCount { get { EnsureLoaded(); return _subMeshes.Count > 0 ? _subMeshes.Count : 1; } }

    /// <summary>Get a submesh descriptor. If no submeshes defined, index 0 returns the full mesh range.</summary>
    public SubMeshDescriptor GetSubMesh(int index)
    {
        EnsureLoaded();
        if (_subMeshes.Count == 0)
            return new SubMeshDescriptor(0, _indices?.Length ?? 0, _meshTopology);
        return _subMeshes[index];
    }

    /// <summary>Set the number of submeshes.</summary>
    public void SetSubMeshCount(int count)
    {
        EnsureLoaded();
        while (_subMeshes.Count < count) _subMeshes.Add(default);
        while (_subMeshes.Count > count) _subMeshes.RemoveAt(_subMeshes.Count - 1);
        changed = true;
    }

    /// <summary>Set a submesh descriptor at the given index.</summary>
    public void SetSubMesh(int index, SubMeshDescriptor desc)
    {
        EnsureLoaded();
        if (index >= _subMeshes.Count) SetSubMeshCount(index + 1);
        _subMeshes[index] = desc;
        changed = true;
    }

    private bool _changed = true;
    // Setting changed=true bumps the geometry Version (changed=false on Upload does not), so every
    // existing mutation site advances Version without per-site edits.
    private bool changed
    {
        get => _changed;
        set
        {
            bool raise = value && !_changed;
            _changed = value;
            if (!value) return;
            _version++;
            if (raise) GeometryChanged?.Invoke(this);
        }
    }

    /// <summary>Raised when a mesh's geometry changes after an upload, on whatever thread changed it.</summary>
    internal static event Action<Mesh>? GeometryChanged;

    [SerializeIgnore, NotContent] private uint _version = 1;

    /// <summary>
    /// Monotonic version that advances whenever the mesh's data changes (vertices, indices, topology,
    /// submeshes, ...). Mirrors <see cref="Prowl.Vector.Transform.Version"/>. Useful for invalidating
    /// caches derived from this mesh (e.g. baked physics meshes - see <see cref="PhysicsWorld.BakeMesh"/>).
    /// </summary>
    public uint Version { get { EnsureLoaded(); return _version; } }

    /// <summary>
    /// True if <see cref="Version"/> differs from <paramref name="lastVersion"/>; updates the reference
    /// to the current version so the next call compares against today's state.
    /// </summary>
    public bool HasChanged(ref uint lastVersion)
    {
        EnsureLoaded();
        if (_version == lastVersion) return false;
        lastVersion = _version;
        return true;
    }

    Float3[]? _vertices;
    Float3[]? _normals;
    Float4[]? _tangents;
    Color[]? _colors;
    Color32[]? _colors32;
    Float2[]? _uv;
    Float2[]? _uv2;
    uint[]? _indices;
    Float4[]? _boneIndices;
    Float4[]? _boneWeights;

    IndexFormat _indexFormat = IndexFormat.UInt16;
    Topology _meshTopology = Topology.Triangles;

    // Kept across reloads, so renderables drawing the mesh see its new geometry
    [SerializeIgnore, NotContent, NotHeld] private GpuMesh? _gpuMesh;

    [SerializeIgnore] private SdfVolume? _sdf;
    [SerializeIgnore, NotContent, NotHeld] private GpuSdf? _gpuSdf;

    [SerializeIgnore] private List<MeshLod> _lods = [];
    [SerializeIgnore] private float _lodCullScreenSize;
    [SerializeIgnore, NotContent, NotHeld] private LodSet? _lodSet;
    [SerializeIgnore, NotContent] private bool _lodsChanged;

    /// <summary>Cached physics bake (see <see cref="PhysicsWorld.BakeMesh"/>).</summary>
    internal BakedPhysicsMesh? _bakedPhysics;

    public Mesh() { }

    /// <summary>Draws the given arrays as they are, without copying them. The caller may fill them again and call this again.</summary>
    internal void UseArrays(Float3[] vertices, Float4[] tangents, Float2[] uv, Color[] colors, uint[] indices, AABB bounds)
    {
        (_vertices, _tangents, _uv, _colors, _indices) = (vertices, tangents, uv, colors, indices);
        _bounds = bounds;
        changed = true;
    }

    public void Clear()
    {
        EnsureLoaded();
        _vertices = null;
        _normals = null;
        _colors = null;
        _colors32 = null;
        _uv = null;
        _uv2 = null;
        _indices = null;
        _tangents = null;
        _boneIndices = null;
        _boneWeights = null;

        changed = true;

        // Don't delete GPU buffers - they'll be reused on next Upload()
        // This is important for frequent regeneration (e.g., voxel engines, procedural meshes)
        // Buffers are only deleted when the mesh is disposed
    }

    /// <summary>
    /// Hands the geometry to Graphite when it changed since the last upload. Invalid geometry is reported and skipped,
    /// leaving the previous upload, so a mesh mid edit never takes the frame down.
    /// </summary>
    public void Upload()
    {
        EnsureLoaded();
        UploadGeometry();
        UploadLods();
    }

    /// <summary>The coarser levels drawn in this mesh's place as it shrinks on screen, finest first.</summary>
    public IReadOnlyList<MeshLod> Lods { get { EnsureLoaded(); return _lods; } }

    /// <summary>The screen size below which nothing draws, 0 to keep drawing the coarsest level.</summary>
    public float LodCullScreenSize
    {
        get { EnsureLoaded(); return _lodCullScreenSize; }
        set { EnsureLoaded(); _lodCullScreenSize = Math.Max(value, 0f); MarkLodsChanged(); }
    }

    /// <summary>Replaces the coarser levels. Their screen sizes must fall from level to level.</summary>
    public void SetLods(IEnumerable<MeshLod> lods)
    {
        EnsureLoaded();
        ReleaseLodIndices();
        _lods = [.. lods];
        MarkLodsChanged();
    }

    private void MarkLodsChanged()
    {
        _lodsChanged = true;
        GeometryChanged?.Invoke(this);
    }

    private void ReleaseLodIndices()
    {
        foreach (MeshLod lod in _lods)
        {
            Graphics.DeferDispose(lod._gpuIndices);
            lod._gpuIndices = null;
        }
    }

    /// <summary>Simplifies the mesh into coarser levels, replacing any it has. Skinned and blend shape meshes are left without.</summary>
    public void GenerateLods(LodBuildOptions? options = null)
    {
        EnsureLoaded();
        if (_boneIndices is { Length: > 0 } || _blendShapes.Length > 0 || _vertices is not { Length: > 0 } || _indices is not { Length: > 0 })
        {
            SetLods([]);
            return;
        }
        LodChain chain = LodBuilder.Build(BuildMeshData(), options);
        List<MeshLod> lods = [];
        for (int i = 0; i < chain.Levels.Count; i++)
        {
            if (lods.Count > 0 && chain.ScreenSizes[i] >= lods[^1].ScreenSize)
                break;
            lods.Add(chain.SourceIndices[i] is { } indices
                ? new MeshLod(indices, Array.ConvertAll(chain.Levels[i].SubMeshes, s => new SubMeshDescriptor((int)s.IndexStart, (int)s.IndexCount)), chain.ScreenSizes[i])
                : new MeshLod(FromMeshData(chain.Levels[i], $"{Name}_LOD{i + 1}"), chain.ScreenSizes[i]));
        }
        SetLods(lods);
    }

    /// <summary>The levels as Graphite draws them, null while the mesh has none or they have not uploaded.</summary>
    public LodSet? GpuLods { get { EnsureLoaded(); return _lodSet; } }

    private void UploadLods()
    {
        if (!_lodsChanged && (_lodSet != null || _lods.Count == 0))
            return;
        _lodsChanged = false;
        _lodSet = null;
        if (_lods.Count == 0 || Graphics.Renderer == null)
            return;

        LodLevel[] levels = new LodLevel[Math.Min(_lods.Count, LodSet.MaxLevels)];
        try
        {
            for (int i = 0; i < levels.Length; i++)
            {
                MeshLod lod = _lods[i];
                if (LodGpuMesh(lod) is not { } gpu)
                {
                    _lodsChanged = true;
                    return;
                }
                levels[i] = new LodLevel(gpu, lod.ScreenSize, lod.CastShadows);
            }
            _lodSet = new LodSet(levels, Math.Min(_lodCullScreenSize, levels[^1].ScreenSize * 0.5f));
        }
        catch (ArgumentException e)
        {
            Debug.LogWarning($"[Mesh] LODs of {Name ?? "unnamed"} skipped: {e.Message}");
        }
    }

    // A level's own mesh uploaded, or one drawing this mesh's vertices with the level's indices, null until either can
    private GpuMesh? LodGpuMesh(MeshLod lod)
    {
        if (lod.Mesh is { } own)
        {
            own.Upload();
            return own._gpuMesh;
        }
        if (_gpuMesh == null || _vertices == null || lod.Indices == null)
            return null;
        if (lod._gpuIndices is { IsDisposed: false } existing)
            return existing;
        SubMesh[] subMeshes = Array.ConvertAll(lod.SubMeshes, s => new SubMesh { IndexStart = (uint)s.IndexStart, IndexCount = (uint)s.IndexCount, Topology = Graphite.PrimitiveTopology.TriangleList });
        lod._gpuIndices = Graphics.Renderer!.CreateMesh(new MeshData
        {
            VertexCount = (uint)_vertices.Length,
            Streams = [new VertexStream { Semantic = GVertexSemantic.Position, Format = Graphite.VertexElementFormat.Float3, Data = new ArrayBytes<Float3>(_vertices).Memory }],
            Indices = lod.Indices,
            SubMeshes = subMeshes,
            VertexSource = _gpuMesh,
        });
        return lod._gpuIndices;
    }

    // A mesh from Graphite geometry, one stream an attribute, triangle list submeshes
    private static Mesh FromMeshData(MeshData data, string name)
    {
        int count = (int)data.VertexCount;
        Mesh mesh = new() { Name = name };
        foreach (VertexStream stream in data.Streams)
        {
            switch (stream.Semantic)
            {
                case GVertexSemantic.Position: mesh._vertices = MemoryMarshal.Cast<byte, Float3>(stream.Data.Span).ToArray(); break;
                case GVertexSemantic.Normal: mesh._normals = MemoryMarshal.Cast<byte, Float3>(stream.Data.Span).ToArray(); break;
                case GVertexSemantic.Tangent: mesh._tangents = MemoryMarshal.Cast<byte, Float4>(stream.Data.Span).ToArray(); break;
                case GVertexSemantic.UV0: mesh._uv = MemoryMarshal.Cast<byte, Float2>(stream.Data.Span).ToArray(); break;
                case GVertexSemantic.UV1: mesh._uv2 = MemoryMarshal.Cast<byte, Float2>(stream.Data.Span).ToArray(); break;
                case GVertexSemantic.Color when stream.Format == Graphite.VertexElementFormat.Byte4_Norm:
                    mesh._colors32 = MemoryMarshal.Cast<byte, Color32>(stream.Data.Span).ToArray();
                    break;
                case GVertexSemantic.Color: mesh._colors = MemoryMarshal.Cast<byte, Color>(stream.Data.Span).ToArray(); break;
            }
        }
        mesh._indices = data.Indices.ToArray();
        mesh._indexFormat = count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh._meshTopology = Topology.Triangles;
        for (int s = 0; s < data.SubMeshes.Length; s++)
            mesh._subMeshes.Add(new SubMeshDescriptor((int)data.SubMeshes[s].IndexStart, (int)data.SubMeshes[s].IndexCount));
        mesh.RecalculateBounds();
        mesh.changed = true;
        return mesh;
    }

    private void UploadGeometry()
    {
        if (!changed && (_gpuMesh != null || _uploadSkipped))
            return;
        changed = false;

        if (Graphics.Renderer == null)
            return;
        _uploadSkipped = false;

        if (_vertices == null || _vertices.Length == 0)
            { WarnUploadSkipped("mesh has no vertices"); return; }

        if (_indices == null || _indices.Length == 0)
            { WarnUploadSkipped("mesh has no indices"); return; }

        MeshData data;
        try
        {
            data = BuildMeshData();
        }
        catch (Exception e)
        {
            WarnUploadSkipped(e.Message);
            return;
        }

        try
        {
            if (_gpuMesh == null || _gpuMesh.IsDisposed)
                _gpuMesh = Graphics.Renderer.CreateMesh(data);
            else
                _gpuMesh.SetData(data);
            if (_lods.Exists(lod => lod.Indices != null))
            {
                ReleaseLodIndices();
                _lodsChanged = true;
            }
            _gpuMesh.Sdf = GpuSDF;
        }
        catch (Exception e)
        {
            WarnUploadSkipped(e.Message);
        }
    }

    /// <summary>Logs why an upload was skipped, so <see cref="Upload"/> can bail without throwing into a loop.</summary>
    private void WarnUploadSkipped(string reason)
    {
        _uploadSkipped = true;
        Debug.LogWarning($"[Mesh] Upload skipped ({Name ?? "unnamed"}): {reason}");
    }

    // Whether the geometry as it stands was already tried and could not upload
    [SerializeIgnore] private bool _uploadSkipped;

    // The mesh as Graphite takes it: one stream per attribute, 32 bit indices, list topologies for what Vulkan lacks
    private MeshData BuildMeshData()
    {
        int count = _vertices!.Length;
        List<VertexStream> streams = [Stream(GVertexSemantic.Position, Graphite.VertexElementFormat.Float3, _vertices)];
        if (_normals is { Length: > 0 } && _normals.Length == count) streams.Add(Stream(GVertexSemantic.Normal, Graphite.VertexElementFormat.Float3, _normals));
        if (_tangents is { Length: > 0 } && _tangents.Length == count) streams.Add(Stream(GVertexSemantic.Tangent, Graphite.VertexElementFormat.Float4, _tangents));
        if (_colors is { Length: > 0 } && _colors.Length == count) streams.Add(Stream(GVertexSemantic.Color, Graphite.VertexElementFormat.Float4, _colors));
        else if (_colors32 is { Length: > 0 } && _colors32.Length == count) streams.Add(Stream(GVertexSemantic.Color, Graphite.VertexElementFormat.Byte4_Norm, _colors32));
        if (_uv is { Length: > 0 } && _uv.Length == count) streams.Add(Stream(GVertexSemantic.UV0, Graphite.VertexElementFormat.Float2, _uv));
        if (_uv2 is { Length: > 0 } && _uv2.Length == count) streams.Add(Stream(GVertexSemantic.UV1, Graphite.VertexElementFormat.Float2, _uv2));
        if (_boneIndices is { Length: > 0 } && _boneIndices.Length == count) streams.Add(Stream(GVertexSemantic.BoneIndices, Graphite.VertexElementFormat.Float4, _boneIndices));
        if (_boneWeights is { Length: > 0 } && _boneWeights.Length == count) streams.Add(Stream(GVertexSemantic.BoneWeights, Graphite.VertexElementFormat.Float4, _boneWeights));

        bool wholeList = _subMeshes.Count <= 1 && DrawsWholeList(GetSubMesh(0));
        List<uint> outIndices = wholeList ? [] : [with(_indices!.Length)];
        List<SubMesh> subMeshes = [];
        int subCount = _subMeshes.Count > 0 ? _subMeshes.Count : 1;
        for (int s = 0; s < subCount; s++)
        {
            SubMeshDescriptor sub = GetSubMesh(s);
            if (wholeList)
            {
                subMeshes.Add(new SubMesh { IndexCount = (uint)_indices!.Length, Topology = GraphicsFormats.ToTopology(sub.Topology) });
                break;
            }
            int start = Math.Clamp(sub.IndexStart, 0, _indices!.Length);
            int length = Math.Clamp(sub.IndexCount, 0, _indices.Length - start);
            uint first = (uint)outIndices.Count;
            AppendAsList(_indices.AsSpan(start, length), sub.Topology, outIndices);
            subMeshes.Add(new SubMesh { IndexStart = first, IndexCount = (uint)outIndices.Count - first, Topology = GraphicsFormats.ToTopology(sub.Topology) });
        }

        GBlendShapeData[] shapes = new GBlendShapeData[_blendShapes.Length];
        for (int i = 0; i < shapes.Length; i++)
        {
            BlendShape shape = _blendShapes[i];
            GBlendShapeFrame[] frames = new GBlendShapeFrame[shape.Frames.Length];
            for (int f = 0; f < frames.Length; f++)
            {
                BlendShapeFrame frame = shape.Frames[f];
                frames[f] = GBlendShapeFrame.FromDense(frame.Weight, Fit(frame.DeltaVertices, count), Fit(frame.DeltaNormals, count), Fit(frame.DeltaTangents, count));
            }
            shapes[i] = new GBlendShapeData { Name = shape.Name ?? "", Frames = frames };
        }

        return new MeshData
        {
            VertexCount = (uint)count,
            Streams = [.. streams],
            Indices = wholeList ? _indices : outIndices.ToArray(),
            SubMeshes = [.. subMeshes],
            BlendShapes = shapes,
        };
    }

    private static Float3[] Fit(Float3[]? deltas, int count)
    {
        if (deltas == null) return [];
        if (deltas.Length == count) return deltas;
        Float3[] fitted = new Float3[count];
        deltas.AsSpan(0, Math.Min(count, deltas.Length)).CopyTo(fitted);
        return fitted;
    }

    private static VertexStream Stream<T>(GVertexSemantic semantic, Graphite.VertexElementFormat format, T[] data) where T : unmanaged
        => new() { Semantic = semantic, Format = format, Data = new ArrayBytes<T>(data).Memory };

    // An array's memory seen as bytes, as Graphite reads the streams before it returns and so needs no copy of its own
    private sealed class ArrayBytes<T>(T[] array) : System.Buffers.MemoryManager<byte> where T : unmanaged
    {
        public override Span<byte> GetSpan() => MemoryMarshal.AsBytes(array.AsSpan());

        public override unsafe System.Buffers.MemoryHandle Pin(int elementIndex = 0)
        {
            GCHandle handle = GCHandle.Alloc(array, GCHandleType.Pinned);
            return new System.Buffers.MemoryHandle((byte*)handle.AddrOfPinnedObject() + elementIndex, handle);
        }

        // The handle Pin returns frees itself
        public override void Unpin() { }

        protected override void Dispose(bool disposing) { }
    }

    // Whether a submesh is every index of the mesh, in a topology Graphite draws as it is
    private bool DrawsWholeList(SubMeshDescriptor sub) => sub.IndexStart == 0 && sub.IndexCount == _indices!.Length && sub.Topology switch
    {
        Topology.Triangles => _indices.Length % 3 == 0,
        Topology.Lines => _indices.Length % 2 == 0,
        _ => false,
    };

    // Lists stay as they are, loops, fans and quads become lists Vulkan can draw
    private static void AppendAsList(ReadOnlySpan<uint> source, Topology topology, List<uint> output)
    {
        switch (topology)
        {
            case Topology.LineLoop:
                for (int i = 0; i < source.Length; i++)
                {
                    output.Add(source[i]);
                    output.Add(source[(i + 1) % source.Length]);
                }
                break;
            case Topology.TriangleFan:
                for (int i = 1; i + 1 < source.Length; i++)
                {
                    output.Add(source[0]);
                    output.Add(source[i]);
                    output.Add(source[i + 1]);
                }
                break;
            case Topology.Quads:
                for (int i = 0; i + 3 < source.Length; i += 4)
                {
                    output.Add(source[i]); output.Add(source[i + 1]); output.Add(source[i + 2]);
                    output.Add(source[i]); output.Add(source[i + 2]); output.Add(source[i + 3]);
                }
                break;
            case Topology.Triangles:
                for (int i = 0; i + 2 < source.Length; i += 3)
                {
                    output.Add(source[i]); output.Add(source[i + 1]); output.Add(source[i + 2]);
                }
                break;
            case Topology.Lines:
                for (int i = 0; i + 1 < source.Length; i += 2)
                {
                    output.Add(source[i]); output.Add(source[i + 1]);
                }
                break;
            default:
                foreach (uint index in source) output.Add(index);
                break;
        }
    }

    public void RecalculateBounds()
    {
        EnsureLoaded();
        if (_vertices == null)
            throw new ArgumentNullException();

        bool empty = true;
        Float3 minVec = Float3.One * float.MaxValue;
        Float3 maxVec = Float3.One * float.MinValue;
        foreach (Float3 ptVector in _vertices)
        {
            minVec = Maths.Min(minVec, ptVector);
            maxVec = Maths.Max(maxVec, ptVector);

            empty = false;
        }
        if (empty)
            throw new ArgumentException();

        Bounds = new AABB(minVec, maxVec);
    }

    public void RecalculateNormals()
    {
        EnsureLoaded();
        if (_vertices == null || _vertices.Length < 3) return;
        if (_indices == null || _indices.Length < 3) return;

        var normals = new Float3[_vertices.Length];

        for (int i = 0; i < _indices.Length; i += 3)
        {
            uint ai = _indices[i];
            uint bi = _indices[i + 1];
            uint ci = _indices[i + 2];

            Float3 n = Float3.Normalize(Float3.Cross(
                _vertices[bi] - _vertices[ai],
                _vertices[ci] - _vertices[ai]
            ));

            normals[ai] += n;
            normals[bi] += n;
            normals[ci] += n;
        }

        for (int i = 0; i < _vertices.Length; i++)
        {
            // Float3.Normalize returns Zero (not NaN) for a zero-length vector, which a vertex no
            // triangle references - or one whose face normals cancel - ends up with. A zero normal
            // reaching the GPU becomes NaN at the shader's normalize and poisons every lighting
            // term downstream, so length is what has to be tested, not NaN.
            Float3 n = Float3.Normalize(normals[i]);
            normals[i] = Float3.LengthSquared(n) > 1e-12f ? n : Float3.UnitY;
        }

        Normals = normals;
    }

    public void RecalculateTangents()
    {
        EnsureLoaded();
        if (_vertices == null || _vertices.Length < 3) return;
        if (_indices == null || _indices.Length < 3) return;
        if (_uv == null) return;

        Tangents = ComputeTangents(_vertices, _normals, _uv, _indices);
    }

    /// <summary>A new mesh holding these arrays as they are, for a builder handing over arrays nothing else holds.</summary>
    public static Mesh FromOwned(string name, Float3[] vertices, Float3[] normals, Float2[] uv, Float4[] tangents, uint[] indices)
    {
        var mesh = new Mesh
        {
            Name = name,
            IndexFormat = vertices.Length > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16,
            _vertices = vertices,
            _normals = normals,
            _uv = uv,
            _tangents = tangents,
            _indices = indices,
            changed = true
        };
        return mesh;
    }

    /// <summary>Per vertex tangents from positions, texture coordinates and triangles, the handedness in W.</summary>
    public static Float4[] ComputeTangents(Float3[] vertices, Float3[]? normals, Float2[] uv, uint[] indices)
    {
        var tan1 = new Float3[vertices.Length]; // tangent accumulator
        var tan2 = new Float3[vertices.Length]; // bitangent accumulator (for handedness)

        for (int i = 0; i < indices.Length; i += 3)
        {
            uint ai = indices[i];
            uint bi = indices[i + 1];
            uint ci = indices[i + 2];

            Float3 edge1 = vertices[bi] - vertices[ai];
            Float3 edge2 = vertices[ci] - vertices[ai];

            Float2 deltaUV1 = uv[bi] - uv[ai];
            Float2 deltaUV2 = uv[ci] - uv[ai];

            float det = deltaUV1.X * deltaUV2.Y - deltaUV2.X * deltaUV1.Y;
            if (MathF.Abs(det) < 1e-8f)
                continue; // Degenerate UV triangle skip to avoid NaN

            float f = 1.0f / det;

            Float3 tangent = default;
            tangent.X = f * (deltaUV2.Y * edge1.X - deltaUV1.Y * edge2.X);
            tangent.Y = f * (deltaUV2.Y * edge1.Y - deltaUV1.Y * edge2.Y);
            tangent.Z = f * (deltaUV2.Y * edge1.Z - deltaUV1.Y * edge2.Z);

            Float3 bitangent = default;
            bitangent.X = f * (-deltaUV2.X * edge1.X + deltaUV1.X * edge2.X);
            bitangent.Y = f * (-deltaUV2.X * edge1.Y + deltaUV1.X * edge2.Y);
            bitangent.Z = f * (-deltaUV2.X * edge1.Z + deltaUV1.X * edge2.Z);

            tan1[ai] += tangent;  tan1[bi] += tangent;  tan1[ci] += tangent;
            tan2[ai] += bitangent; tan2[bi] += bitangent; tan2[ci] += bitangent;
        }

        var result = new Float4[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            Float3 n = normals != null && i < normals.Length ? normals[i] : Float3.UnitY;
            Float3 t = tan1[i];

            // Gram-Schmidt orthogonalize: t' = normalize(t - n * dot(n, t))
            // Same trap as RecalculateNormals: a vertex whose incident triangles were all skipped as
            // degenerate-UV accumulates a zero tangent, and Float3.Normalize hands back Zero rather
            // than NaN, so a NaN test misses it and the zero survives to the GPU as a NaN frame.
            Float3 orthoT = Float3.Normalize(t - n * Float3.Dot(n, t));
            if (!(Float3.LengthSquared(orthoT) > 1e-12f))
                orthoT = MathF.Abs(n.Y) < 0.999f
                    ? Float3.Normalize(Float3.Cross(n, Float3.UnitY))
                    : Float3.Normalize(Float3.Cross(n, Float3.UnitX));

            // Handedness: sign of dot(cross(n, t), bitangent)
            float w = Float3.Dot(Float3.Cross(n, t), tan2[i]) < 0.0f ? -1.0f : 1.0f;

            result[i] = new Float4(orthoT.X, orthoT.Y, orthoT.Z, w);
        }

        return result;
    }

    #region Raytracing

    /// <summary>
    /// Tests if a ray intersects with this mesh.
    /// </summary>
    /// <param name="ray">The ray to test intersection with</param>
    /// <param name="hitDistance">The distance from ray origin to the closest hit point, if any</param>
    /// <param name="hitNormal">The normal vector at the hit point, if any</param>
    /// <returns>True if the ray intersects with the mesh, false otherwise</returns>
    public bool Raycast(Ray ray, out float hitDistance, out Float3 hitNormal)
    {
        EnsureLoaded();
        // Initialize out parameters
        hitDistance = float.MaxValue;
        hitNormal = Float3.Zero;

        // Make sure we have vertices and indices
        if (_vertices == null || _vertices.Length == 0 || _indices == null || _indices.Length == 0)
            return false;

        bool hit = false;

        // Iterate through triangles in the mesh
        for (int i = 0; i < _indices.Length; i += 3)
        {
            // Ensure we have 3 indices for a triangle
            if (i + 2 >= _indices.Length)
                break;

            // Get triangle vertices
            uint i1 = _indices[i];
            uint i2 = _indices[i + 1];
            uint i3 = _indices[i + 2];

            // Ensure indices are within bounds
            if (i1 >= _vertices.Length || i2 >= _vertices.Length || i3 >= _vertices.Length)
                continue;

            Float3 v1 = _vertices[i1];
            Float3 v2 = _vertices[i2];
            Float3 v3 = _vertices[i3];

            // Test ray-triangle intersection
            if (ray.Intersects(new Triangle(v1, v2, v3), out float distance, out _, out _) && distance < hitDistance)
            {
                hit = true;
                hitDistance = distance;

                // Calculate normal at hit point (using cross product of triangle edges)
                if (HasNormals)
                {
                    // Use the average of the vertex normals if available
                    hitNormal = (_normals[i1] + _normals[i2] + _normals[i3]) / 3.0f;
                }
                else
                {
                    // Calculate face normal using cross product
                    hitNormal = Float3.Normalize(
                        Float3.Cross(v2 - v1, v3 - v1)
                    );
                }
            }
        }

        return hit;
    }

    /// <summary>
    /// Tests if a ray intersects with this mesh.
    /// </summary>
    /// <param name="ray">The ray to test intersection with</param>
    /// <param name="hitDistance">The distance from ray origin to the hit point, if any</param>
    /// <returns>True if the ray intersects with the mesh, false otherwise</returns>
    public bool Raycast(Ray ray, out float hitDistance)
    {
        bool result = Raycast(ray, out hitDistance, out Float3 hitNormal);
        return result;
    }

    /// <summary>
    /// Tests if a ray intersects with this mesh.
    /// </summary>
    /// <param name="ray">The ray to test intersection with</param>
    /// <returns>True if the ray intersects with the mesh, false otherwise</returns>
    public bool Raycast(Ray ray)
    {
        return Raycast(ray, out float hitDistance);
    }

    #endregion

    // The levels go with the payload, while the mesh's own geometry stays for the refill to write into
    protected override void OnUnload()
    {
        ReleaseLodIndices();
        _lodsChanged = true;
        if (IsDisposed) DeleteGPUBuffers();
        else GeometryChanged?.Invoke(this);
    }

    // Version keeps moving forward across a refill, so a cache built from the old content never matches the new.
    protected override void TakeContent(Asset staging)
    {
        base.TakeContent(staging);
        ReleaseGpuSdf();
        _version++;
        GeometryChanged?.Invoke(this);
    }

    protected internal override long EstimateBytes()
        => (long)(_vertices?.Length ?? 0) * 64 * 2 + (long)(_indices?.Length ?? 0) * 4 + (long)(_sdf?.Values.Length ?? 0) * 2;

    // A runtime mesh nothing references still has to free its GPU buffers. Database meshes are never collected.
    ~Mesh()
    {
        if (!_registered) Dispose();
    }

    private static Mesh s_fullScreenQuad;
    public static Mesh GetFullscreenQuad()
    {
        if (s_fullScreenQuad.IsValid()) return s_fullScreenQuad;
        Mesh mesh = new()
        {
            _vertices = new Float3[4]
        };
        mesh._vertices[0] = new Float3(-1, -1, 0);
        mesh._vertices[1] = new Float3(1, -1, 0);
        mesh._vertices[2] = new Float3(-1, 1, 0);
        mesh._vertices[3] = new Float3(1, 1, 0);

        mesh._uv = new Float2[4];
        mesh._uv[0] = new Float2(0, 0);
        mesh._uv[1] = new Float2(1, 0);
        mesh._uv[2] = new Float2(0, 1);
        mesh._uv[3] = new Float2(1, 1);

        mesh._indices = [0, 2, 1, 2, 3, 1];

        s_fullScreenQuad = mesh;
        return mesh;
    }

    /// <summary>A UV sphere with its poles on Y, u running around it and v from the bottom pole to the top.</summary>
    /// <param name="radius">Distance from the centre to the surface.</param>
    /// <param name="rings">Bands from pole to pole.</param>
    /// <param name="slices">Segments around.</param>
    public static Mesh CreateSphere(float radius, int rings, int slices)
    {
        rings = Math.Max(2, rings);
        slices = Math.Max(3, slices);
        var b = new PrimitiveBuilder();

        for (int i = 0; i <= rings; i++)
        {
            float v = (float)i / rings;
            float phi = MathF.PI * (1f - v);
            float sinPhi = MathF.Sin(phi), cosPhi = MathF.Cos(phi);
            bool pole = i == 0 || i == rings;

            for (int j = 0; j <= slices; j++)
            {
                // A pole vertex sits under the middle of the one triangle that uses it.
                float u = pole ? (j + 0.5f) / slices : (float)j / slices;
                float theta = u * MathF.PI * 2f;
                float sinTheta = MathF.Sin(theta), cosTheta = MathF.Cos(theta);

                Float3 normal = new(sinPhi * cosTheta, cosPhi, sinPhi * sinTheta);
                b.Add(normal * radius, normal, new Float2(u, v),
                    new Float3(-sinTheta, 0f, cosTheta),
                    new Float3(-cosPhi * cosTheta, sinPhi, -cosPhi * sinTheta));
            }
        }

        b.Grid(rings, slices);
        return b.Build();
    }

    /// <summary>A box with a flat face on each side, each face mapped to the whole of UV space.</summary>
    public static Mesh CreateCube(Float3 size)
    {
        var b = new PrimitiveBuilder();
        Face(Float3.UnitZ, -Float3.UnitX, Float3.UnitY);
        Face(-Float3.UnitZ, Float3.UnitX, Float3.UnitY);
        Face(Float3.UnitX, Float3.UnitZ, Float3.UnitY);
        Face(-Float3.UnitX, -Float3.UnitZ, Float3.UnitY);
        Face(Float3.UnitY, -Float3.UnitX, -Float3.UnitZ);
        Face(-Float3.UnitY, -Float3.UnitX, Float3.UnitZ);
        return b.Build();

        void Face(Float3 normal, Float3 uDir, Float3 vDir)
        {
            uint first = b.Count;
            for (int y = 0; y <= 1; y++)
                for (int x = 0; x <= 1; x++)
                    b.Add((normal * 0.5f + uDir * (x - 0.5f) + vDir * (y - 0.5f)) * size, normal, new Float2(x, y), uDir, vDir);
            b.Quad(first, first + 1, first + 3, first + 2);
        }
    }

    /// <summary>A flat plane facing up, centred on the origin, with UVs tiling once per unit along X and Z.</summary>
    public static Mesh CreatePlane(float width, float depth)
    {
        var b = new PrimitiveBuilder();
        float hw = width * 0.5f, hd = depth * 0.5f;
        for (int z = 0; z <= 1; z++)
            for (int x = 0; x <= 1; x++)
            {
                float px = x == 0 ? -hw : hw, pz = z == 0 ? -hd : hd;
                b.Add(new Float3(px, 0f, pz), Float3.UnitY, new Float2(px + hw, pz + hd), Float3.UnitX, Float3.UnitZ);
            }
        b.Quad(0, 1, 3, 2);
        return b.Build();
    }

    /// <summary>A cylinder on Y, centred on the origin. The side wraps u around it, and each flat cap gets its own vertices.</summary>
    public static Mesh CreateCylinder(float radius, float length, int sliceCount)
    {
        int slices = Math.Max(3, sliceCount);
        float half = length * 0.5f;
        var b = new PrimitiveBuilder();

        for (int i = 0; i <= 1; i++)
            for (int j = 0; j <= slices; j++)
            {
                float u = (float)j / slices, theta = u * MathF.PI * 2f;
                Float3 normal = new(MathF.Cos(theta), 0f, MathF.Sin(theta));
                b.Add(new Float3(normal.X * radius, i == 0 ? -half : half, normal.Z * radius), normal, new Float2(u, i),
                    new Float3(-normal.Z, 0f, normal.X), Float3.UnitY);
            }
        b.Grid(1, slices);

        b.Cap(radius, -half, slices, up: false);
        b.Cap(radius, half, slices, up: true);
        return b.Build();
    }

    /// <summary>
    /// A capsule on Y, centred on the origin: a cylinder with a hemisphere on each end. v runs along its profile from the
    /// bottom pole to the top, spaced by distance so the texture keeps its proportions.
    /// </summary>
    /// <param name="radius">Radius of the cylinder and both caps.</param>
    /// <param name="height">Total height, caps included. Never less than the two caps.</param>
    /// <param name="slices">Segments around.</param>
    /// <param name="stacks">Bands in each hemisphere.</param>
    public static Mesh CreateCapsule(float radius, float height, int slices = 16, int stacks = 4)
    {
        slices = Math.Max(3, slices);
        stacks = Math.Max(1, stacks);
        float straight = MathF.Max(0f, height - 2f * radius);
        float profile = MathF.PI * radius + straight;
        var b = new PrimitiveBuilder();

        // Each hemisphere ends on the ring where the straight part meets it, so the two rings share a normal.
        for (int end = 0; end <= 1; end++)
        {
            float centre = end == 0 ? -straight * 0.5f : straight * 0.5f;
            for (int k = 0; k <= stacks; k++)
            {
                float alpha = end == 0 ? MathF.PI * 0.5f * ((float)k / stacks - 1f) : MathF.PI * 0.5f * k / stacks;
                float along = end == 0 ? radius * (alpha + MathF.PI * 0.5f) : radius * MathF.PI * 0.5f + straight + radius * alpha;
                bool pole = end == 0 ? k == 0 : k == stacks;
                Row(centre, alpha, along / profile, pole);
            }
        }

        b.Grid(2 * stacks + 1, slices);
        return b.Build();

        void Row(float centre, float alpha, float v, bool pole)
        {
            float cosA = MathF.Cos(alpha), sinA = MathF.Sin(alpha);
            for (int j = 0; j <= slices; j++)
            {
                float u = pole ? (j + 0.5f) / slices : (float)j / slices;
                float theta = u * MathF.PI * 2f;
                float sinT = MathF.Sin(theta), cosT = MathF.Cos(theta);
                Float3 normal = new(cosA * cosT, sinA, cosA * sinT);
                b.Add(new Float3(0f, centre, 0f) + normal * radius, normal, new Float2(u, v),
                    new Float3(-sinT, 0f, cosT), new Float3(-sinA * cosT, cosA, -sinA * sinT));
            }
        }
    }

    /// <summary>
    /// A cone on Y, centred on the origin with its base at -height/2. Each side segment has its own tip vertex, so the
    /// side shades smoothly to the point, and the base is a flat cap.
    /// </summary>
    public static Mesh CreateCone(float radius, float height, int slices = 16)
    {
        slices = Math.Max(3, slices);
        float half = height * 0.5f;
        float slant = MathF.Sqrt(radius * radius + height * height);
        float across = height / slant, rise = radius / slant;
        var b = new PrimitiveBuilder();

        for (int j = 0; j <= slices; j++)
            Side(j, 0f, (float)j / slices);
        uint tips = b.Count;
        for (int j = 0; j < slices; j++)
            Side(j, 1f, (j + 0.5f) / slices);
        for (int j = 0; j < slices; j++)
            b.Triangle((uint)j, (uint)j + 1, tips + (uint)j);

        b.Cap(radius, -half, slices, up: false);
        return b.Build();

        void Side(int j, float v, float u)
        {
            float theta = u * MathF.PI * 2f;
            float sinT = MathF.Sin(theta), cosT = MathF.Cos(theta);
            float ring = radius * (1f - v);
            b.Add(new Float3(ring * cosT, -half + height * v, ring * sinT), new Float3(across * cosT, rise, across * sinT),
                new Float2(u, v), new Float3(-sinT, 0f, cosT), new Float3(-radius * cosT, height, -radius * sinT));
        }
    }

    /// <summary>
    /// Collects a primitive's vertices from exact positions, normals and UV directions, so nothing is averaged and a
    /// seam's two sides shade the same.
    /// </summary>
    private sealed class PrimitiveBuilder
    {
        private readonly List<Float3> _positions = [];
        private readonly List<Float3> _normals = [];
        private readonly List<Float4> _tangents = [];
        private readonly List<Float2> _uvs = [];
        private readonly List<uint> _indices = [];

        public uint Count => (uint)_positions.Count;

        /// <summary>Adds a vertex. <paramref name="uDir"/> and <paramref name="vDir"/> point where u and v grow.</summary>
        public uint Add(Float3 position, Float3 normal, Float2 uv, Float3 uDir, Float3 vDir)
        {
            normal = Float3.Normalize(normal);
            Float3 tangent = Float3.Normalize(uDir - normal * Float3.Dot(normal, uDir));
            float handedness = Float3.Dot(Float3.Cross(normal, tangent), vDir) < 0f ? -1f : 1f;

            _positions.Add(position);
            _normals.Add(normal);
            _tangents.Add(new Float4(tangent.X, tangent.Y, tangent.Z, handedness));
            _uvs.Add(uv);
            return Count - 1;
        }

        /// <summary>Adds a triangle wound to face the way its normals do, dropping one with no area.</summary>
        public void Triangle(uint a, uint b, uint c)
        {
            Float3 face = Float3.Cross(_positions[(int)b] - _positions[(int)a], _positions[(int)c] - _positions[(int)a]);
            if (Float3.LengthSquared(face) < 1e-14f) return;
            if (Float3.Dot(face, _normals[(int)a] + _normals[(int)b] + _normals[(int)c]) < 0f) (b, c) = (c, b);
            _indices.Add(a);
            _indices.Add(b);
            _indices.Add(c);
        }

        public void Quad(uint a, uint b, uint c, uint d)
        {
            Triangle(a, b, c);
            Triangle(a, c, d);
        }

        /// <summary>Joins the last <paramref name="rows"/> + 1 rows of <paramref name="columns"/> + 1 vertices into quads.</summary>
        public void Grid(int rows, int columns)
        {
            uint first = Count - (uint)((rows + 1) * (columns + 1));
            uint stride = (uint)columns + 1;
            for (uint i = 0; i < rows; i++)
                for (uint j = 0; j < columns; j++)
                {
                    uint a = first + i * stride + j;
                    Quad(a, a + 1, a + stride + 1, a + stride);
                }
        }

        /// <summary>A flat round cap at height <paramref name="y"/>, mapped from above with the circle filling UV space.</summary>
        public void Cap(float radius, float y, int slices, bool up)
        {
            Float3 normal = up ? Float3.UnitY : -Float3.UnitY;
            Float3 vDir = up ? Float3.UnitZ : -Float3.UnitZ;
            uint centre = Add(new Float3(0f, y, 0f), normal, new Float2(0.5f, 0.5f), Float3.UnitX, vDir);
            for (int j = 0; j < slices; j++)
            {
                float theta = MathF.PI * 2f * j / slices;
                float x = MathF.Cos(theta), z = MathF.Sin(theta);
                Add(new Float3(x * radius, y, z * radius), normal, new Float2(0.5f + x * 0.5f, 0.5f + (up ? z : -z) * 0.5f), Float3.UnitX, vDir);
            }
            for (int j = 0; j < slices; j++)
                Triangle(centre, centre + 1 + (uint)j, centre + 1 + (uint)((j + 1) % slices));
        }

        public Mesh Build()
        {
            Mesh mesh = new()
            {
                _vertices = [.. _positions],
                _normals = [.. _normals],
                _tangents = [.. _tangents],
                _uv = [.. _uvs],
                _indices = [.. _indices],
            };
            mesh.RecalculateBounds();
            return mesh;
        }
    }

    public static Mesh CreateTriangle(Float3 a, Float3 b, Float3 c)
    {
        Mesh mesh = new()
        {
            _vertices = [a, b, c],
            _indices = [0, 1, 2]
        };
        mesh.RecalculateBounds();
        mesh.RecalculateNormals();
        mesh.RecalculateTangents();
        return mesh;
    }

    private void DeleteGPUBuffers()
    {
        Graphics.DeferDispose(_gpuMesh);
        _gpuMesh = null;
        ReleaseGpuSdf();
    }

    // The field is read only after loading, so the first read of a mesh not yet loaded sees its data
    private T ReadVertexData<T>(Func<T> value)
    {
        EnsureLoaded();
        if (IsReadable == false)
            throw new InvalidOperationException("Mesh is not readable");
        return value();
    }

    private void WriteVertexData<T>(ref T target, T value, int length, bool mustMatchLength = true)
    {
        EnsureLoaded();
        if (IsWritable == false)
            throw new InvalidOperationException("Mesh is not writable");
        if (_vertices?.Length == 0)
            throw new ArgumentException("Vertices data must not be empty when assigning vertex data");
        if ((value == null || length == 0 || length != (_vertices?.Length ?? 0)) && mustMatchLength)
            throw new ArgumentException("Array length should match vertices length");
        changed = true;
        target = value;
    }

    public void Serialize(ref EchoObject compoundTag, SerializationContext ctx)
    {
        using (MemoryStream memoryStream = new())
        using (BinaryWriter writer = new(memoryStream))
        {
            writer.Write((byte)_indexFormat);
            writer.Write((byte)_meshTopology);

            writer.Write(_vertices?.Length ?? 0);
            if (_vertices != null)
            {
                foreach (Float3 vertex in _vertices)
                {
                    writer.Write(vertex.X);
                    writer.Write(vertex.Y);
                    writer.Write(vertex.Z);
                }
            }

            writer.Write(_normals?.Length ?? 0);
            if (_normals != null)
            {
                foreach (Float3 normal in _normals)
                {
                    writer.Write(normal.X);
                    writer.Write(normal.Y);
                    writer.Write(normal.Z);
                }
            }

            writer.Write(_tangents?.Length ?? 0);
            if (_tangents != null)
            {
                foreach (Float4 tangent in _tangents)
                {
                    writer.Write(tangent.X);
                    writer.Write(tangent.Y);
                    writer.Write(tangent.Z);
                    writer.Write(tangent.W);
                }
            }

            writer.Write(_colors?.Length ?? 0);
            if (_colors != null)
            {
                foreach (Color color in _colors)
                {
                    writer.Write(color.R);
                    writer.Write(color.G);
                    writer.Write(color.B);
                    writer.Write(color.A);
                }
            }

            writer.Write(_colors32?.Length ?? 0);
            if (_colors32 != null)
            {
                foreach (Color32 color in _colors32)
                {
                    writer.Write(color.R);
                    writer.Write(color.G);
                    writer.Write(color.B);
                    writer.Write(color.A);
                }
            }

            writer.Write(_uv?.Length ?? 0);
            if (_uv != null)
            {
                foreach (Float2 uv in _uv)
                {
                    writer.Write(uv.X);
                    writer.Write(uv.Y);
                }
            }

            writer.Write(_uv2?.Length ?? 0);
            if (_uv2 != null)
            {
                foreach (Float2 uv in _uv2)
                {
                    writer.Write(uv.X);
                    writer.Write(uv.Y);
                }
            }

            writer.Write(_indices?.Length ?? 0);
            if (_indices != null)
            {
                foreach (uint index in _indices)
                    writer.Write(index);
            }

            writer.Write(_boneIndices?.Length ?? 0);
            if (_boneIndices != null)
            {
                foreach (Float4 boneIndex in _boneIndices)
                {
                    //writer.Write(boneIndex.red);
                    //writer.Write(boneIndex.green);
                    //writer.Write(boneIndex.blue);
                    //writer.Write(boneIndex.alpha);
                    writer.Write(boneIndex.X);
                    writer.Write(boneIndex.Y);
                    writer.Write(boneIndex.Z);
                    writer.Write(boneIndex.W);
                }
            }

            writer.Write(_boneWeights?.Length ?? 0);
            if (_boneWeights != null)
            {
                foreach (Float4 boneWeight in _boneWeights)
                {
                    writer.Write(boneWeight.X);
                    writer.Write(boneWeight.Y);
                    writer.Write(boneWeight.Z);
                    writer.Write(boneWeight.W);
                }
            }

            writer.Write(BindPoses?.Length ?? 0);
            if (BindPoses != null)
            {
                foreach (Float4x4 bindPose in BindPoses)
                {
                    writer.Write(bindPose[0, 0]);
                    writer.Write(bindPose[0, 1]);
                    writer.Write(bindPose[0, 2]);
                    writer.Write(bindPose[0, 3]);

                    writer.Write(bindPose[1, 0]);
                    writer.Write(bindPose[1, 1]);
                    writer.Write(bindPose[1, 2]);
                    writer.Write(bindPose[1, 3]);

                    writer.Write(bindPose[2, 0]);
                    writer.Write(bindPose[2, 1]);
                    writer.Write(bindPose[2, 2]);
                    writer.Write(bindPose[2, 3]);

                    writer.Write(bindPose[3, 0]);
                    writer.Write(bindPose[3, 1]);
                    writer.Write(bindPose[3, 2]);
                    writer.Write(bindPose[3, 3]);
                }
            }

            writer.Write(BoneNames?.Length ?? 0);
            if (BoneNames != null)
            {
                foreach (string boneName in BoneNames)
                    writer.Write(boneName);
            }

            // Submeshes
            writer.Write(_subMeshes.Count);
            foreach (SubMeshDescriptor sub in _subMeshes)
            {
                writer.Write(sub.IndexStart);
                writer.Write(sub.IndexCount);
                writer.Write((int)sub.Topology);
            }

            // Blend shapes (written after submeshes; older meshes simply lack this trailing block)
            writer.Write(_blendShapes.Length);
            foreach (BlendShape bs in _blendShapes)
            {
                writer.Write(bs.Name ?? string.Empty);
                writer.Write(bs.Frames.Length);
                foreach (BlendShapeFrame f in bs.Frames)
                {
                    writer.Write(f.Weight);
                    bool hasN = f.DeltaNormals != null;
                    bool hasT = f.DeltaTangents != null;
                    writer.Write(hasN);
                    writer.Write(hasT);
                    writer.Write(f.DeltaVertices.Length);
                    foreach (Float3 d in f.DeltaVertices) { writer.Write(d.X); writer.Write(d.Y); writer.Write(d.Z); }
                    if (hasN) foreach (Float3 d in f.DeltaNormals) { writer.Write(d.X); writer.Write(d.Y); writer.Write(d.Z); }
                    if (hasT) foreach (Float3 d in f.DeltaTangents) { writer.Write(d.X); writer.Write(d.Y); writer.Write(d.Z); }
                }
            }

            SerializeHeader(compoundTag);
            compoundTag.Add("MeshData", new EchoObject(memoryStream.ToArray()));
            compoundTag.Add("MeshType", new EchoObject((int)_meshTopology));
            compoundTag.Add("MeshIndexFormat", new EchoObject((int)_indexFormat));
            compoundTag.Add("BoundsMinX", new EchoObject(Bounds.Min.X));
            compoundTag.Add("BoundsMinY", new EchoObject(Bounds.Min.Y));
            compoundTag.Add("BoundsMinZ", new EchoObject(Bounds.Min.Z));
            compoundTag.Add("BoundsMaxX", new EchoObject(Bounds.Max.X));
            compoundTag.Add("BoundsMaxY", new EchoObject(Bounds.Max.Y));
            compoundTag.Add("BoundsMaxZ", new EchoObject(Bounds.Max.Z));
            if (_sdf != null) compoundTag.Add("SDF", SerializeSdf(_sdf));
            if (_lods.Count > 0) compoundTag.Add("Lods", SerializeLods(ctx));
        }
    }

    private EchoObject SerializeLods(SerializationContext ctx)
    {
        EchoObject list = EchoObject.NewList();
        foreach (MeshLod lod in _lods)
        {
            EchoObject level = EchoObject.NewCompound();
            if (lod.Mesh is { } own)
            {
                EchoObject mesh = EchoObject.NewCompound();
                own.Serialize(ref mesh, ctx);
                level.Add("Mesh", mesh);
            }
            else
            {
                level.Add("Indices", new EchoObject(MemoryMarshal.AsBytes((lod.Indices ?? []).AsSpan()).ToArray()));
                level.Add("SubMeshes", new EchoObject(MemoryMarshal.AsBytes(lod.SubMeshes.AsSpan()).ToArray()));
            }
            level.Add("ScreenSize", new EchoObject(lod.ScreenSize));
            level.Add("CastShadows", new EchoObject(lod.CastShadows));
            list.ListAdd(level);
        }
        EchoObject tag = EchoObject.NewCompound();
        tag.Add("Levels", list);
        tag.Add("CullScreenSize", new EchoObject(_lodCullScreenSize));
        return tag;
    }

    private void DeserializeLods(EchoObject tag, SerializationContext ctx)
    {
        ReleaseLodIndices();
        _lods = [];
        foreach (EchoObject level in tag["Levels"].List)
        {
            float size = level["ScreenSize"].FloatValue;
            bool castShadows = level.TryGet("CastShadows", out EchoObject? shadows) ? shadows.BoolValue : true;
            if (level.TryGet("Mesh", out EchoObject? meshTag))
            {
                Mesh mesh = new();
                mesh.Deserialize(meshTag, ctx);
                _lods.Add(new MeshLod(mesh, size, castShadows));
            }
            else
            {
                uint[] indices = MemoryMarshal.Cast<byte, uint>(level["Indices"].ByteArrayValue).ToArray();
                SubMeshDescriptor[] subMeshes = MemoryMarshal.Cast<byte, SubMeshDescriptor>(level["SubMeshes"].ByteArrayValue).ToArray();
                _lods.Add(new MeshLod(indices, subMeshes, size, castShadows));
            }
        }
        _lodCullScreenSize = tag.TryGet("CullScreenSize", out EchoObject? cull) ? cull.FloatValue : 0f;
        _lodsChanged = true;
    }

    private static EchoObject SerializeSdf(SdfVolume sdf)
    {
        EchoObject tag = EchoObject.NewCompound();
        tag.Add("Bounds", new EchoObject(MemoryMarshal.AsBytes<Float3>([sdf.Bounds.Min, sdf.Bounds.Max]).ToArray()));
        tag.Add("Resolution", new EchoObject(MemoryMarshal.AsBytes<Int3>([sdf.Resolution]).ToArray()));
        tag.Add("VoxelSize", new EchoObject(sdf.VoxelSize));
        tag.Add("MaxDistance", new EchoObject(sdf.MaxDistance));
        tag.Add("Values", new EchoObject(MemoryMarshal.AsBytes(sdf.Values.AsSpan()).ToArray()));
        if (sdf.SubMeshes.Length > 0) tag.Add("SubMeshes", new EchoObject(sdf.SubMeshes));
        return tag;
    }

    private static SdfVolume DeserializeSdf(EchoObject tag)
    {
        ReadOnlySpan<Float3> bounds = MemoryMarshal.Cast<byte, Float3>(tag["Bounds"].ByteArrayValue);
        return new SdfVolume
        {
            Bounds = new AABB(bounds[0], bounds[1]),
            Resolution = MemoryMarshal.Read<Int3>(tag["Resolution"].ByteArrayValue),
            VoxelSize = tag["VoxelSize"].FloatValue,
            MaxDistance = tag["MaxDistance"].FloatValue,
            Values = MemoryMarshal.Cast<byte, short>(tag["Values"].ByteArrayValue).ToArray(),
            SubMeshes = tag.TryGet("SubMeshes", out EchoObject? subMeshes) ? subMeshes.ByteArrayValue : [],
        };
    }

    public void Deserialize(EchoObject value, SerializationContext ctx)
    {
        DeserializeHeader(value);

        _sdf = value.TryGet("SDF", out EchoObject? sdfTag) ? DeserializeSdf(sdfTag) : null;
        if (value.TryGet("Lods", out EchoObject? lodsTag)) DeserializeLods(lodsTag, ctx);
        else { _lods = []; _lodsChanged = true; }
        _meshTopology = (Topology)value["MeshType"].IntValue;
        _indexFormat = (IndexFormat)value["MeshIndexFormat"].IntValue;
        Bounds = new AABB(
            new Float3(value["BoundsMinX"].FloatValue, value["BoundsMinY"].FloatValue, value["BoundsMinZ"].FloatValue),
            new Float3(value["BoundsMaxX"].FloatValue, value["BoundsMaxY"].FloatValue, value["BoundsMaxZ"].FloatValue)
        );

        using (MemoryStream memoryStream = new(value["MeshData"].ByteArrayValue))
        using (BinaryReader reader = new(memoryStream))
        {
            _indexFormat = (IndexFormat)reader.ReadByte();
            _meshTopology = (Topology)reader.ReadByte();

            int vertexCount = reader.ReadInt32();
            _vertices = new Float3[vertexCount];
            for (int i = 0; i < vertexCount; i++)
                _vertices[i] = new Float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

            int normalCount = reader.ReadInt32();
            if (normalCount > 0)
            {
                _normals = new Float3[normalCount];
                for (int i = 0; i < normalCount; i++)
                    _normals[i] = new Float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            }

            int tangentCount = reader.ReadInt32();
            if (tangentCount > 0)
            {
                _tangents = new Float4[tangentCount];
                for (int i = 0; i < tangentCount; i++)
                    _tangents[i] = new Float4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            }

            int colorCount = reader.ReadInt32();
            if (colorCount > 0)
            {
                _colors = new Color[colorCount];
                for (int i = 0; i < colorCount; i++)
                    _colors[i] = new Color(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            }

            int color32Count = reader.ReadInt32();
            if (color32Count > 0)
            {
                _colors32 = new Color32[color32Count];
                for (int i = 0; i < color32Count; i++)
                    _colors32[i] = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
            }

            int uvCount = reader.ReadInt32();
            if (uvCount > 0)
            {
                _uv = new Float2[uvCount];
                for (int i = 0; i < uvCount; i++)
                    _uv[i] = new Float2(reader.ReadSingle(), reader.ReadSingle());
            }

            int uv2Count = reader.ReadInt32();
            if (uv2Count > 0)
            {
                _uv2 = new Float2[uv2Count];
                for (int i = 0; i < uv2Count; i++)
                    _uv2[i] = new Float2(reader.ReadSingle(), reader.ReadSingle());
            }

            int indexCount = reader.ReadInt32();
            if (indexCount > 0)
            {
                _indices = new uint[indexCount];
                for (int i = 0; i < indexCount; i++)
                    _indices[i] = reader.ReadUInt32();
            }

            int boneIndexCount = reader.ReadInt32();
            if (boneIndexCount > 0)
            {
                _boneIndices = new Float4[boneIndexCount];
                for (int i = 0; i < boneIndexCount; i++)
                {
                    //boneIndices[i] = new Color32(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte());
                    _boneIndices[i] = new Float4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                }
            }

            int boneWeightCount = reader.ReadInt32();
            if (boneWeightCount > 0)
            {
                _boneWeights = new Float4[boneWeightCount];
                for (int i = 0; i < boneWeightCount; i++)
                    _boneWeights[i] = new Float4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            }

            int bindPosesCount = reader.ReadInt32();
            if (bindPosesCount > 0)
            {
                BindPoses = new Float4x4[bindPosesCount];
                for (int i = 0; i < bindPosesCount; i++)
                {
                    var val = new Float4x4();

                    val[0, 0] = reader.ReadSingle();
                    val[0, 1] = reader.ReadSingle();
                    val[0, 2] = reader.ReadSingle();
                    val[0, 3] = reader.ReadSingle();

                    val[1, 0] = reader.ReadSingle();
                    val[1, 1] = reader.ReadSingle();
                    val[1, 2] = reader.ReadSingle();
                    val[1, 3] = reader.ReadSingle();

                    val[2, 0] = reader.ReadSingle();
                    val[2, 1] = reader.ReadSingle();
                    val[2, 2] = reader.ReadSingle();
                    val[2, 3] = reader.ReadSingle();

                    val[3, 0] = reader.ReadSingle();
                    val[3, 1] = reader.ReadSingle();
                    val[3, 2] = reader.ReadSingle();
                    val[3, 3] = reader.ReadSingle();

                    BindPoses[i] = val;
                }
            }

            // Try to read bone names
            int boneNamesCount = reader.ReadInt32();
            if (boneNamesCount > 0)
            {
                BoneNames = new string[boneNamesCount];
                for (int i = 0; i < boneNamesCount; i++)
                    BoneNames[i] = reader.ReadString();
            }

            // Try to read submeshes (may not exist in older mesh data)
            _subMeshes.Clear();
            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                try
                {
                    int subMeshCount = reader.ReadInt32();
                    for (int i = 0; i < subMeshCount; i++)
                    {
                        int start = reader.ReadInt32();
                        int count = reader.ReadInt32();
                        var topo = (Topology)reader.ReadInt32();
                        _subMeshes.Add(new SubMeshDescriptor(start, count, topo));
                    }
                }
                catch { /* Old format without submeshes ignore */ }
            }

            // Blend shapes (trailing block; absent in meshes serialized before morph support)
            _blendShapes = Array.Empty<BlendShape>();
            if (reader.BaseStream.Position < reader.BaseStream.Length)
            {
                try
                {
                    int bsCount = reader.ReadInt32();
                    var list = new BlendShape[bsCount];
                    for (int i = 0; i < bsCount; i++)
                    {
                        var bs = new BlendShape { Name = reader.ReadString() };
                        int frameCount = reader.ReadInt32();
                        bs.Frames = new BlendShapeFrame[frameCount];
                        for (int fi = 0; fi < frameCount; fi++)
                        {
                            var f = new BlendShapeFrame { Weight = reader.ReadSingle() };
                            bool hasN = reader.ReadBoolean();
                            bool hasT = reader.ReadBoolean();
                            int dvCount = reader.ReadInt32();
                            f.DeltaVertices = new Float3[dvCount];
                            for (int v = 0; v < dvCount; v++)
                                f.DeltaVertices[v] = new Float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                            if (hasN)
                            {
                                f.DeltaNormals = new Float3[dvCount];
                                for (int v = 0; v < dvCount; v++)
                                    f.DeltaNormals[v] = new Float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                            }
                            if (hasT)
                            {
                                f.DeltaTangents = new Float3[dvCount];
                                for (int v = 0; v < dvCount; v++)
                                    f.DeltaTangents[v] = new Float3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                            }
                            bs.Frames[fi] = f;
                        }
                        list[i] = bs;
                    }
                    _blendShapes = list;
                }
                catch { /* Old format without blend shapes ignore */ }
            }

            changed = true;
        }
    }
}

/// <summary>
/// Converts between <see cref="Mesh"/> and <see cref="GeometryData"/>, so the geometry operators can work
/// on engine meshes.
/// <para/>
/// Mesh vertices that share a position become one geometry vertex, and everything a mesh vertex carries
/// (normal, tangent, UVs, color, skinning, blend shape offsets) is kept per corner on the loops. Split
/// vertices therefore show up as loops at one vertex with different values, which is what the operators
/// treat as seams, so both sides of a split stay joined. Each face records its submesh.
/// <para/>
/// A triangle that reuses corners another triangle already took, like the back of a double sided card,
/// goes onto its own copy of those vertices so each side stays a clean surface. A triangle whose corners
/// share a position gets vertices of its own and is kept as it is.
/// <para/>
/// Skinning comes back in a canonical slot order: sorted by bone, unused slots on bone 0.
/// </summary>
public static class MeshGeometry
{
    // Loop attributes
    public const string Normal = "normal";
    public const string Tangent = "tangent";
    public const string UV = "uv";
    public const string UV2 = "uv2";
    public const string VertexColor = "color";
    public const string BoneIndices = "bone_indices";
    public const string BoneWeights = "bone_weights";

    // Face attributes
    public const string SubMesh = "submesh";

    public const string BlendShapePrefix = "blendshape/";

    public static string BlendShapePosition(int shape, int frame) => $"{BlendShapePrefix}{shape}/{frame}/position";
    public static string BlendShapeNormal(int shape, int frame) => $"{BlendShapePrefix}{shape}/{frame}/normal";
    public static string BlendShapeTangent(int shape, int frame) => $"{BlendShapePrefix}{shape}/{frame}/tangent";

    /// <summary>One blend shape frame's attribute names, resolved once rather than per corner.</summary>
    private readonly struct FrameNames(int shape, int frame)
    {
        public readonly string Position = BlendShapePosition(shape, frame);
        public readonly string Normal = BlendShapeNormal(shape, frame);
        public readonly string Tangent = BlendShapeTangent(shape, frame);
    }

    /// <summary>
    /// Builds geometry from a triangle mesh. Throws for a submesh with triangles in another topology. With
    /// <paramref name="joinDegrees"/> at zero or more, neighbouring triangles turned less than that against each other are
    /// joined into one face by a hidden edge, only where their corners on that edge carry the same values, so texture seams
    /// and split normals stay apart.
    /// </summary>
    public static GeometryData ToGeometryData(Mesh mesh, float joinDegrees = -1f)
    {
        GeometryData geometry = BuildGeometry(mesh);
        if (joinDegrees >= 0f) JoinFlatTriangles(geometry, joinDegrees);
        return geometry;
    }

    private static void JoinFlatTriangles(GeometryData geometry, float degrees)
    {
        float limit = MathF.Cos(degrees * MathF.PI / 180f);
        List<string> names = geometry.LoopAttributeNames();
        foreach (GeometryData.Edge edge in geometry.Edges)
        {
            List<GeometryData.Face> faces = edge.NeighborFaces();
            if (faces.Count != 2 || Float3.Dot(faces[0].Normal(), faces[1].Normal()) < limit) continue;
            if (CornersMatch(faces[0], faces[1], edge.Vert1, names) && CornersMatch(faces[0], faces[1], edge.Vert2, names)) edge.IsHidden = true;
        }
    }

    private static bool CornersMatch(GeometryData.Face a, GeometryData.Face b, GeometryData.Vertex at, List<string> names)
    {
        GeometryData.Loop? first = CornerAt(a, at), second = CornerAt(b, at);
        if (first == null || second == null) return false;
        foreach (string name in names)
        {
            bool hasFirst = first.TryGetAttribute(name, out GeometryData.AttributeValue? x);
            bool hasSecond = second.TryGetAttribute(name, out GeometryData.AttributeValue? y);
            if (hasFirst != hasSecond) return false;
            if (!hasFirst) continue;
            if (!SameValue(x!, y!)) return false;
        }
        return true;
    }

    private static GeometryData.Loop? CornerAt(GeometryData.Face face, GeometryData.Vertex vertex)
    {
        GeometryData.Loop loop = face.Loop!;
        do
        {
            if (loop.Vert == vertex) return loop;
            loop = loop.Next!;
        } while (loop != face.Loop);
        return null;
    }

    private static bool SameValue(GeometryData.AttributeValue x, GeometryData.AttributeValue y)
    {
        switch (x, y)
        {
            case (GeometryData.FloatAttributeValue f, GeometryData.FloatAttributeValue g):
                if (f.Data.Length != g.Data.Length) return false;
                for (int i = 0; i < f.Data.Length; i++)
                    if (MathF.Abs(f.Data[i] - g.Data[i]) > 1e-5f) return false;
                return true;
            case (GeometryData.IntAttributeValue n, GeometryData.IntAttributeValue m):
                return n.Data.AsSpan().SequenceEqual(m.Data);
            default:
                return false;
        }
    }

    private static GeometryData BuildGeometry(Mesh mesh)
    {
        for (int s = 0; s < mesh.SubMeshCount; s++)
        {
            SubMeshDescriptor sub = mesh.GetSubMesh(s);
            if (sub.IndexCount > 0 && sub.Topology != Topology.Triangles)
                throw new InvalidOperationException($"Mesh '{mesh.Name}' has a {sub.Topology} submesh, only triangle meshes convert to geometry.");
        }

        Float3[] positions = mesh.Vertices;
        uint[] indices = mesh.Indices;
        BlendShape[] shapes = mesh.BlendShapes;
        int count = positions.Length;

        Float3[] normals = Usable(mesh, mesh.Normals, count, "normals");
        Float4[] tangents = Usable(mesh, mesh.Tangents, count, "tangents");
        Float2[] uv = Usable(mesh, mesh.UV, count, "UVs");
        Float2[] uv2 = Usable(mesh, mesh.UV2, count, "second UVs");
        Color[] colors = Usable(mesh, mesh.Colors, count, "colors");
        Color32[] colors32 = colors.Length == 0 ? Usable(mesh, mesh.Colors32, count, "colors") : [];
        Float4[] boneIndices = Usable(mesh, mesh.BoneIndices, count, "bone indices");
        Float4[] boneWeights = Usable(mesh, mesh.BoneWeights, count, "bone weights");
        bool hasSkin = boneIndices.Length > 0 && boneWeights.Length > 0;

        var geometry = new GeometryData();
        if (normals.Length > 0) geometry.AddLoopAttribute(Normal, GeometryData.AttributeBaseType.Float, 3);
        if (tangents.Length > 0) geometry.AddLoopAttribute(Tangent, GeometryData.AttributeBaseType.Float, 4);
        if (uv.Length > 0) geometry.AddLoopAttribute(UV, GeometryData.AttributeBaseType.Float, 2);
        if (uv2.Length > 0) geometry.AddLoopAttribute(UV2, GeometryData.AttributeBaseType.Float, 2);
        if (colors.Length > 0 || colors32.Length > 0) geometry.AddLoopAttribute(VertexColor, GeometryData.AttributeBaseType.Float, 4);
        if (hasSkin)
        {
            geometry.AddLoopAttribute(BoneIndices, GeometryData.AttributeBaseType.Int, 4);
            geometry.AddLoopAttribute(BoneWeights, GeometryData.AttributeBaseType.Float, 4);
        }

        var frames = new List<(BlendShapeFrame Frame, FrameNames Names, bool Normals, bool Tangents)>();
        for (int s = 0; s < shapes.Length; s++)
        {
            for (int f = 0; f < shapes[s].Frames.Length; f++)
            {
                BlendShapeFrame frame = shapes[s].Frames[f];
                var names = new FrameNames(s, f);
                bool hasNormals = frame.DeltaNormals?.Length == count, hasTangents = frame.DeltaTangents?.Length == count;
                geometry.AddLoopAttribute(names.Position, GeometryData.AttributeBaseType.Float, 3);
                if (hasNormals) geometry.AddLoopAttribute(names.Normal, GeometryData.AttributeBaseType.Float, 3);
                if (hasTangents) geometry.AddLoopAttribute(names.Tangent, GeometryData.AttributeBaseType.Float, 3);
                frames.Add((frame, names, hasNormals, hasTangents));
            }
        }
        geometry.AddFaceAttribute(SubMesh, GeometryData.AttributeBaseType.Int, 1);

        // Vertices that share a position share a geometry vertex
        int[] weld = new int[count];
        var points = new Dictionary<Float3, int>(count, PositionComparer.Instance);
        var basePoints = new List<Float3>();
        for (int i = 0; i < count; i++)
        {
            if (!points.TryGetValue(positions[i], out weld[i]))
            {
                weld[i] = points[positions[i]] = basePoints.Count;
                basePoints.Add(positions[i]);
            }
        }

        // Layer 0 holds every point. A triangle goes on the lowest layer where neither its three points nor
        // any of its edges in the same direction are taken yet, onto copies of those points. A back face runs
        // its edges against the front's, so it always lands a layer up whatever order the triangles come in,
        // and each side stays a clean surface.
        var layers = new Dictionary<(int Point, int Layer), GeometryData.Vertex>();
        var layerTriangles = new List<HashSet<(int, int, int)>>();
        var layerEdges = new List<HashSet<(int, int)>>();
        GeometryData.Vertex VertexAt(int point, int layer)
        {
            if (!layers.TryGetValue((point, layer), out GeometryData.Vertex? vertex))
                layers[(point, layer)] = vertex = geometry.AddVertex(basePoints[point]);
            return vertex;
        }

        int LayerFor(int a, int b, int c)
        {
            (int, int, int) key = Sorted(a, b, c);
            (int, int) ab = (a, b), bc = (b, c), ca = (c, a);
            for (int layer = 0; ; layer++)
            {
                if (layer == layerTriangles.Count)
                {
                    layerTriangles.Add([]);
                    layerEdges.Add([]);
                }
                HashSet<(int, int)> edges = layerEdges[layer];
                if (layerTriangles[layer].Contains(key) || edges.Contains(ab) || edges.Contains(bc) || edges.Contains(ca)) continue;

                layerTriangles[layer].Add(key);
                edges.Add(ab);
                edges.Add(bc);
                edges.Add(ca);
                return layer;
            }
        }

        var corners = new GeometryData.Vertex[3];
        for (int s = 0; s < mesh.SubMeshCount; s++)
        {
            SubMeshDescriptor sub = mesh.GetSubMesh(s);
            for (int i = sub.IndexStart; i + 2 < sub.IndexStart + sub.IndexCount; i += 3)
            {
                int a = weld[indices[i]], b = weld[indices[i + 1]], c = weld[indices[i + 2]];
                if (a == b || b == c || a == c)
                {
                    // Corners sharing a position, like a card the shader spreads out from its pivot, get
                    // vertices of their own so the triangle survives untouched
                    corners[0] = geometry.AddVertex(basePoints[a]);
                    corners[1] = geometry.AddVertex(basePoints[b]);
                    corners[2] = geometry.AddVertex(basePoints[c]);
                }
                else
                {
                    int layer = LayerFor(a, b, c);
                    corners[0] = VertexAt(a, layer);
                    corners[1] = VertexAt(b, layer);
                    corners[2] = VertexAt(c, layer);
                }
                GeometryData.Face? face = geometry.AddFace(corners);
                if (face == null) continue;
                face.SetAttribute(SubMesh, new GeometryData.IntAttributeValue(s));

                for (int k = 0; k < 3; k++)
                {
                    int source = (int)indices[i + k];
                    GeometryData.Loop element = face.GetLoop(corners[k])!;
                    if (normals.Length > 0) Set(element, Normal, normals[source]);
                    if (tangents.Length > 0) Set(element, Tangent, tangents[source]);
                    if (uv.Length > 0) Set(element, UV, uv[source]);
                    if (uv2.Length > 0) Set(element, UV2, uv2[source]);
                    if (colors.Length > 0) Set(element, VertexColor, colors[source]);
                    if (colors32.Length > 0) Set(element, VertexColor, colors32[source]);
                    if (hasSkin)
                        SetSkin(Ints(element, BoneIndices), Floats(element, BoneWeights), boneIndices[source], boneWeights[source]);
                    foreach ((BlendShapeFrame? frame, FrameNames names, bool hasNormals, bool hasTangents) in frames)
                    {
                        Set(element, names.Position, frame.DeltaVertices.Length == count ? frame.DeltaVertices[source] : Float3.Zero);
                        if (hasNormals) Set(element, names.Normal, frame.DeltaNormals![source]);
                        if (hasTangents) Set(element, names.Tangent, frame.DeltaTangents![source]);
                    }
                }
            }
        }

        // Points no triangle used still belong to the mesh, as loose vertices
        for (int p = 0; p < basePoints.Count; p++) VertexAt(p, 0);

        return geometry;
    }

    /// <summary>
    /// Builds a mesh from geometry. One mesh vertex is made per distinct corner of each geometry vertex.
    /// <paramref name="template"/> supplies what geometry does not carry: name, bind poses, bone names,
    /// blend shape names and frame weights, whether colors were bytes, and the submesh count, so a submesh
    /// that lost every triangle still keeps its slot and the material order holds. Without one, byte colors
    /// come back as float colors. <paramref name="sources"/>, when given, gets the geometry vertex of each mesh vertex.
    /// </summary>
    public static Mesh ToMesh(GeometryData geometry, Mesh? template = null, List<GeometryData.Vertex>? sources = null)
    {
        Mesh? source = template.IsValid() ? template : null;
        bool hasNormals = geometry.HasLoopAttribute(Normal), hasTangents = geometry.HasLoopAttribute(Tangent);
        bool hasUV = geometry.HasLoopAttribute(UV), hasUV2 = geometry.HasLoopAttribute(UV2);
        bool hasColor = geometry.HasLoopAttribute(VertexColor);
        bool hasSkin = geometry.HasLoopAttribute(BoneIndices) && geometry.HasLoopAttribute(BoneWeights);

        // Blend shape layout comes from the template when there is one, otherwise from the attributes found
        var frameCounts = new List<int>();
        if (source.IsValid())
        {
            foreach (BlendShape shape in source.BlendShapes) frameCounts.Add(shape.Frames.Length);
        }
        else
        {
            for (int s = 0; geometry.HasLoopAttribute(BlendShapePosition(s, 0)); s++)
            {
                int frames = 0;
                while (geometry.HasLoopAttribute(BlendShapePosition(s, frames))) frames++;
                frameCounts.Add(frames);
            }
        }

        var frameNames = new List<FrameNames>();
        for (int s = 0; s < frameCounts.Count; s++)
            for (int f = 0; f < frameCounts[s]; f++)
                frameNames.Add(new FrameNames(s, f));

        var loopNames = new List<string>();
        foreach (GeometryData.AttributeDefinition def in geometry.LoopAttributes) loopNames.Add(def.Name);

        var positions = new List<Float3>();
        var normals = new List<Float3>();
        var tangents = new List<Float4>();
        var uv = new List<Float2>();
        var uv2 = new List<Float2>();
        var colors = new List<Color>();
        var boneIndices = new List<Float4>();
        var boneWeights = new List<Float4>();
        var deltaPositions = new List<List<Float3>>();
        var deltaNormals = new List<List<Float3>?>();
        var deltaTangents = new List<List<Float3>?>();
        foreach (FrameNames names in frameNames)
        {
            deltaPositions.Add([]);
            deltaNormals.Add(geometry.HasLoopAttribute(names.Normal) ? [] : null);
            deltaTangents.Add(geometry.HasLoopAttribute(names.Tangent) ? [] : null);
        }

        var emitted = new Dictionary<GeometryData.Vertex, List<(GeometryData.Loop Loop, int Index)>>();
        int Emit(GeometryData.Loop loop)
        {
            GeometryData.Vertex vertex = loop.Vert;
            if (!emitted.TryGetValue(vertex, out List<(GeometryData.Loop Loop, int Index)>? list))
                emitted[vertex] = list = [with(1)];
            foreach ((GeometryData.Loop? other, int index) in list)
                if (SameValues(other, loop, loopNames)) return index;

            int created = positions.Count;
            list.Add((loop, created));

            positions.Add(vertex.Point);
            sources?.Add(vertex);
            if (hasNormals) normals.Add(Float3Of(loop, Normal));
            if (hasTangents) tangents.Add(Float4Of(loop, Tangent));
            if (hasUV) uv.Add(Float2Of(loop, UV));
            if (hasUV2) uv2.Add(Float2Of(loop, UV2));
            if (hasColor)
            {
                Float4 c = Float4Of(loop, VertexColor);
                colors.Add(new Color(c.X, c.Y, c.Z, c.W));
            }
            if (hasSkin)
            {
                int[] ids = loop.TryGetAttribute(BoneIndices, out GeometryData.AttributeValue? value) && value is GeometryData.IntAttributeValue n ? n.Data : new int[4];
                boneIndices.Add(new Float4(ids[0], ids[1], ids[2], ids[3]));
                boneWeights.Add(Float4Of(loop, BoneWeights));
            }
            for (int layer = 0; layer < frameNames.Count; layer++)
            {
                deltaPositions[layer].Add(Float3Of(loop, frameNames[layer].Position));
                deltaNormals[layer]?.Add(Float3Of(loop, frameNames[layer].Normal));
                deltaTangents[layer]?.Add(Float3Of(loop, frameNames[layer].Tangent));
            }
            return created;
        }

        int subMeshCount = source.IsValid() ? source.SubMeshCount : 1;
        foreach (GeometryData.Face face in geometry.Faces)
            subMeshCount = Math.Max(subMeshCount, SubMeshOf(face) + 1);

        var subIndices = new List<uint>[subMeshCount];
        for (int s = 0; s < subMeshCount; s++) subIndices[s] = [];
        var cornerList = new List<GeometryData.Loop>();
        var flat = new List<Float2>();
        var cut = new List<int>();

        foreach (GeometryData.Face face in geometry.Faces)
        {
            if (face.VertCount < 3 || face.Loop == null) continue;

            // Convex faces fan out from their first corner, concave ones are ear clipped in their own plane
            List<uint> target = subIndices[Math.Max(0, SubMeshOf(face))];
            GeometryData.Loop first = face.Loop;
            if (face.VertCount > 3 && ConcaveCut(face, cornerList, flat, cut))
            {
                for (int i = 0; i < cut.Count; i++) target.Add((uint)Emit(cornerList[cut[i]]));
                continue;
            }
            for (GeometryData.Loop loop = first.Next!; loop.Next != first; loop = loop.Next!)
            {
                target.Add((uint)Emit(first));
                target.Add((uint)Emit(loop));
                target.Add((uint)Emit(loop.Next!));
            }
        }

        var mesh = new Mesh { Name = source.IsValid() ? source.Name : "Mesh" };
        if (source.IsValid() && source.BindPoses is { } bindPoses) mesh.BindPoses = (Float4x4[])bindPoses.Clone();
        if (source.IsValid() && source.BoneNames is { } boneNames) mesh.BoneNames = (string[])boneNames.Clone();

        // Nothing to draw: vertex streams cannot be assigned without vertices, so only the submesh slots stay
        if (positions.Count == 0)
        {
            mesh.SetSubMeshCount(subMeshCount);
            return mesh;
        }

        mesh.Vertices = [.. positions];
        if (hasNormals) mesh.Normals = [.. normals];
        if (hasTangents) mesh.Tangents = [.. tangents];
        if (hasUV) mesh.UV = [.. uv];
        if (hasUV2) mesh.UV2 = [.. uv2];
        if (hasColor)
        {
            if (source.IsValid() && source.HasColors32 && !source.HasColors)
            {
                var bytes = new Color32[colors.Count];
                for (int i = 0; i < bytes.Length; i++)
                    bytes[i] = new Color32(ToByte(colors[i].R), ToByte(colors[i].G), ToByte(colors[i].B), ToByte(colors[i].A));
                mesh.Colors32 = bytes;
            }
            else
            {
                mesh.Colors = [.. colors];
            }
        }
        if (hasSkin)
        {
            mesh.BoneIndices = [.. boneIndices];
            mesh.BoneWeights = [.. boneWeights];
        }
        if (frameCounts.Count > 0)
        {
            var shapes = new BlendShape[frameCounts.Count];
            int layer = 0;
            for (int s = 0; s < shapes.Length; s++)
            {
                BlendShape? shape = source.IsValid() && s < source.BlendShapes.Length ? source.BlendShapes[s] : null;
                shapes[s] = new BlendShape { Name = shape?.Name ?? $"Shape{s}", Frames = new BlendShapeFrame[frameCounts[s]] };
                for (int f = 0; f < frameCounts[s]; f++, layer++)
                {
                    shapes[s].Frames[f] = new BlendShapeFrame
                    {
                        Weight = shape != null && f < shape.Frames.Length ? shape.Frames[f].Weight : 100f,
                        DeltaVertices = [.. deltaPositions[layer]],
                        DeltaNormals = deltaNormals[layer]?.ToArray(),
                        DeltaTangents = deltaTangents[layer]?.ToArray(),
                    };
                }
            }
            mesh.BlendShapes = shapes;
        }

        var all = new List<uint>();
        foreach (List<uint> list in subIndices) all.AddRange(list);
        mesh.IndexFormat = positions.Count > ushort.MaxValue ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.MeshTopology = Topology.Triangles;
        mesh.Indices = [.. all];

        int start = 0;
        mesh.SetSubMeshCount(subMeshCount);
        for (int s = 0; s < subMeshCount; s++)
        {
            mesh.SetSubMesh(s, new SubMeshDescriptor(start, subIndices[s].Count));
            start += subIndices[s].Count;
        }

        if (positions.Count > 0) mesh.RecalculateBounds();
        return mesh;
    }

    /// <summary>The stream when it covers every vertex, otherwise empty, with a warning when it was there but the wrong length.</summary>
    private static T[] Usable<T>(Mesh mesh, T[] stream, int count, string what)
    {
        if (stream.Length == count) return stream;
        if (stream.Length > 0)
            Debug.LogWarning($"Mesh '{mesh.Name}' has {stream.Length} {what} for {count} vertices, so they were left out of its geometry.");
        return [];
    }

    /// <summary>
    /// Writes skinning in one canonical form: indices rounded, unused slots pointing at bone 0, slots sorted
    /// by bone. It deforms the same, and the same bones always compare equal however they were ordered.
    /// </summary>
    private static void SetSkin(int[] ids, float[] weights, Float4 index, Float4 weight)
    {
        Span<(int Bone, float Weight)> slots =
        [
            (weight.X == 0 ? 0 : (int)MathF.Round(index.X), weight.X),
            (weight.Y == 0 ? 0 : (int)MathF.Round(index.Y), weight.Y),
            (weight.Z == 0 ? 0 : (int)MathF.Round(index.Z), weight.Z),
            (weight.W == 0 ? 0 : (int)MathF.Round(index.W), weight.W),
        ];
        slots.Sort((x, y) => x.Bone != y.Bone ? x.Bone.CompareTo(y.Bone) : x.Weight.CompareTo(y.Weight));
        for (int i = 0; i < 4; i++)
        {
            ids[i] = slots[i].Bone;
            weights[i] = slots[i].Weight;
        }
    }

    /// <summary>
    /// The triangles of a face that is not convex, cut by ear clipping in its plane, as indices into its corners. False
    /// for a convex face, or one with no triangles to clip, which fan out instead.
    /// </summary>
    private static bool ConcaveCut(GeometryData.Face face, List<GeometryData.Loop> corners, List<Float2> flat, List<int> cut)
    {
        corners.Clear();
        GeometryData.Loop loop = face.Loop!;
        do
        {
            corners.Add(loop);
            loop = loop.Next!;
        } while (loop != face.Loop);

        Float3 normal = face.Normal();
        if (Float3.LengthSquared(normal) < 1e-12f) return false;
        var frame = new PlaneFrame(normal, corners[0].Vert.Point);
        flat.Clear();
        foreach (GeometryData.Loop corner in corners) flat.Add(frame.To2D(corner.Vert.Point));

        int n = flat.Count;
        bool convex = true;
        for (int i = 0; i < n && convex; i++)
        {
            Float2 a = flat[(i + n - 1) % n], b = flat[i], c = flat[(i + 1) % n];
            convex = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X) >= -1e-9f;
        }
        if (convex) return false;

        List<int> triangles = Polygon2D.Triangulate(flat);
        if (triangles.Count == 0) return false;
        cut.Clear();
        cut.AddRange(triangles);
        return true;
    }

    private static (int, int, int) Sorted(int a, int b, int c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return (a, b, c);
    }

    private static int SubMeshOf(GeometryData.Face face)
        => face.TryGetAttribute(SubMesh, out GeometryData.AttributeValue? value) && value is GeometryData.IntAttributeValue n && n.Data.Length > 0 ? n.Data[0] : 0;

    private static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value * 255f), 0f, 255f);

    private static bool SameValues(GeometryData.Loop a, GeometryData.Loop b, List<string> names)
    {
        foreach (string name in names)
        {
            a.TryGetAttribute(name, out GeometryData.AttributeValue? va);
            b.TryGetAttribute(name, out GeometryData.AttributeValue? vb);
            if (va is GeometryData.FloatAttributeValue fa && vb is GeometryData.FloatAttributeValue fb)
            {
                if (!fa.Data.AsSpan().SequenceEqual(fb.Data)) return false;
            }
            else if (va is GeometryData.IntAttributeValue ia && vb is GeometryData.IntAttributeValue ib)
            {
                if (!ia.Data.AsSpan().SequenceEqual(ib.Data)) return false;
            }
            else if (va != null || vb != null)
            {
                return false;
            }
        }
        return true;
    }

    private static float[]? Read(GeometryData.Element element, string name)
        => element.TryGetAttribute(name, out GeometryData.AttributeValue? value) && value is GeometryData.FloatAttributeValue f ? f.Data : null;

    private static Float2 Float2Of(GeometryData.Element element, string name)
        => Read(element, name) is { Length: >= 2 } d ? new Float2(d[0], d[1]) : Float2.Zero;

    private static Float3 Float3Of(GeometryData.Element element, string name)
        => Read(element, name) is { Length: >= 3 } d ? new Float3(d[0], d[1], d[2]) : Float3.Zero;

    private static Float4 Float4Of(GeometryData.Element element, string name)
        => Read(element, name) is { Length: >= 4 } d ? new Float4(d[0], d[1], d[2], d[3]) : Float4.Zero;

    private static float[] Floats(GeometryData.Element element, string name)
        => element.TryGetAttribute(name, out GeometryData.AttributeValue? value) ? ((GeometryData.FloatAttributeValue)value).Data : throw new KeyNotFoundException(name);

    private static int[] Ints(GeometryData.Element element, string name)
        => element.TryGetAttribute(name, out GeometryData.AttributeValue? value) ? ((GeometryData.IntAttributeValue)value).Data : throw new KeyNotFoundException(name);

    private static void Set(GeometryData.Element element, string name, Float2 v)
    {
        float[] d = Floats(element, name);
        d[0] = v.X; d[1] = v.Y;
    }

    private static void Set(GeometryData.Element element, string name, Float3 v)
    {
        float[] d = Floats(element, name);
        d[0] = v.X; d[1] = v.Y; d[2] = v.Z;
    }

    private static void Set(GeometryData.Element element, string name, Float4 v)
    {
        float[] d = Floats(element, name);
        d[0] = v.X; d[1] = v.Y; d[2] = v.Z; d[3] = v.W;
    }

    private static void Set(GeometryData.Element element, string name, Color v)
    {
        float[] d = Floats(element, name);
        d[0] = v.R; d[1] = v.G; d[2] = v.B; d[3] = v.A;
    }

    private static void Set(GeometryData.Element element, string name, Color32 v)
    {
        float[] d = Floats(element, name);
        d[0] = v.R / 255f; d[1] = v.G / 255f; d[2] = v.B / 255f; d[3] = v.A / 255f;
    }

    /// <summary>Exact position equality, with negative zero treated as zero and a hash that mixes all three axes.</summary>
    private sealed class PositionComparer : IEqualityComparer<Float3>
    {
        public static readonly PositionComparer Instance = new();

        public bool Equals(Float3 a, Float3 b) => a.X == b.X && a.Y == b.Y && a.Z == b.Z;

        public int GetHashCode(Float3 p) => HashCode.Combine(Bits(p.X), Bits(p.Y), Bits(p.Z));

        private static int Bits(float value) => value == 0f ? 0 : BitConverter.SingleToInt32Bits(value);
    }
}
