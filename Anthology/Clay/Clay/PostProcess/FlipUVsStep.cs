// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Clay.Importer;
using Prowl.Clay.Intermediate;
using Prowl.Vector;

namespace Prowl.Clay.PostProcess;

/// <summary>
/// Flips the V coordinate on every UV channel: <c>V := 1 - V</c>. Bitangent signs in
/// <see cref="IntermediateMesh.Tangents"/> are negated, since the bitangent follows +V. The UV transforms of
/// texture slots are adjusted to match, so each slot still samples the same part of its texture.
/// </summary>
/// <remarks>
/// Use when the source's UV origin convention doesn't match the engine's. Clay's convention is glTF's,
/// V starting at the top, and the FBX reader flips to it on import. OBJ keeps V starting at the bottom.
/// </remarks>
internal sealed class FlipUVsStep : IPostProcess
{
    public PostProcessFlags Flag => PostProcessFlags.FlipUVs;
    public string Name => "FlipUVs";

    public void Execute(IntermediateScene scene, ImportContext context)
    {
        foreach (IntermediateMesh mesh in scene.Meshes)
        {
            for (int uv = 0; uv < Mesh.MaxUVChannels; uv++)
            {
                if (mesh.UVs[uv] is not { } list) continue;
                for (int i = 0; i < list.Count; i++)
                    list[i] = new Float2(list[i].X, 1f - list[i].Y);
            }

            if (mesh.Tangents is { } tangents)
            {
                for (int i = 0; i < tangents.Count; i++)
                {
                    Float4 t = tangents[i];
                    tangents[i] = new Float4(t.X, t.Y, t.Z, -t.W);
                }
            }
        }

        foreach (IntermediateMaterial material in scene.Materials)
            FlipTextureTransforms(material);

        _ = context;
    }

    /// <summary>Adjusts the UV transform of every texture slot in a material for flipped UVs.</summary>
    private static void FlipTextureTransforms(IntermediateMaterial m)
    {
        m.BaseColorTexture = Flip(m.BaseColorTexture);
        m.MetallicRoughnessTexture = Flip(m.MetallicRoughnessTexture);
        m.NormalTexture = Flip(m.NormalTexture);
        m.OcclusionTexture = Flip(m.OcclusionTexture);
        m.EmissiveTexture = Flip(m.EmissiveTexture);

        if (m.Clearcoat is { } clearcoat)
        {
            m.Clearcoat = clearcoat with
            {
                FactorTexture = Flip(clearcoat.FactorTexture),
                RoughnessTexture = Flip(clearcoat.RoughnessTexture),
                NormalTexture = Flip(clearcoat.NormalTexture),
            };
        }
        if (m.Sheen is { } sheen)
            m.Sheen = sheen with { ColorTexture = Flip(sheen.ColorTexture), RoughnessTexture = Flip(sheen.RoughnessTexture) };
        if (m.Transmission is { } transmission)
            m.Transmission = transmission with { FactorTexture = Flip(transmission.FactorTexture) };
        if (m.Volume is { } volume)
            m.Volume = volume with { ThicknessTexture = Flip(volume.ThicknessTexture) };
        if (m.Specular is { } specular)
            m.Specular = specular with { FactorTexture = Flip(specular.FactorTexture), ColorTexture = Flip(specular.ColorTexture) };
        if (m.SpecularGlossiness is { } specGloss)
        {
            m.SpecularGlossiness = specGloss with
            {
                DiffuseTexture = Flip(specGloss.DiffuseTexture),
                SpecularGlossinessTexture = Flip(specGloss.SpecularGlossinessTexture),
            };
        }
        if (m.Iridescence is { } iridescence)
            m.Iridescence = iridescence with { FactorTexture = Flip(iridescence.FactorTexture), ThicknessTexture = Flip(iridescence.ThicknessTexture) };
        if (m.Anisotropy is { } anisotropy)
            m.Anisotropy = anisotropy with { Texture = Flip(anisotropy.Texture) };
        if (m.DiffuseTransmission is { } diffuse)
            m.DiffuseTransmission = diffuse with { FactorTexture = Flip(diffuse.FactorTexture), ColorTexture = Flip(diffuse.ColorTexture) };
    }

    /// <summary>
    /// Returns a copy of a slot that samples the same place with flipped UVs. It is a copy as a material can use a slot twice.
    /// </summary>
    private static IntermediateTextureSlot? Flip(IntermediateTextureSlot? slot) => slot is null ? null : new IntermediateTextureSlot
    {
        TextureIndex = slot.TextureIndex,
        UVChannel = slot.UVChannel,
        Offset = FlipOffset(slot.Offset, slot.Scale, slot.Rotation),
        Scale = slot.Scale,
        Rotation = -slot.Rotation,
    };

    /// <inheritdoc cref="Flip(IntermediateTextureSlot)"/>
    private static MaterialTextureSlot? Flip(MaterialTextureSlot? slot) => slot is null ? null : new MaterialTextureSlot
    {
        TextureIndex = slot.TextureIndex,
        UVChannel = slot.UVChannel,
        Offset = FlipOffset(slot.Offset, slot.Scale, slot.Rotation),
        Scale = slot.Scale,
        Rotation = -slot.Rotation,
    };

    /// <summary>Gets the offset a UV transform needs once the UVs are flipped.</summary>
    internal static Float2 FlipOffset(Float2 offset, Float2 scale, float rotation)
    {
        // A slot samples at u = offset.X + cos * scale.X * U + sin * scale.Y * V and v = offset.Y - sin * scale.X * U +
        // cos * scale.Y * V. Substituting 1 - V for V, and 1 - v for v, leaves the scale alone, negates the rotation and
        // gives this offset.
        return new Float2(
            offset.X + MathF.Sin(rotation) * scale.Y,
            1f - MathF.Cos(rotation) * scale.Y - offset.Y);
    }
}
