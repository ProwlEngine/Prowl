// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text.Json;

using Prowl.Vector;

namespace Prowl.Clay.Intermediate;

/// <summary>
/// Writable material form. Mirrors the public <see cref="Material"/> shape but with mutable
/// fields so format readers and post-process steps can fill it in piecewise.
/// </summary>
public sealed class IntermediateMaterial
{
    /// <summary>Material name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>How the material's alpha is treated.</summary>
    public MaterialAlphaMode AlphaMode { get; set; } = MaterialAlphaMode.Opaque;

    /// <summary>Cutoff used when <see cref="AlphaMode"/> is <see cref="MaterialAlphaMode.Mask"/>.</summary>
    public float AlphaCutoff { get; set; } = 0.5f;

    /// <summary>True when the material should be rendered without back-face culling.</summary>
    public bool DoubleSided { get; set; }

    /// <summary>True when the material should ignore lighting (KHR_materials_unlit).</summary>
    public bool Unlit { get; set; }

    /// <summary>Base color factor (linear). Multiplied with <see cref="BaseColorTexture"/> when present.</summary>
    public Color BaseColor { get; set; } = new Color(1f, 1f, 1f, 1f);

    /// <summary>Albedo texture slot.</summary>
    public IntermediateTextureSlot? BaseColorTexture { get; set; }

    /// <summary>Metallic factor (0 = dielectric, 1 = metal). Multiplied with the blue channel of <see cref="MetallicRoughnessTexture"/>.</summary>
    public float Metallic { get; set; } = 1f;

    /// <summary>Roughness factor (0 = smooth, 1 = fully rough). Multiplied with the green channel of <see cref="MetallicRoughnessTexture"/>.</summary>
    public float Roughness { get; set; } = 1f;

    /// <summary>Packed metallic-roughness texture (glTF convention: G=roughness, B=metallic).</summary>
    public IntermediateTextureSlot? MetallicRoughnessTexture { get; set; }

    /// <summary>Tangent-space normal map.</summary>
    public IntermediateTextureSlot? NormalTexture { get; set; }

    /// <summary>Scale applied to the tangent-space normal.</summary>
    public float NormalScale { get; set; } = 1f;

    /// <summary>Ambient-occlusion map (R channel).</summary>
    public IntermediateTextureSlot? OcclusionTexture { get; set; }

    /// <summary>Strength of the occlusion contribution.</summary>
    public float OcclusionStrength { get; set; } = 1f;

    /// <summary>Emissive color factor (linear).</summary>
    public Color EmissiveFactor { get; set; } = new Color(0f, 0f, 0f, 1f);

    /// <summary>Emissive texture.</summary>
    public IntermediateTextureSlot? EmissiveTexture { get; set; }

    /// <summary>Emissive strength multiplier (KHR_materials_emissive_strength).</summary>
    public float EmissiveStrength { get; set; } = 1f;

    /// <summary>
    /// Extension data not modelled by the typed properties (including VRMC_*), keyed by extension
    /// name, with the raw JSON as parsed.
    /// </summary>
    public Dictionary<string, JsonElement> RawExtensions { get; } = [];

    /// <summary>Clearcoat layer parameters, or <c>null</c> if KHR_materials_clearcoat was not present.</summary>
    public ClearcoatExtension? Clearcoat { get; set; }

    /// <summary>Sheen layer parameters (KHR_materials_sheen).</summary>
    public SheenExtension? Sheen { get; set; }

    /// <summary>Optical transmission parameters (KHR_materials_transmission).</summary>
    public TransmissionExtension? Transmission { get; set; }

    /// <summary>Volume parameters (KHR_materials_volume); only meaningful with transmission.</summary>
    public VolumeExtension? Volume { get; set; }

    /// <summary>Index-of-refraction override (KHR_materials_ior).</summary>
    public IorExtension? Ior { get; set; }

    /// <summary>Specular reflectance tint and intensity (KHR_materials_specular).</summary>
    public SpecularExtension? Specular { get; set; }

    /// <summary>Legacy specular-glossiness workflow (KHR_materials_pbrSpecularGlossiness).</summary>
    public SpecularGlossinessExtension? SpecularGlossiness { get; set; }

    /// <summary>Thin film interference (KHR_materials_iridescence).</summary>
    public IridescenceExtension? Iridescence { get; set; }

    /// <summary>Anisotropic specular roughness (KHR_materials_anisotropy).</summary>
    public AnisotropyExtension? Anisotropy { get; set; }

    /// <summary>Chromatic dispersion (KHR_materials_dispersion); only meaningful with transmission and volume.</summary>
    public DispersionExtension? Dispersion { get; set; }

    /// <summary>Diffuse transmission through thin surfaces (KHR_materials_diffuse_transmission).</summary>
    public DiffuseTransmissionExtension? DiffuseTransmission { get; set; }
}

/// <summary>Mutable counterpart of <see cref="MaterialTextureSlot"/>.</summary>
public sealed class IntermediateTextureSlot
{
    /// <summary>Index into <see cref="IntermediateScene.Textures"/>.</summary>
    public int TextureIndex { get; set; }

    /// <summary>UV channel (0..7) used to sample the texture.</summary>
    public int UVChannel { get; set; }

    /// <summary>UV translation applied before sampling (KHR_texture_transform offset).</summary>
    public Float2 Offset { get; set; } = Float2.Zero;

    /// <summary>UV scale applied before sampling.</summary>
    public Float2 Scale { get; set; } = Float2.One;

    /// <summary>UV rotation, in radians, applied around the origin.</summary>
    public float Rotation { get; set; }
}
