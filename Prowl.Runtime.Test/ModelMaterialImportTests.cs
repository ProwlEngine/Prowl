// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;
using Prowl.Vector;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>
/// The materials a model import produces.
/// </summary>
public class ModelMaterialImportTests
{
    /// <summary>A transformed map shows the same part of its texture in the engine as KHR_texture_transform says it should.</summary>
    [Fact]
    public void TextureTransform_KeepsItsScaleRotationAndOffset()
    {
        const float Rotation = 0.5f;
        Float2 offset = new(0.1f, 0.2f), scale = new(2f, 0.7f), uv = new(0.3f, 0.8f);
        byte[] json = Encoding.UTF8.GetBytes("""
        {
          "asset": { "version": "2.0" },
          "images": [ { "uri": "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==" } ],
          "textures": [ { "source": 0 } ],
          "materials": [ { "pbrMetallicRoughness": { "baseColorTexture": { "index": 0, "extensions": {
            "KHR_texture_transform": { "offset": [0.1, 0.2], "scale": [2, 0.7], "rotation": 0.5 } } } } } ]
        }
        """);

        using var stream = new MemoryStream(json);
        Material material = Assert.Single(ClayBackedImporter.Import(stream, "model.gltf", new ModelImporterSettings()).Materials);

        // As in the extension, with V starting at the top
        (float sin, float cos) = MathF.SinCos(Rotation);
        float expectedU = offset.X + cos * scale.X * uv.X + sin * scale.Y * uv.Y;
        float expectedV = offset.Y - sin * scale.X * uv.X + cos * scale.Y * uv.Y;

        // As in Graphite_StandardUV, with V starting at the bottom
        Float4 st = material.GetTextureScaleOffset("base_color_map");
        (sin, cos) = MathF.SinCos(material.GetTextureRotation("base_color_map"));
        float u = uv.X * st.X, v = (1f - uv.Y) * st.Y;
        Assert.Equal(expectedU, st.Z + cos * u - sin * v, 5);
        Assert.Equal(1f - expectedV, st.W + sin * u + cos * v, 5);
    }

    // One material with the given body, and two textures for it to use
    private static Material ImportMaterial(string body, IModelTextureResolver? resolver = null)
    {
        const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";
        string json = $$"""
        {
          "asset": { "version": "2.0" },
          "images": [ { "name": "A", "uri": "data:image/png;base64,{{Pixel}}" }, { "name": "B", "uri": "data:image/png;base64,{{Pixel}}" } ],
          "textures": [ { "source": 0 }, { "source": 1 } ],
          "materials": [ {{body}} ]
        }
        """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return Assert.Single(ClayBackedImporter.Import(stream, "model.gltf", new ModelImporterSettings { TextureResolver = resolver }).Materials);
    }

    private sealed class RecordingResolver : IModelTextureResolver
    {
        public List<bool> Srgb { get; } = [];

        public Texture2D? ResolveExternal(string sourcePath, bool srgb) => null;

        public Texture2D? ResolveEmbedded(string? name, byte[] encodedBytes, string? mimeType, bool srgb)
        {
            Srgb.Add(srgb);
            return DefaultModelTextureResolver.Instance.ResolveEmbedded(name, encodedBytes, mimeType, srgb);
        }
    }

    [Fact]
    public void Specular_SetsTheLitInputs()
    {
        var resolver = new RecordingResolver();
        Material material = ImportMaterial("""
        { "pbrMetallicRoughness": { "metallicFactor": 0 }, "extensions": {
          "KHR_materials_ior": { "ior": 1.8 },
          "KHR_materials_specular": { "specularFactor": 0.3, "specularColorFactor": [0.2, 0.4, 0.6],
            "specularTexture": { "index": 0 }, "specularColorTexture": { "index": 1, "texCoord": 1 } } } }
        """, resolver);

        Assert.Equal(1.8f, material.GetFloat("specular_ior"));
        Assert.Equal(0.3f, material.GetFloat("specular_weight"));
        Assert.Equal(new Color(0.2f, 0.4f, 0.6f, 1f), material.GetColor("specular_color"));
        Assert.True(material.GetTexture("specular_weight_map").IsValid());
        Assert.Equal(3, material.GetTextureChannel("specular_weight_map"));
        Assert.True(material.GetTexture("specular_color_map").IsValid());
        Assert.Equal(1, material.GetTextureUVSet("specular_color_map"));
        Assert.Equal([false, true], resolver.Srgb);
    }

    /// <summary>Values past the shader's range keep the reflectance the file asks for, as far as the range allows.</summary>
    [Theory]
    [InlineData("0", "[0.04, 0.02, 0]", 1.5f, 0.5f)]
    [InlineData("1.5", "[2.25, 1.125, 0]", 1.857143f, 0.5f)]
    [InlineData("1000", "[1, 0.5, 0]", 3f, 0.5f)]
    [InlineData("0", "[2, 0.5, 0]", 3f, 0.5f)]
    [InlineData("0", "[0, 0, 0]", 1f, 1f)]
    [InlineData("1e39", "[1, 0.5, 0]", 3f, 0.5f)]
    [InlineData("-1", "[0, 0, 0]", 1.5f, 0f)]
    public void Specular_OutOfRangeValuesMoveIntoTheIor(string ior, string color, float expectedIor, float expectedGreen)
    {
        Material material = ImportMaterial($$"""
        { "pbrMetallicRoughness": { "metallicFactor": 0 }, "extensions": {
          "KHR_materials_ior": { "ior": {{ior}} }, "KHR_materials_specular": { "specularColorFactor": {{color}} } } }
        """);

        Assert.Equal(expectedIor, material.GetFloat("specular_ior"), 0.001f);
        Assert.Equal(expectedGreen, material.GetColor("specular_color").G, 0.001f);
    }

    /// <summary>The weight makes up for the reflectance lost to the highest IOR, up to a weight of 1.</summary>
    [Theory]
    [InlineData("1", 0.04f, 3f, 0.1594f)]
    [InlineData("1", 0.5f, 3f, 1f)]
    [InlineData("2", 0.04f, 3f, 0.16f)]
    [InlineData("0.04", 0.5f, 1.499f, 0.5f)]
    public void Specular_WeightMakesUpForTheHighestIor(string grey, float factor, float expectedIor, float expectedWeight)
    {
        Material material = ImportMaterial(string.Create(CultureInfo.InvariantCulture, $$"""
        { "pbrMetallicRoughness": { "metallicFactor": 0 }, "extensions": { "KHR_materials_ior": { "ior": 1000 },
          "KHR_materials_specular": { "specularFactor": {{factor}}, "specularColorFactor": [{{grey}}, {{grey}}, {{grey}}] } } }
        """));

        Assert.Equal(expectedIor, material.GetFloat("specular_ior"), 0.001f);
        Assert.Equal(expectedWeight, material.GetFloat("specular_weight"), 0.001f);
    }

    /// <summary>A material whose metalness texture can't be loaded draws as a pure metal, so it's treated as one.</summary>
    [Fact]
    public void Specular_LeavesMetalsWithAMissingTextureAlone()
    {
        Material material = ImportMaterial("""
        { "pbrMetallicRoughness": { "metallicRoughnessTexture": { "index": 0 } }, "extensions": { "KHR_materials_specular": { "specularFactor": 0 } } }
        """, new MissingResolver());

        Assert.Equal(1.5f, material.GetFloat("specular_ior"));
        Assert.Equal(1f, material.GetFloat("specular_weight"));
    }

    /// <summary>
    /// Lit's weight darkens metals, which glTF's doesn't, so a surface with metal parts takes its weight through the IOR.
    /// </summary>
    [Theory]
    [InlineData(1f, true, 0f, 1f, 1f)]
    [InlineData(1f, true, 0.25f, 1.222222f, 1f)]
    [InlineData(0.5f, false, 0f, 1f, 1f)]
    [InlineData(0f, true, 0.25f, 1.5f, 0.25f)]
    public void Specular_WeightLeavesTheMetalPartsAlone(float metallic, bool hasMap, float factor, float expectedIor, float expectedWeight)
    {
        string map = hasMap ? """, "metallicRoughnessTexture": { "index": 0 }""" : "";
        Material material = ImportMaterial(string.Create(CultureInfo.InvariantCulture, $$"""
        { "pbrMetallicRoughness": { "metallicFactor": {{metallic}}{{map}} },
          "extensions": { "KHR_materials_specular": { "specularFactor": {{factor}} } } }
        """));

        Assert.Equal(expectedIor, material.GetFloat("specular_ior"), 0.001f);
        Assert.Equal(expectedWeight, material.GetFloat("specular_weight"));
    }

    private sealed class MissingResolver : IModelTextureResolver
    {
        public Texture2D? ResolveExternal(string sourcePath, bool srgb) => null;
        public Texture2D? ResolveEmbedded(string? name, byte[] encodedBytes, string? mimeType, bool srgb) => null;
    }

    [Fact]
    public void Specular_LeavesMetalsAlone()
    {
        Material material = ImportMaterial("""
        { "extensions": { "KHR_materials_ior": { "ior": 1.8 }, "KHR_materials_specular": { "specularFactor": 0 } } }
        """);

        Assert.Equal(1.5f, material.GetFloat("specular_ior"));
        Assert.Equal(1f, material.GetFloat("specular_weight"));
    }
}
