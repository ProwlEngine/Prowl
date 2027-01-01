// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.IO;
using System.Linq;
using System.Text;

using Prowl.Runtime.AssetImporting;

using Xunit;

namespace Prowl.Runtime.Test;

/// <summary>The names a model import gives to what the file leaves blank.</summary>
public class ModelNameImportTests
{
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void BlankMeshUsedByTwoSkins_NamesBothCopies(string name)
    {
        float[] corners = [0, 0, 0, 1, 0, 0, 0, 1, 0];
        byte[] bytes = new byte[corners.Length * sizeof(float)];
        Buffer.BlockCopy(corners, 0, bytes, 0, bytes.Length);
        string gltf = $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0, 1, 2, 3 ] } ],
          "nodes": [ { "mesh": 0, "skin": 0 }, { "mesh": 0, "skin": 1 }, { "name": "A" }, { "name": "B" } ],
          "skins": [ { "joints": [ 2 ] }, { "joints": [ 3 ] } ],
          "meshes": [ { "name": "{{name}}", "primitives": [ { "attributes": { "POSITION": 0 } } ] } ],
          "buffers": [ { "byteLength": {{bytes.Length}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(bytes)}}" } ],
          "bufferViews": [ { "buffer": 0, "byteOffset": 0, "byteLength": 36 } ],
          "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [ 0, 0, 0 ], "max": [ 1, 1, 0 ] } ]
        }
        """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(gltf));
        ModelImportResult result = ClayBackedImporter.Import(stream, "model.gltf", new ModelImporterSettings());

        Assert.Equal(["Mesh_0", "Mesh_0_Skin1"], result.Meshes.Select(m => m.Name));
    }
}
