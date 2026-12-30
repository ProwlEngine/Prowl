// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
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
}
