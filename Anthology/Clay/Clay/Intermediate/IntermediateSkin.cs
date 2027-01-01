// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Mutable counterpart of <see cref="Skin"/>. Bone references live as node pointers until the
/// scene is baked, at which point they become node indices.
/// </summary>
public sealed class IntermediateSkin
{
    /// <summary>Optional name of the skin.</summary>
    public string? Name { get; set; }

    /// <summary>
    /// The skeleton root: the one the source declared, or else the closest common ancestor of the
    /// bones, filled in by the populate-skeletons step. <c>null</c> until one is known.
    /// </summary>
    public IntermediateNode? RootNode { get; set; }

    /// <summary>The joint nodes, in the order the mesh's <see cref="IntermediateMesh.VertexJoints"/> index them.</summary>
    public List<IntermediateNode> BoneNodes { get; } = [];

    /// <summary>
    /// Inverse bind-pose matrices, parallel to <see cref="BoneNodes"/>. Each transforms a vertex
    /// from mesh-local space into the joint's local space at bind time.
    /// </summary>
    public List<Float4x4> InverseBindPoses { get; } = [];
}
