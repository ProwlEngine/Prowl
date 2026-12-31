// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Vector;

namespace Prowl.Clay;

/// <summary>
/// A model to write out, in the same space and conventions as an imported <see cref="Model"/>: left handed, Y up,
/// triangles wound as the importer gives them. Writers convert to the file's own conventions, so a written model reads
/// back as it was given.
/// </summary>
public sealed class ExportModel
{
    public string Name { get; set; } = "Model";
    public List<ExportNode> Nodes { get; } = [];
    public List<ExportMesh> Meshes { get; } = [];
    public List<ExportMaterial> Materials { get; } = [];
    public List<ExportTexture> Textures { get; } = [];
    public List<ExportSkin> Skins { get; } = [];
}

/// <summary>A node: a transform under its parent, and the mesh and skin it draws, if any.</summary>
public sealed class ExportNode
{
    public string Name { get; set; } = string.Empty;

    /// <summary>Index of the parent in <see cref="ExportModel.Nodes"/>, -1 for a node at the top.</summary>
    public int Parent { get; set; } = -1;

    public Float3 Position { get; set; }
    public Quaternion Rotation { get; set; } = Quaternion.Identity;
    public Float3 Scale { get; set; } = Float3.One;
    public int Mesh { get; set; } = -1;
    public int Skin { get; set; } = -1;
}

/// <summary>
/// One mesh's vertices, shared by its primitives, each a triangle list drawn with one material. Optional streams are
/// null when absent, otherwise as long as <see cref="Positions"/>.
/// </summary>
public sealed class ExportMesh
{
    public string Name { get; set; } = string.Empty;
    public Float3[] Positions { get; set; } = [];
    public Float3[]? Normals { get; set; }
    public Float4[]? Tangents { get; set; }
    public Float2[]? UV0 { get; set; }
    public Float2[]? UV1 { get; set; }
    public Float4[]? Colors { get; set; }

    /// <summary>Four bone indices a vertex, into the skin's joints.</summary>
    public Int4[]? Joints { get; set; }

    /// <summary>The four weights of <see cref="Joints"/>, adding up to one.</summary>
    public Float4[]? Weights { get; set; }

    public List<ExportPrimitive> Primitives { get; } = [];
    public List<ExportMorphTarget> MorphTargets { get; } = [];
}

/// <summary>A triangle list of a mesh and the index of its material, -1 for none.</summary>
public sealed class ExportPrimitive
{
    public uint[] Indices { get; set; } = [];
    public int Material { get; set; } = -1;
}

/// <summary>A blend shape: how far each vertex moves at full weight, and its weight before any animation, from 0 to 1.</summary>
public sealed class ExportMorphTarget
{
    public string Name { get; set; } = string.Empty;
    public Float3[] DeltaPositions { get; set; } = [];
    public Float3[]? DeltaNormals { get; set; }
    public Float3[]? DeltaTangents { get; set; }
    public float Weight { get; set; }
}

/// <summary>A metallic roughness material. Texture fields index <see cref="ExportModel.Textures"/>, -1 for none.</summary>
public sealed class ExportMaterial
{
    /// <summary>The material's name. Empty leaves it unnamed.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The linear base color, with opacity in W.</summary>
    public Float4 BaseColor { get; set; } = new(1f, 1f, 1f, 1f);

    /// <summary>How metallic the surface is, from 0 for a dielectric to 1 for a metal.</summary>
    public float Metallic { get; set; }

    /// <summary>How rough the surface is, from 0 for smooth to 1 for fully rough.</summary>
    public float Roughness { get; set; } = 1f;

    /// <summary>The linear color of the light the surface gives off, black for none.</summary>
    public Float3 Emission { get; set; }

    /// <summary>Multiplies <see cref="Emission"/>, and can go above 1.</summary>
    public float EmissionStrength { get; set; } = 1f;

    /// <summary>Multiplies <see cref="BaseColor"/>, with opacity in the alpha channel.</summary>
    public int BaseColorTexture { get; set; } = -1;

    /// <summary>
    /// Multiplies <see cref="Metallic"/> by the blue channel and <see cref="Roughness"/> by the green, as the file format
    /// keeps them.
    /// </summary>
    public int MetallicRoughnessTexture { get; set; } = -1;

    /// <summary>The tangent space normal map.</summary>
    public int NormalTexture { get; set; } = -1;

    /// <summary>How strongly <see cref="NormalTexture"/> tilts the normals, 1 for as they are in the map.</summary>
    public float NormalScale { get; set; } = 1f;

    /// <summary>Multiplies <see cref="Emission"/>, so it has no effect while that is black.</summary>
    public int EmissionTexture { get; set; } = -1;

    /// <summary>The index of refraction of the parts that aren't metal.</summary>
    public float Ior { get; set; } = 1.5f;

    /// <summary>How strong the specular reflection of the parts that aren't metal is, from 0 to 1.</summary>
    public float SpecularWeight { get; set; } = 1f;

    /// <summary>The linear tint of the specular reflection of the parts that aren't metal.</summary>
    public Float3 SpecularColor { get; set; } = Float3.One;

    /// <summary>Multiplies <see cref="SpecularWeight"/> by the alpha channel, as the file format keeps it.</summary>
    public int SpecularWeightTexture { get; set; } = -1;

    /// <summary>Multiplies <see cref="SpecularColor"/>.</summary>
    public int SpecularColorTexture { get; set; } = -1;

    /// <summary>Added to the UVs of every texture after <see cref="TextureScale"/>, with V starting at the top of the image.</summary>
    public Float2 TextureOffset { get; set; }

    /// <summary>Multiplies the UVs of every texture, so 2 repeats them twice.</summary>
    public Float2 TextureScale { get; set; } = Float2.One;

    /// <summary>How the opacity is used.</summary>
    public MaterialAlphaMode AlphaMode { get; set; } = MaterialAlphaMode.Opaque;

    /// <summary>The opacity below which nothing is drawn, for <see cref="MaterialAlphaMode.Mask"/> only.</summary>
    public float AlphaCutoff { get; set; } = 0.5f;

    /// <summary>Whether the back faces are drawn too.</summary>
    public bool DoubleSided { get; set; }
}

/// <summary>An image written into the file as it is, a PNG.</summary>
public sealed class ExportTexture
{
    public string Name { get; set; } = string.Empty;
    public byte[] Png { get; set; } = [];
}

/// <summary>A skin: the nodes that are its joints, and for each the matrix from the mesh's space into the joint's at rest.</summary>
public sealed class ExportSkin
{
    public string Name { get; set; } = string.Empty;
    public List<int> Joints { get; } = [];
    public List<Float4x4> InverseBindMatrices { get; } = [];
}
