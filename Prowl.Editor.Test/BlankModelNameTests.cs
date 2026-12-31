// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using Prowl.Editor.Projects;
using Prowl.Runtime;
using Prowl.Runtime.AssetImporting;
using Prowl.Runtime.Resources;

using Xunit;

namespace Prowl.Editor.Test;

/// <summary>Models whose meshes, materials, clips and textures have blank names, as some exporters write for unnamed objects.</summary>
public class BlankModelNameTests : EditorTestHarness
{
    static BlankModelNameTests() => RuntimeImporters.AddModelExtension(new AnimationModelImport());

    /// <summary>Writes a model with two meshes, and a material, embedded texture and clip that share a name, then imports it.</summary>
    private AssetEntry ImportModel(string mesh1, string mesh2, string others, int version = 0)
    {
        // Three corners, two key times and two key positions, 4 bytes a number
        float[] values = [0, 0, 0, 1, 0, 0, 0, 1, 0, /* times */ 0, 1, /* positions */ 0, 0, 0, 0, 0, 1];
        byte[] bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);

        byte[] pixels = new byte[2 * 2 * 4];
        using Aperture.Image image = Aperture.Image.FromPixels(pixels, 2, 2, Aperture.PixelFormat.Rgba8);
        string png = Convert.ToBase64String(image.Encode(new Aperture.EncodeOptions { Format = Aperture.ImageFormat.Png }));

        string path = AssetAbsolutePath("Model.gltf");
        File.WriteAllText(path, $$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0, 1 ] } ],
          "nodes": [ { "mesh": 0 }, { "mesh": 1 } ],
          "meshes": [
            { "name": "{{mesh1}}", "primitives": [ { "attributes": { "POSITION": 0 }, "material": 0 } ] },
            { "name": "{{mesh2}}", "primitives": [ { "attributes": { "POSITION": 0 }, "material": 0 } ] }
          ],
          "materials": [ { "name": "{{others}}", "pbrMetallicRoughness": { "baseColorTexture": { "index": 0 } } } ],
          "textures": [ { "name": "{{others}}", "source": 0 } ],
          "images": [ { "uri": "data:image/png;base64,{{png}}" } ],
          "animations": [ {
            "name": "{{others}}",
            "samplers": [ { "input": 1, "output": 2 } ],
            "channels": [ { "sampler": 0, "target": { "node": 0, "path": "translation" } } ]
          } ],
          "buffers": [ { "byteLength": {{bytes.Length}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(bytes)}}" } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 8 },
            { "buffer": 0, "byteOffset": 44, "byteLength": 24 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [ 0, 0, 0 ], "max": [ 1, 1, 0 ] },
            { "bufferView": 1, "componentType": 5126, "count": 2, "type": "SCALAR", "min": [ 0 ], "max": [ 1 ] },
            { "bufferView": 2, "componentType": 5126, "count": 2, "type": "VEC3" }
          ]
        }
        """);
        // Apart enough that a second write always reads as a change
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, version, 0, DateTimeKind.Utc));
        Assets.Refresh();
        return Assets.GetEntry("Model.gltf")!;
    }

    private static string[] Names<T>(AssetEntry entry) => [.. entry.SubAssets.Where(s => s.Type == typeof(T)).Select(s => s.Name)];

    [Fact]
    public void BlankNames_GetFallbacks()
    {
        AssetEntry entry = ImportModel("", "  ", "  ");

        Assert.Equal(["Mesh_0", "Mesh_1"], Names<Mesh>(entry));
        Assert.Equal(["Material_0"], Names<Material>(entry));
        Assert.Equal(["EmbeddedTexture"], Names<Texture2D>(entry));
        Assert.Equal(["Animation"], Names<AnimationClip>(entry));
    }

    [Fact]
    public void ReferencesSurvive_WhenNamesBecomeBlank()
    {
        AssetEntry entry = ImportModel("Body", "Head", "Named");
        Guid model = entry.Guid;
        Guid[] before = [.. entry.SubAssets.Select(s => s.Guid)];

        entry = ImportModel("", "  ", "  ", version: 1);

        Assert.Equal(["Mesh_0", "Mesh_1"], Names<Mesh>(entry));
        Assert.Equal(before, entry.SubAssets.Select(s => s.Guid));
        GameObject root = GameObject.InstantiateDetached(Load<PrefabAsset>(model)!)!;
        // A missing mesh is still valid, but has no vertices
        Assert.Equal([3, 3], root.GetComponentsInChildren<MeshRenderer>().Select(r => r.Mesh!.VertexCount));
    }
}
