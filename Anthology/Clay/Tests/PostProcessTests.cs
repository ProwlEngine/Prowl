// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text;

using Prowl.Clay;
using Prowl.Clay.Importer;
using Prowl.Vector;
using Prowl.Vector.Geometry;

using Xunit;

namespace Prowl.Clay.Tests;

/// <summary>
/// Tests for individual post-process steps. Each step is exercised in isolation against a fixed
/// fixture so we can compare Raw vs flag-on output deterministically.
/// </summary>
public sealed class PostProcessTests
{
    [Fact]
    public void FlipUVs_FlipsVCoordinate_AndLeavesUAlone()
    {
        string path = TestModels.Gltf("2.0/BoxTextured/glTF-Binary/BoxTextured.glb");

        var raw = ModelImporter.Load(path, ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken);
        var flipped = ModelImporter.Load(path, ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.FlipUVs }, cancellationToken: TestContext.Current.CancellationToken);

        var rawMesh = raw.Meshes[0];
        var flipMesh = flipped.Meshes[0];
        Assert.NotNull(rawMesh.UVs[0]);
        Assert.NotNull(flipMesh.UVs[0]);

        for (int i = 0; i < rawMesh.UVs[0]!.Length; i++)
        {
            Assert.Equal(rawMesh.UVs[0]![i].X, flipMesh.UVs[0]![i].X, precision: 5);
            Assert.Equal(1f - rawMesh.UVs[0]![i].Y, flipMesh.UVs[0]![i].Y, precision: 5);
        }
    }

    /// <summary>Each part of a split mesh gets a node of its own, and nodes stay in depth-first order.</summary>
    [Fact]
    public void SortByPrimitiveType_KeepsEveryPartInTheScene()
    {
        const string Prim = "\"attributes\": { \"POSITION\": 0 }";
        byte[] json = Encoding.UTF8.GetBytes($$"""
        {
          "asset": { "version": "2.0" },
          "scene": 0,
          "scenes": [ { "nodes": [ 0, 2 ] } ],
          "nodes": [ { "name": "A", "mesh": 0, "children": [ 1 ] }, { "name": "Child" }, { "name": "B", "mesh": 0 } ],
          "meshes": [ { "primitives": [ { {{Prim}} }, { "mode": 1, {{Prim}} }, { "mode": 0, {{Prim}} } ] } ],
          "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 36 } ],
          "buffers": [ { "byteLength": 36, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String(new byte[36])}}" } ]
        }
        """);

        Model model = ModelImporter.Load(new MemoryStream(json), "gltf", ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.SortByPrimitiveType }, cancellationToken: TestContext.Current.CancellationToken);

        foreach (string name in new[] { "A", "B" })
        {
            IEnumerable<PrimitiveTopology> parts = model.Nodes
                .Where(n => n.MeshIndex >= 0 && (n.Name == name || n.Parent?.Name == name))
                .Select(n => Assert.Single(model.Meshes[n.MeshIndex].SubMeshes).Topology);
            Assert.Equal([PrimitiveTopology.Points, PrimitiveTopology.Lines, PrimitiveTopology.Triangles], parts.Order());
        }

        IEnumerable<ModelNode> DepthFirst(ModelNode node) => node.Children.SelectMany(DepthFirst).Prepend(node);
        Assert.Equal(DepthFirst(model.Root), model.Nodes);
    }

    /// <summary>Flipping the UVs must not change which part of a texture a transformed slot shows.</summary>
    [Fact]
    public void FlipUVs_KeepsTextureTransformsSamplingTheSamePlace()
    {
        const string Slot = """
        { "index": 0, "extensions": { "KHR_texture_transform": { "offset": [0.1, 0.2], "scale": [2, 0.7], "rotation": 0.5 } } }
        """;
        byte[] json = Encoding.UTF8.GetBytes($$"""
        {
          "asset": { "version": "2.0" },
          "images": [ { "uri": "data:image/png;base64,AAAA" } ],
          "textures": [ { "source": 0 } ],
          "materials": [ {
            "pbrMetallicRoughness": { "baseColorTexture": {{Slot}} },
            "extensions": { "KHR_materials_clearcoat": { "clearcoatTexture": {{Slot}} } }
          } ]
        }
        """);
        Material Load(PostProcessFlags flags) => Assert.Single(ModelImporter.Load(
            new MemoryStream(json), "gltf", ModelImporterSettings.Raw with { PostProcess = flags }).Materials);

        Material raw = Load(PostProcessFlags.None), flipped = Load(PostProcessFlags.FlipUVs);

        foreach (Float2 uv in new[] { new Float2(0f, 0f), new Float2(1f, 0f), new Float2(0.3f, 0.8f) })
        {
            AssertSamplesSamePlace(raw.BaseColorTexture!, flipped.BaseColorTexture!, uv);
            AssertSamplesSamePlace(raw.Clearcoat!.FactorTexture!, flipped.Clearcoat!.FactorTexture!, uv);
        }
    }

    /// <summary>FBX UVs start at the bottom, so flipping them on import has to give back the transform in the file.</summary>
    [Fact]
    public void FlipUVs_RestoresTheTextureTransformOfAnFbx()
    {
        byte[] fbx = Encoding.UTF8.GetBytes("""
        ; FBX 7.4.0 project file
        FBXHeaderExtension:  {
            FBXVersion: 7400
        }
        Objects:  {
            Material: 1, "Material::M", "" {
                ShadingModel: "phong"
            }
            Texture: 2, "Texture::T", "" {
                FileName: "x.png"
                Properties70:  {
                    P: "Translation", "Vector", "", "A",0.1,0.2,0
                    P: "Rotation", "Vector", "", "A",0,0,30
                    P: "Scaling", "Vector", "", "A",2,0.5,1
                }
            }
        }
        Connections:  {
            C: "OP",2,1, "DiffuseColor"
        }
        """);

        Material material = Assert.Single(ModelImporter.Load(
            new MemoryStream(fbx), "fbx", ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.FlipUVs }, cancellationToken: TestContext.Current.CancellationToken).Materials);

        MaterialTextureSlot slot = material.BaseColorTexture!;
        Assert.Equal(new Float2(2f, 0.5f), slot.Scale);
        Assert.Equal(MathF.PI / 6f, slot.Rotation, precision: 5);
        Assert.Equal(0.1f, slot.Offset.X, precision: 5);
        Assert.Equal(0.2f, slot.Offset.Y, precision: 5);
    }

    /// <summary>Asserts that a slot samples the same place before and after its UVs are flipped.</summary>
    private static void AssertSamplesSamePlace(MaterialTextureSlot raw, MaterialTextureSlot flipped, Float2 uv)
    {
        Float2 expected = Transform(raw, uv), actual = Transform(flipped, new Float2(uv.X, 1f - uv.Y));
        Assert.Equal(expected.X, actual.X, precision: 5);
        Assert.Equal(1f - expected.Y, actual.Y, precision: 5);
    }

    /// <summary>Applies a slot's UV transform as KHR_texture_transform does: scale, rotate, then offset.</summary>
    private static Float2 Transform(MaterialTextureSlot slot, Float2 uv)
    {
        float u = uv.X * slot.Scale.X, v = uv.Y * slot.Scale.Y;
        (float sin, float cos) = MathF.SinCos(slot.Rotation);
        return new Float2(slot.Offset.X + cos * u + sin * v, slot.Offset.Y - sin * u + cos * v);
    }

    [Fact]
    public void FlipWindingOrder_SwapsIndex1And2_OfEveryTriangle()
    {
        string path = TestModels.Gltf("2.0/Box/glTF-Binary/Box.glb");

        var raw = ModelImporter.Load(path, ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken);
        var flipped = ModelImporter.Load(path, ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.FlipWindingOrder }, cancellationToken: TestContext.Current.CancellationToken);

        var rawIdx = raw.Meshes[0].GetIndices32(0);
        var flipIdx = flipped.Meshes[0].GetIndices32(0);
        Assert.Equal(rawIdx.Length, flipIdx.Length);
        Assert.True(rawIdx.Length % 3 == 0);

        for (int t = 0; t < rawIdx.Length; t += 3)
        {
            Assert.Equal(rawIdx[t + 0], flipIdx[t + 0]);
            Assert.Equal(rawIdx[t + 2], flipIdx[t + 1]);
            Assert.Equal(rawIdx[t + 1], flipIdx[t + 2]);
        }
    }

    [Fact]
    public void GlobalScale_ScalesPositions_ButOneIsIdentity()
    {
        string path = TestModels.Gltf("2.0/Box/glTF-Binary/Box.glb");

        var raw = ModelImporter.Load(path, ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken);
        var scaled = ModelImporter.Load(path, ModelImporterSettings.Raw with
        {
            PostProcess = PostProcessFlags.GlobalScale,
            GlobalScale = 10f,
        }, cancellationToken: TestContext.Current.CancellationToken);

        for (int i = 0; i < raw.Meshes[0].Vertices.Length; i++)
        {
            Assert.Equal(raw.Meshes[0].Vertices[i].X * 10f, scaled.Meshes[0].Vertices[i].X, precision: 4);
            Assert.Equal(raw.Meshes[0].Vertices[i].Y * 10f, scaled.Meshes[0].Vertices[i].Y, precision: 4);
            Assert.Equal(raw.Meshes[0].Vertices[i].Z * 10f, scaled.Meshes[0].Vertices[i].Z, precision: 4);
        }

        // Scale = 1 must be a fast-path no-op regardless of the flag being on.
        var noop = ModelImporter.Load(path, ModelImporterSettings.Raw with
        {
            PostProcess = PostProcessFlags.GlobalScale,
            GlobalScale = 1f,
        }, cancellationToken: TestContext.Current.CancellationToken);
        for (int i = 0; i < raw.Meshes[0].Vertices.Length; i++)
            Assert.Equal(raw.Meshes[0].Vertices[i].X, noop.Meshes[0].Vertices[i].X, precision: 5);
    }

    [Fact]
    public void LimitBoneWeights_NormalizesWeightsToSumOne_OnEveryVertex()
    {
        // The step normalizes weights to sum to 1 across the four BoneWeight slots. Note: it
        // only re-sorts weights when actually truncating from > limit; on the early-path case
        // (oldInfluences <= limit) it normalizes in place without reordering, so we don't assert
        // slot order here.
        var model = ModelImporter.Load(TestModels.Gltf("2.0/CesiumMan/glTF-Binary/CesiumMan.glb"), cancellationToken: TestContext.Current.CancellationToken);
        var mesh = model.Meshes.First(m => m.BoneWeights is not null);

        foreach (var bw in mesh.BoneWeights!)
        {
            float sum = bw.Weight0 + bw.Weight1 + bw.Weight2 + bw.Weight3;
            Assert.InRange(sum, 0.99f, 1.01f);
        }
    }

    [Fact]
    public void RemoveDegenerates_DropsCoincidentIndexTriangles()
    {
        // Synthetic quad with two triangles, one degenerate (0,1,1). After RemoveDegenerates
        // only one triangle survives.
        string gltf = SyntheticGltf.QuadWithDegenerateTri();
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(gltf));
        var settings = ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.RemoveDegenerates };
        var model = ModelImporter.Load(ms, "gltf", settings, new BufferOnlyResolver(SyntheticGltf.QuadBufferBytes), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Single(model.Meshes);
        Assert.Equal(3, model.Meshes[0].SubMeshes[0].IndexCount);
    }

    [Fact]
    public void ValidateDataStructure_LogsWarning_OnInvalidMaterialIndex()
    {
        string gltf = SyntheticGltf.SingleTriangleWithBadMaterialIndex();
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(gltf));
        var settings = ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.ValidateDataStructure };
        var model = ModelImporter.Load(ms, "gltf", settings, new BufferOnlyResolver(SyntheticGltf.SingleTriangleBufferBytes), cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains(model.Log.Entries, e => e.Source == "ValidateDataStructure");
    }

    [Fact]
    public void ValidateDataStructure_StrictMode_ThrowsOnInvalidMaterialIndex()
    {
        string gltf = SyntheticGltf.SingleTriangleWithBadMaterialIndex();
        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(gltf));
        var settings = ModelImporterSettings.Raw with
        {
            PostProcess = PostProcessFlags.ValidateDataStructure,
            StrictValidation = true,
        };

        Assert.Throws<ImportException>(() => ModelImporter.Load(ms, "gltf", settings, new BufferOnlyResolver(SyntheticGltf.SingleTriangleBufferBytes), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ImproveCacheLocality_KeepsEveryTriangle_AndMissesTheCacheLess()
    {
        string path = TestModels.Gltf("2.0/DamagedHelmet/glTF-Binary/DamagedHelmet.glb");

        var baseline = ModelImporter.Load(path, ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken);
        var optimized = ModelImporter.Load(path, ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.ImproveCacheLocality }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(baseline.Meshes[0].VertexCount, optimized.Meshes[0].VertexCount);
        Assert.Equal(Triangles(baseline.Meshes[0]), Triangles(optimized.Meshes[0]));

        double was = VertexCacheOptimizer.MissRatio(baseline.Meshes[0].GetIndices32(0)), now = VertexCacheOptimizer.MissRatio(optimized.Meshes[0].GetIndices32(0));
        Assert.True(now < was, $"miss ratio {was:0.000} to {now:0.000}");

        // Vertices are numbered in the order the triangles first use them
        uint next = 0;
        foreach (uint index in optimized.Meshes[0].GetIndices32(0))
        {
            Assert.True(index <= next, $"vertex {index} used before {next}");
            if (index == next)
                next++;
        }
    }

    // The first submesh's triangles by position and UV of their corners, turned to start at the smallest so winding is kept
    private static List<string> Triangles(Mesh mesh)
    {
        uint[] indices = mesh.GetIndices32(0);
        string Corner(uint i) => $"{mesh.Vertices[i]} {mesh.UVs[0]?[i]}";
        var triangles = new List<string>();
        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            string[] corners = [Corner(indices[i]), Corner(indices[i + 1]), Corner(indices[i + 2])];
            int first = 0;
            for (int k = 1; k < 3; k++)
                if (string.CompareOrdinal(corners[k], corners[first]) < 0)
                    first = k;
            triangles.Add($"{corners[first]} | {corners[(first + 1) % 3]} | {corners[(first + 2) % 3]}");
        }
        triangles.Sort(StringComparer.Ordinal);
        return triangles;
    }

    [Fact]
    public void OptimizeGraph_PreservesBoneCount_AndAnimationTargetNodes()
    {
        string path = TestModels.Gltf("2.0/CesiumMan/glTF-Binary/CesiumMan.glb");

        var raw = ModelImporter.Load(path, ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken);
        var optimized = ModelImporter.Load(path, ModelImporterSettings.Raw with { PostProcess = PostProcessFlags.OptimizeGraph }, cancellationToken: TestContext.Current.CancellationToken);

        // Joints must not collapse: bone count is structural and skinning relies on it.
        Assert.Equal(raw.Skins[0].BoneNodeIndices.Length, optimized.Skins[0].BoneNodeIndices.Length);

        // Every animation binding must still target a valid (uncollapsed) node.
        foreach (var clip in optimized.AnimationClips)
            foreach (var b in clip.Bindings)
                Assert.InRange(b.NodeIndex, 0, optimized.Nodes.Count - 1);
    }
}

/// <summary>
/// Minimal synthetic glTF documents used by the post-process tests so the step's effect can be
/// inspected without sample-model noise.
/// </summary>
internal static class SyntheticGltf
{
    public static readonly byte[] QuadBufferBytes = BuildQuadBuffer();
    public static readonly byte[] SingleTriangleBufferBytes = BuildSingleTriangleBuffer();

    private static byte[] BuildQuadBuffer()
    {
        // 4 positions (3 floats each) followed by 6 ushort indices = 48 + 12 = 60 bytes.
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms);
        foreach (var c in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0 }) bw.Write(c);
        foreach (var i in new ushort[] { 0, 1, 2, 0, 1, 1 }) bw.Write(i); // second tri is degenerate
        return ms.ToArray();
    }

    public static string QuadWithDegenerateTri()
    {
        string b64 = Convert.ToBase64String(QuadBufferBytes);
        return $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "data:application/octet-stream;base64,{{b64}}", "byteLength": 60 }],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0,  "byteLength": 48, "target": 34962 },
            { "buffer": 0, "byteOffset": 48, "byteLength": 12, "target": 34963 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3" },
            { "bufferView": 1, "componentType": 5123, "count": 6, "type": "SCALAR" }
          ],
          "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "indices": 1, "mode": 4 }] }],
          "nodes": [{ "mesh": 0 }],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;
    }

    private static byte[] BuildSingleTriangleBuffer()
    {
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms);
        foreach (var c in new float[] { 0, 0, 0, 1, 0, 0, 0, 1, 0 }) bw.Write(c);
        return ms.ToArray();
    }

    public static string SingleTriangleWithBadMaterialIndex()
    {
        string b64 = Convert.ToBase64String(SingleTriangleBufferBytes);
        return $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [{ "uri": "data:application/octet-stream;base64,{{b64}}", "byteLength": 36 }],
          "bufferViews": [{ "buffer": 0, "byteOffset": 0, "byteLength": 36, "target": 34962 }],
          "accessors": [{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3" }],
          "meshes": [{ "primitives": [{ "attributes": { "POSITION": 0 }, "material": 7 }] }],
          "nodes": [{ "mesh": 0 }],
          "scenes": [{ "nodes": [0] }],
          "scene": 0
        }
        """;
    }
}

/// <summary>Returns the same synthetic byte buffer for any path lookup.</summary>
internal sealed class BufferOnlyResolver : IFileResolver
{
    private readonly byte[] _data;
    public BufferOnlyResolver(byte[] data) => _data = data;
    public string? Resolve(string modelPath, string relativePath) => relativePath;
    public Stream OpenRead(string absolutePath) => new MemoryStream(_data);
    public byte[] ReadAllBytes(string absolutePath) => _data;
    public bool Exists(string absolutePath) => true;
}
