// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text.Json;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Mutable, writable intermediate form of a scene used between the format reader and the
/// post-process pipeline. Flat lists of nodes, meshes, materials, textures, skins, and
/// animations let post-process steps mutate the scene in place before bake.
/// </summary>
public sealed class IntermediateScene
{
    /// <summary>Root node of the hierarchy.</summary>
    public IntermediateNode Root { get; set; } = new();

    /// <summary>
    /// Every node in the hierarchy, in depth-first pre-order so a parent precedes its children.
    /// Whatever changes the hierarchy must rebuild it; the baked nodes are numbered in this order.
    /// </summary>
    public List<IntermediateNode> Nodes { get; } = [];

    /// <summary>All meshes, referenced by <see cref="IntermediateNode.MeshIndex"/>.</summary>
    public List<IntermediateMesh> Meshes { get; } = [];

    /// <summary>All materials, referenced by <see cref="IntermediateMesh.MaterialIndex"/> and <see cref="IntermediateFace.Material"/>.</summary>
    public List<IntermediateMaterial> Materials { get; } = [];

    /// <summary>All textures, referenced by <see cref="IntermediateTextureSlot.TextureIndex"/>.</summary>
    public List<IntermediateTexture> Textures { get; } = [];

    /// <summary>All cameras, referenced by <see cref="IntermediateNode.CameraIndex"/>.</summary>
    public List<IntermediateCamera> Cameras { get; } = [];

    /// <summary>All punctual lights, referenced by <see cref="IntermediateNode.LightIndex"/>.</summary>
    public List<IntermediateLight> Lights { get; } = [];

    /// <summary>All skins, referenced by <see cref="IntermediateNode.SkinIndex"/>.</summary>
    public List<IntermediateSkin> Skins { get; } = [];

    /// <summary>All animation clips.</summary>
    public List<IntermediateAnimation> Animations { get; } = [];

    /// <summary>The axis convention the source was authored in, which the coordinate-conversion step converts from.</summary>
    public CoordinateSystem SourceCoordinateSystem { get; set; } = CoordinateSystem.RightHandedYUp;

    /// <summary>Length of one source unit in meters (0.01 for a centimeter file), applied by the global scale step.</summary>
    public float SourceUnitToMeters { get; set; } = 1f;

    /// <summary>File-level extension data, keyed by extension name, with the raw JSON as parsed.</summary>
    public Dictionary<string, JsonElement> RawExtensions { get; } = [];

    /// <summary>Other free-form file-level metadata (FBX user properties at scene level, glTF <c>asset.extras</c>, ...).</summary>
    public Dictionary<string, object?> Extras { get; } = [];

    /// <summary>Format version string when available, e.g. <c>"2.0"</c> for glTF, <c>"7400"</c> for FBX.</summary>
    public string? FormatVersion { get; set; }

    /// <summary>Tool that produced the file (glTF <c>asset.generator</c>, FBX <c>FBXHeaderExtension.Creator</c>, etc.).</summary>
    public string? Generator { get; set; }

    /// <summary>Copyright string declared by the source, if any.</summary>
    public string? Copyright { get; set; }
}

/// <summary>Coordinate convention of an intermediate scene.</summary>
public enum CoordinateSystem
{
    /// <summary>Right-handed, Y-up, models facing +Z (glTF native).</summary>
    RightHandedYUp,
    /// <summary>Right-handed, Z-up, -Y forward (Blender, some FBX).</summary>
    RightHandedZUp,
    /// <summary>Left-handed, Y-up, +Z forward (DirectX convention).</summary>
    LeftHandedYUp,
    /// <summary>Left-handed, Z-up, +Y forward.</summary>
    LeftHandedZUp,
}
