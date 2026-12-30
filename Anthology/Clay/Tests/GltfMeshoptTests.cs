// This file is part of the Prowl Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System.Text;

using Prowl.Clay.Formats.Gltf;
using Prowl.Clay.Importer;
using Prowl.Vector;

using Xunit;

namespace Prowl.Clay.Tests;

/// <summary>
/// Tests for EXT_meshopt_compression.
/// </summary>
public sealed class GltfMeshoptTests
{
    /// <summary>
    /// Mode, filter, stride, compressed data and decompressed data, from meshoptimizer's meshopt_decoder.test.js.
    /// </summary>
    public static TheoryData<string, string, int, string, string> Streams => new()
    {
        {
            "ATTRIBUTES", "NONE", 12,
            "a0013f0000005857580126000000010c00000058010800000000000000013f0000001718170126000000010c0000001701080000000000" +
            "000000000000000000000000000000000000000000000000000000000000",
            "0000000000000000000000002c01000000000000f401000000002c01000000000000f4012c012c0100000000f401f401"
        },
        {
            "ATTRIBUTES", "NONE", 4,
            "a000012aaaaaaa020444444444444444030010101010101010101010101010101000000000000000000000000000000000000000000000" +
            "00000000000000000000",
            "000000000001020800020410000306180004082000050a2800060c3000070e380008104000091248000a1450000b1658000c1860000d1a" +
            "68000e1c70000f1e78"
        },
        {
            "ATTRIBUTES", "NONE", 4,
            "a0020888888888888888020aaaaaaaaaaaaaaa020ccccccccccccccc020eeeeeeeeeeeeeee000000000000000000000000000000000000" +
            "0000000000000000000000000000",
            "0000000004050607080a0c0e0c0f12151014181c14191e23181e242a1c232a3120283038242d363f28323c462c37424d303c485434414e" +
            "5b384654623c4b5a69"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f010fe1f3d000a007687566778a9866589689801690000",
            "00000000010000000200000002000000010000000300000000000000010000000200000002000000010000000500000002000000010000" +
            "0004000000"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f010fefff00cff020202007687566778a9866589689801690000",
            "000000000100000002000000020000000100000003000000040000000600000005000000070000000800000009000000"
        },
        {
            "TRIANGLES", "NONE", 4,
            "e1f0203040007687566778a9866589689801690000",
            "000000000100000002000000010000000000000003000000020000000100000004000000000000000200000005000000"
        },
        {
            "INDICES", "NONE", 4,
            "d10004cd010407981f00000000",
            "0000000001000000330000000200000031000000e8030000"
        },
        {
            "ATTRIBUTES", "OCTAHEDRAL", 4,
            "a001070000001e013f0000008b8cfd0001260000000000000000000000000000000000000000000000000000000000000000017f00",
            "00017f00009f5201ff017f000182f101"
        },
        {
            "ATTRIBUTES", "OCTAHEDRAL", 8,
            "a0010f0000003d5a010f0000000e0d013f0000009a9926013f0000000e0d0a000001260000000000000000000000000000000000000000" +
            "000000000000000000000100ff070000",
            "00001000ff7f000000006d7f100c0100fc7f1000d701000033017d6fdd3e0100"
        },
        {
            "ATTRIBUTES", "QUATERNION", 8,
            "a0010f0000003d5a010f0000000e0d013f0000009a9926013f0000000e0d0a0000012a0000000000000000000000000000000000000000" +
            "0000000000000000000001000000fc07",
            "ff7f00000b0000000000b5610000ae520b000000d05b2e599e007b3900005d72"
        },
        {
            "ATTRIBUTES", "EXPONENTIAL", 16,
            "a0000000000000000000000000000000000000000000000000000000000000000000000000030000fff7ffff02ffff7ffe",
            "000000000000c03f000010c2feffff49"
        },
    };

    /// <summary>Every mode and filter gives the same bytes as meshoptimizer.</summary>
    [Theory]
    [MemberData(nameof(Streams))]
    public void Decode_MatchesMeshoptimizer(string mode, string filter, int stride, string source, string expected)
    {
        byte[] decoded = MeshoptDecoder.Decode(Convert.FromHexString(source), expected.Length / 2 / stride, stride, mode, filter);
        Assert.Equal(expected, Convert.ToHexString(decoded), ignoreCase: true);
    }

    /// <summary>Data that is cut short or has extra bytes is an import error, not a crash.</summary>
    [Theory]
    [MemberData(nameof(Streams))]
    public void Decode_RejectsDataOfTheWrongLength(string mode, string filter, int stride, string source, string expected)
    {
        byte[] data = Convert.FromHexString(source);
        int count = expected.Length / 2 / stride;

        for (int length = 0; length < data.Length; length++)
            Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(data.AsSpan(0, length), count, stride, mode, filter));
        Assert.Throws<ImportException>(() => MeshoptDecoder.Decode([.. data, .. new byte[64]], count, stride, mode, filter));
    }

    /// <summary>Combinations of mode, filter and stride that the extension forbids are rejected.</summary>
    [Theory]
    [InlineData("ATTRIBUTES", "NONE", 6, "byteStride")]
    [InlineData("ATTRIBUTES", "NONE", 260, "byteStride")]
    [InlineData("ATTRIBUTES", "OCTAHEDRAL", 12, "byteStride")]
    [InlineData("ATTRIBUTES", "QUATERNION", 4, "byteStride")]
    [InlineData("ATTRIBUTES", "COLOR", 4, "filter")]
    [InlineData("TRIANGLES", "NONE", 1, "byteStride")]
    [InlineData("INDICES", "OCTAHEDRAL", 4, "filter")]
    [InlineData("POINTS", "NONE", 4, "mode")]
    public void Decode_RejectsInvalidParameters(string mode, string filter, int stride, string problem)
    {
        var ex = Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(new byte[512], 3, stride, mode, filter));
        Assert.Contains(problem, ex.Message, StringComparison.Ordinal); // Rather than the data, which is also invalid
    }

    /// <summary>An index of more than 32 bits is rejected, instead of losing its highest bits.</summary>
    [Fact]
    public void Decode_RejectsIndexThatDoesNotFit()
    {
        byte[] valid = Convert.FromHexString("d100040400000000"), tooLarge = Convert.FromHexString("d18080808010040400000000");

        Assert.Equal(new byte[] { 0, 0, 1, 0, 2, 0 }, MeshoptDecoder.Decode(valid, 3, 2, "INDICES", "NONE"));
        Assert.Throws<ImportException>(() => MeshoptDecoder.Decode(tooLarge, 3, 2, "INDICES", "NONE"));
    }

    /// <summary>Differences carry on from one block of elements to the next.</summary>
    [Fact]
    public void Decode_HandlesSeveralBlocks()
    {
        // 300 elements are a block of 256 and one of 44, whose first group each adds 1 to every element.
        const int Count = 300;
        List<byte> source = [0xa0];
        for (int block = 0; block < 2; block++)
        {
            int headerSize = block == 0 ? 4 : 1;
            for (int k = 0; k < 4; k++)
            {
                source.AddRange([1, .. new byte[headerSize - 1]]);
                source.AddRange([0xaa, 0xaa, 0xaa, 0xaa]);
            }
        }
        source.AddRange(new byte[28]);
        source.AddRange([0, 10, 20, 30]);

        byte[] decoded = MeshoptDecoder.Decode([.. source], Count, 4, "ATTRIBUTES", "NONE");

        Assert.Equal(new byte[] { 1, 11, 21, 31 }, decoded[..4]);
        Assert.Equal(new byte[] { 16, 26, 36, 46 }, decoded[(255 * 4)..(256 * 4)]);
        Assert.Equal(new byte[] { 17, 27, 37, 47 }, decoded[(256 * 4)..(257 * 4)]);
        Assert.Equal(new byte[] { 32, 42, 52, 62 }, decoded[^4..]);
    }

    /// <summary>Loads a quad with interleaved positions and UVs from the first stream above, and a compressed triangle list.</summary>
    private static Model LoadQuad(string viewStride = "12", int count = 4, int meshes = 1)
    {
        byte[] vertices = Convert.FromHexString(Streams.First().Data.Item4);
        byte[] indices = [0xe1, 0xf0, 0x10, 0x00, 0x76, 0x87, 0x56, 0x67, 0x78, 0xa9, 0x86, 0x65, 0x89, 0x68, 0x98, 0x01, 0x69, 0x00, 0x00];
        byte[] json = Encoding.UTF8.GetBytes($$"""
        {
          "asset": { "version": "2.0" },
          "extensionsUsed": [ "KHR_mesh_quantization", "EXT_meshopt_compression" ],
          "extensionsRequired": [ "KHR_mesh_quantization", "EXT_meshopt_compression" ],
          "buffers": [
            { "byteLength": {{vertices.Length + indices.Length}}, "uri": "data:application/octet-stream;base64,{{Convert.ToBase64String([.. vertices, .. indices])}}" },
            { "byteLength": 60, "extensions": { "EXT_meshopt_compression": { "fallback": true } } }
          ],
          "bufferViews": [
            { "buffer": 1, "byteLength": 48, "byteStride": {{viewStride}}, "extensions": { "EXT_meshopt_compression":
              { "buffer": 0, "byteLength": {{vertices.Length}}, "byteStride": 12, "count": {{count}}, "mode": "ATTRIBUTES" } } },
            { "buffer": 1, "byteOffset": 48, "byteLength": 12, "extensions": { "EXT_meshopt_compression":
              { "buffer": 0, "byteOffset": {{vertices.Length}}, "byteLength": {{indices.Length}}, "byteStride": 2, "count": 6, "mode": "TRIANGLES" } } }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5123, "count": 4, "type": "VEC3" },
            { "bufferView": 0, "byteOffset": 8, "componentType": 5123, "count": 4, "type": "VEC2" },
            { "bufferView": 1, "componentType": 5123, "count": 6, "type": "SCALAR" }
          ],
          "meshes": [ {{string.Join(", ", Enumerable.Repeat("""{ "primitives": [ { "attributes": { "POSITION": 0, "TEXCOORD_0": 1 }, "indices": 2 } ] }""", meshes))}} ],
          "nodes": [ { "mesh": 0 } ],
          "scenes": [ { "nodes": [ 0 ] } ],
          "scene": 0
        }
        """);
        return ModelImporter.Load(new MemoryStream(json), "gltf", ModelImporterSettings.Raw);
    }

    /// <summary>A file with only compressed data imports, although its fallback buffer has none.</summary>
    [Fact]
    public void CompressedMesh_IsImported()
    {
        Mesh mesh = Assert.Single(LoadQuad().Meshes);

        Assert.Equal(new[] { new Float3(0, 0, 0), new Float3(300, 0, 0), new Float3(0, 300, 0), new Float3(300, 300, 0) }, mesh.Vertices);
        Assert.Equal(new[] { new Float2(0, 0), new Float2(500, 0), new Float2(0, 500), new Float2(500, 500) }, mesh.UVs[0]);
        Assert.Equal(new uint[] { 0, 1, 2, 2, 1, 3 }, mesh.GetIndices32(0));
    }

    /// <summary>A buffer marked as a fallback needs no data, even if nothing uses it.</summary>
    [Fact]
    public void UnusedFallbackBuffer_IsIgnored()
    {
        byte[] json = Encoding.UTF8.GetBytes("""
        {
          "asset": { "version": "2.0" },
          "buffers": [
            { "byteLength": 1, "uri": "data:application/octet-stream;base64,AA==" },
            { "byteLength": 60, "extensions": { "EXT_meshopt_compression": { "fallback": true } } }
          ]
        }
        """);

        Assert.Empty(ModelImporter.Load(new MemoryStream(json), "gltf", ModelImporterSettings.Raw, cancellationToken: TestContext.Current.CancellationToken).Meshes);
    }

    /// <summary>Meshes are read in parallel, and can share compressed views.</summary>
    [Fact]
    public void MeshesSharingCompressedViews_AreImported()
    {
        for (int i = 0; i < 20; i++)
        {
            Model model = LoadQuad(meshes: 64);

            Assert.Equal(64, model.Meshes.Count);
            Assert.All(model.Meshes, mesh => Assert.Equal(new Float3(300, 300, 0), mesh.Vertices[3]));
        }
    }

    /// <summary>The compressed data has to fill the buffer view exactly, with the same stride.</summary>
    [Fact]
    public void CompressedViewThatDoesNotMatchItsLayout_IsRejected()
    {
        Assert.Throws<ImportException>(() => LoadQuad(viewStride: "16"));
        Assert.Throws<ImportException>(() => LoadQuad(count: 5));
    }
}
