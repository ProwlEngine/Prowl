// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Writable mesh form used through the pipeline. Stores positions/normals/tangents/UVs as
/// independent buffers so individual streams can be added, removed, or replaced cheaply.
/// </summary>
public sealed class IntermediateMesh
{
    /// <summary>Mesh name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Vertex positions in local mesh space. Every other per-vertex stream runs parallel to this one.</summary>
    public List<Float3> Positions { get; set; } = [];

    /// <summary>Vertex normals, or <c>null</c> if the source did not provide them and none have been generated yet.</summary>
    public List<Float3>? Normals { get; set; }

    /// <summary>
    /// Vertex tangents, or <c>null</c> if absent: xyz is the tangent direction and w the bitangent
    /// sign (+1 or -1).
    /// </summary>
    public List<Float4>? Tangents { get; set; }

    /// <summary>Vertex colors for color channel 0, or <c>null</c> when absent.</summary>
    public List<Color>? Colors0 { get; set; }

    /// <summary>Texture coordinate channels (UV0..UV7). Unused slots are <c>null</c>.</summary>
    public List<Float2>?[] UVs { get; } = new List<Float2>?[Mesh.MaxUVChannels];

    /// <summary>The mesh's faces, as runs of indices into the vertex streams.</summary>
    public FaceList Faces { get; set; } = new();

    /// <summary>
    /// Per-vertex joint indices when skinned. Packed as <c>vertexCount * MaxInfluencesPerVertex</c>
    /// integers; the bone indices are local to the owning skin's joint list. <c>null</c> when not
    /// skinned. The <see cref="PostProcess.LimitBoneWeightsStep"/> truncates to 4 influences.
    /// </summary>
    public int[]? VertexJoints { get; set; }

    /// <summary>
    /// Per-vertex bone weights, parallel to <see cref="VertexJoints"/>. <c>null</c> when not skinned.
    /// </summary>
    public float[]? VertexWeights { get; set; }

    /// <summary>Number of bone influences stored per vertex (4 unless JOINTS_1/WEIGHTS_1 were present).</summary>
    public int MaxInfluencesPerVertex { get; set; } = 4;

    /// <summary>Morph targets. Empty when none were authored.</summary>
    public List<IntermediateBlendShape> BlendShapes { get; } = [];

    /// <summary>
    /// Index into the parent scene's material list, -1 for no material. Applies to every face that
    /// does not carry its own, which is the common case: only sources that assign materials per
    /// face (glTF primitives merged into one mesh) set <see cref="IntermediateFace.Material"/>.
    /// </summary>
    public int MaterialIndex { get; set; } = -1;

    /// <summary>The material a face actually draws with, resolving the inherit sentinel.</summary>
    /// <param name="face">A face of this mesh.</param>
    /// <returns>The face's material index, or -1 if it has no material.</returns>
    public int MaterialForFace(in IntermediateFace face) =>
        face.Material == IntermediateFace.InheritMaterial ? MaterialIndex : face.Material;

    /// <summary>Checks whether the faces draw with more than one material.</summary>
    /// <returns><c>true</c> when the faces do not all resolve to the same material; otherwise <c>false</c>.</returns>
    public bool HasMixedMaterials()
    {
        if (Faces.Count == 0) return false;

        int first = MaterialForFace(Faces[0]);
        for (int i = 1; i < Faces.Count; i++)
            if (MaterialForFace(Faces[i]) != first)
                return true;
        return false;
    }

    /// <summary>Which kinds of primitive (points, lines, triangles, larger polygons) the faces include.</summary>
    public PrimitiveKind PrimitiveKinds { get; set; }
}

/// <summary>A single face: a run of N indices in its <see cref="FaceList"/> (3 for triangles, 2 for lines, 1 for points, N for polygons).</summary>
/// <remarks>
/// The material rides on the face rather than beside it so that every post-process step which
/// reorders, filters or moves faces between meshes carries the assignment along without having to
/// know about it. Only the handful of places that construct a face from scratch have to say what
/// material it belongs to.
/// </remarks>
public struct IntermediateFace
{
    /// <summary>Sentinel for "no material of my own", deferring to <see cref="IntermediateMesh.MaterialIndex"/>.
    /// Distinct from -1, which is a real value meaning the face has no material at all.</summary>
    public const int InheritMaterial = int.MinValue;

    /// <summary>Sentinel for "the source said nothing about smoothing", which leaves the decision to
    /// the smoothing angle. Distinct from 0, which is an author saying this face smooths with nothing.</summary>
    public const int NoSmoothingGroup = -1;

    /// <summary>Offset of this face's first index in the owning <see cref="FaceList"/>.</summary>
    public int Start;

    /// <summary>Number of indices in this face.</summary>
    public int Count;

    /// <summary>Material index for this face, or <see cref="InheritMaterial"/> to use the mesh's.</summary>
    public int Material;

    /// <summary>
    /// Smoothing group the source assigned, or <see cref="NoSmoothingGroup"/>. Faces sharing a
    /// non-zero group are smoothed together whatever the angle between them; faces in different
    /// groups never are.
    /// </summary>
    public int SmoothingGroup;
}

/// <summary>Kinds of primitive a mesh's faces can be, combined as flags in <see cref="IntermediateMesh.PrimitiveKinds"/>.</summary>
[Flags]
public enum PrimitiveKind
{
    /// <summary>No faces.</summary>
    None = 0,

    /// <summary>Single-index faces.</summary>
    Point = 1,

    /// <summary>Two-index faces.</summary>
    Line = 2,

    /// <summary>Three-index faces.</summary>
    Triangle = 4,

    /// <summary>Faces with more than three indices.</summary>
    Polygon = 8,
}

/// <summary>Mutable counterpart of <see cref="BlendShape"/>.</summary>
public sealed class IntermediateBlendShape
{
    /// <summary>Blend-shape name.</summary>
    public required string Name { get; init; }

    /// <summary>One or more deformed frames; weights interpolate between them.</summary>
    public List<IntermediateBlendShapeFrame> Frames { get; } = [];

    /// <summary>The weight the shape has before anything animates it, on the 0..100 scale of the frames.</summary>
    public float DefaultWeight { get; set; }
}

/// <summary>Mutable counterpart of <see cref="BlendShapeFrame"/>.</summary>
public sealed class IntermediateBlendShapeFrame
{
    /// <summary>Weight at which this frame is reached, on a 0..100 scale (100 = full activation).</summary>
    public float Weight { get; set; } = 100f;

    /// <summary>Per-vertex position delta to add to the base mesh, parallel to <see cref="IntermediateMesh.Positions"/>.</summary>
    public required Float3[] DeltaPositions { get; init; }

    /// <summary>Per-vertex normal delta, or <c>null</c> if the source did not provide one.</summary>
    public Float3[]? DeltaNormals { get; init; }

    /// <summary>Per-vertex tangent delta, or <c>null</c> if the source did not provide one.</summary>
    public Float3[]? DeltaTangents { get; init; }
}
