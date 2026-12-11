// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Mutable counterpart of <see cref="ModelNode"/>. Owns its own children list; parent references
/// are upward-only pointers maintained by the format readers and post-process steps.
/// </summary>
public sealed class IntermediateNode
{
    /// <summary>Node name. Empty when the source did not name the node.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Parent node, or <c>null</c> for the scene root. Kept in step with the parent's <see cref="Children"/>.</summary>
    public IntermediateNode? Parent { get; set; }

    /// <summary>Child nodes in source-file order.</summary>
    public List<IntermediateNode> Children { get; } = [];

    /// <summary>Local position relative to <see cref="Parent"/>.</summary>
    public Float3 LocalPosition { get; set; }

    /// <summary>Local rotation relative to <see cref="Parent"/>.</summary>
    public Quaternion LocalRotation { get; set; } = Quaternion.Identity;

    /// <summary>Local scale relative to <see cref="Parent"/>.</summary>
    public Float3 LocalScale { get; set; } = Float3.One;

    /// <summary>Index into <see cref="IntermediateScene.Meshes"/> for the mesh on this node, or -1 for none.</summary>
    public int MeshIndex { get; set; } = -1;

    /// <summary>Index into <see cref="IntermediateScene.Skins"/> for the skin that deforms this node's mesh, or -1 for none.</summary>
    public int SkinIndex { get; set; } = -1;

    /// <summary>Index into <see cref="IntermediateScene.Cameras"/> for the camera on this node, or -1 for none.</summary>
    public int CameraIndex { get; set; } = -1;

    /// <summary>Index into <see cref="IntermediateScene.Lights"/> for the light on this node, or -1 for none.</summary>
    public int LightIndex { get; set; } = -1;

    /// <summary>
    /// Format-specific scalar metadata (FBX user properties, glTF <c>extras</c> object, etc.).
    /// Empty when the source did not attach any.
    /// </summary>
    public Dictionary<string, object?> Metadata { get; } = [];

    /// <summary>Cached index assigned during bake-out; -1 before then.</summary>
    public int BakeIndex { get; set; } = -1;
}
